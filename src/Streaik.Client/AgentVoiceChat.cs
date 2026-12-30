using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Streaik.Vercel.Models;
using static Streaik.Client.RealtimeTranscriptionRequest;

namespace Streaik.Client;

public static partial class RealtimeChatModels
{
    private static readonly Regex CartesiaAgentId = new(@"^cartesia/agents/[A-Za-z0-9_-]{1,256}\z", RegexOptions.CultureInvariant);
    private static readonly Regex AtomsAgentId = new(@"^smallestai/[A-Za-z0-9_.-]{1,256}\z", RegexOptions.CultureInvariant);
    private static readonly Regex OpperModelId = new(@"\Aopperai/[A-Za-z0-9_.-]+/[A-Za-z0-9_./:-]+\z", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> NonAtomsModels = new(["smallestai/.", "smallestai/..", "smallestai/electron", "smallestai/pulse", "smallestai/pulse-2", "smallestai/pulse-pro",
        "smallestai/lightning_v3.1", "smallestai/lightning_v3.1_pro"], StringComparer.OrdinalIgnoreCase);
    public static bool SupportsAgentVoice(this CatalogItem model) => AgentVoiceProvider(model) is not null;
    internal static string? AgentVoiceProvider(CatalogItem model) => model.Type == "audio" && model.Tags.Contains("realtime")
        ? Regex.IsMatch(model.Id, @"\Asuperagentslabs/agents/[A-Za-z0-9_-]{1,256}\z") ? "superagentslabs"
            : model.Id.Length <= 512 && OpperModelId.IsMatch(model.Id) ? "opperai" : CartesiaAgentId.IsMatch(model.Id) ? "cartesia"
            : AtomsAgentId.IsMatch(model.Id) && !NonAtomsModels.Contains(model.Id) ? "smallestai" : null
        : null;
}

public sealed partial class StreaikApi
{
    public async Task<AgentVoiceChat> ConnectAgentVoiceAsync(CatalogItem model, IEnumerable<LocalTool> tools, LocalToolContext context,
        ToolOutputPreferences output, CancellationToken token, string? instructions = null)
    {
        var provider = RealtimeChatModels.AgentVoiceProvider(model) ?? throw new ClientFailure("Choose a supported voice agent.");
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
        startup.CancelAfter(TimeSpan.FromSeconds(25));
        var socket = new ClientWebSocket();
        var connected = false;
        try
        {
            var available = tools.Where(tool => !tool.RequiresGatewayApproval && (provider != "opperai" ||
                tool is { RequiresReview: false, Name.Length: > 0 and <= 64, Schema.ValueKind: JsonValueKind.Object }
                && tool.Name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') && tool.Schema.GetRawText().Length <= 12_000))
                .DistinctBy(tool => tool.Name).Take(32).ToDictionary(tool => tool.Name, StringComparer.Ordinal);
            Uri target;
            if (provider == "opperai")
            {
                var lease = await ReadRealtimeCredentialAsync("v1/realtime/client_secrets", AgentVoiceChat.OpperCredential(model, instructions, available.Values),
                    new(ApiOperation.Chat, model, provider), startup.Token).ConfigureAwait(false);
                var native = AgentVoiceChat.ReadOpperTarget(lease, DateTimeOffset.UtcNow);
                foreach (var protocol in native.Subprotocols) socket.Options.AddSubProtocol(protocol);
                target = native.Uri;
            }
            else
            {
                object options = provider == "cartesia" ? new { expires_in = 60 } : new { };
                var lease = await ReadRealtimeCredentialAsync("api/realtime/token/" + model.Id,
                    new { sessionConfig = new { providerOptions = new Dictionary<string, object> { [provider] = options } } },
                    new(ApiOperation.Chat, model, provider), startup.Token).ConfigureAwait(false);
                target = AgentVoiceChat.ReadTarget(model, lease, DateTimeOffset.UtcNow);
            }
            await socket.ConnectAsync(target, RealtimeSocketHttp, startup.Token).ConfigureAwait(false);
            var session = new AgentVoiceChat(socket, model, available, context, output, token);
            await session.StartAsync(startup.Token).ConfigureAwait(false);
            connected = true;
            return session;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new ClientFailure("The voice agent connection timed out."); }
        catch (Exception error) when (error is JsonException or WebSocketException or HttpRequestException)
        { token.ThrowIfCancellationRequested(); throw new ClientFailure("Could not connect to the voice agent."); }
        finally { if (!connected) socket.Dispose(); }
    }
}

public sealed class AgentVoiceChat : IRealtimeChatSession
{
    private const int InputRate = 16000, TextLimit = 32_000;
    private const string AtomsUrl = "wss://api.smallest.ai/atoms/v1/agent/connect";
    private readonly WebSocket socket;
    private readonly CatalogItem model;
    private readonly IReadOnlyDictionary<string, LocalTool> tools;
    private readonly LocalToolContext? context;
    private readonly ToolOutputPreferences output;
    private readonly CancellationToken lifetime;
    private readonly bool cartesia;
    private readonly bool superAgents;
    private readonly bool opper;
    private readonly SemaphoreSlim sending = new(1);
    private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly byte[] receiveBuffer = new byte[16384];
    private readonly Dictionary<(Role Role, string Id), (string RowId, string Text, bool Final)> rows = [];
    private readonly HashSet<string> calls = new(StringComparer.Ordinal);
    private int userIndex, assistantIndex, stopping, toolCount, playback;
    private byte? carry;
    private bool audioActive;
    private bool suppressAudio;
    private int inputRate = InputRate;

    internal AgentVoiceChat(WebSocket socket, CatalogItem model, IReadOnlyDictionary<string, LocalTool> tools, LocalToolContext? context,
        ToolOutputPreferences output, CancellationToken lifetime)
    {
        this.socket = socket;
        this.model = model;
        this.tools = tools;
        this.context = context;
        this.output = output;
        this.lifetime = lifetime;
        cartesia = RealtimeChatModels.AgentVoiceProvider(model) == "cartesia";
        superAgents = RealtimeChatModels.AgentVoiceProvider(model) == "superagentslabs";
        opper = RealtimeChatModels.AgentVoiceProvider(model) == "opperai";
    }

    public bool SupportsVideo => false;
    public bool SupportsText => !cartesia;
    public OmnioAudio Audio { get; private set; } = new(InputRate);
    private bool Stopping => Volatile.Read(ref stopping) != 0;

    internal static object OpperCredential(CatalogItem model, string? instructions, IEnumerable<LocalTool> tools)
    {
        var config = new Dictionary<string, object>
        {
            ["model"] = model.Id["opperai/".Length..], ["modalities"] = new[] { "audio" }, ["turn_detection"] = new { type = "server_vad" },
            ["input_transcription"] = true, ["output_transcription"] = true,
        };
        if (!string.IsNullOrWhiteSpace(instructions)) config["instructions"] = instructions;
        var declarations = tools.Select(tool => new { name = tool.Name, description = tool.Description, parameters = tool.Schema }).ToArray();
        if (declarations.Length > 0) config["tools"] = declarations;
        return new { session = new { model = model.Id }, providerOptions = new { opperai = new { ttl_seconds = 60, config } } };
    }

    internal static RealtimeSocketTarget ReadOpperTarget(JsonElement lease, DateTimeOffset now)
    {
        if (Field(lease, "expires_at") is not { ValueKind: JsonValueKind.Number } expiry || !expiry.TryGetInt64(out var seconds)
            || seconds <= now.ToUnixTimeSeconds() || ReadString(lease, "value") is not { } ticket || !IsProtocolToken(ticket)) throw InvalidCredential();
        // The ticket is a subprotocol on the fixed Opper endpoint; do not forward it to a lease URL.
        return new(new("wss://api.opper.ai/v3/realtime"), [$"opper-ticket.{ticket}"]);
    }

    internal static Uri ReadTarget(CatalogItem model, JsonElement credential, DateTimeOffset now)
    {
        var provider = RealtimeChatModels.AgentVoiceProvider(model);
        if (Field(credential, "expiresAt") is not { ValueKind: JsonValueKind.Number } expires || !expires.TryGetInt64(out var epoch)
            || epoch <= now.ToUnixTimeSeconds() || ReadString(credential, "token") is not { Length: > 0 and <= 4096 } secret
            || secret.Any(c => c is < '!' or > '~')) throw InvalidCredential();
        var url = ReadString(credential, "url");
        if (provider == "superagentslabs")
        {
            const string endpoint = "wss://api.superagentslabs.co/v1/convai/conversation";
            if (url != endpoint || !secret.StartsWith(endpoint + "?", StringComparison.Ordinal) || secret.Contains('#')
                || !Uri.TryCreate(secret, UriKind.Absolute, out var signed)) throw InvalidCredential();
            var query = System.Web.HttpUtility.ParseQueryString(signed.Query);
            if (query["agent_id"] != model.Id.Split('/')[2] || !query.AllKeys.Any(k => k is not (null or "agent_id") && !string.IsNullOrWhiteSpace(query[k]))
                || query.AllKeys.Any(k => k?.Replace("-", "").Replace("_", "").ToLowerInvariant() is "apikey" or "xiapikey" or "key" or "authorization")) throw InvalidCredential();
            return signed;
        }
        var encoded = Uri.EscapeDataString(secret);
        if (provider == "cartesia")
        {
            var expected = $"wss://api.cartesia.ai/v1/agents/websocket/{model.Id["cartesia/agents/".Length..]}?cartesia_version=2026-08-14";
            if (url == expected) return new($"{expected}&access_token={encoded}");
        }
        if (provider == "smallestai" && secret.StartsWith("wct_", StringComparison.Ordinal) && secret.Length > 4
            && secret.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.') && url == $"{AtomsUrl}?token={encoded}")
            return new($"{AtomsUrl}?token={encoded}&input_audio_format=pcm_{InputRate}");
        throw InvalidCredential();
    }

    internal async Task StartAsync(CancellationToken token)
    {
        if (superAgents) await SendAsync(new { type = "conversation_initiation_client_data", dynamic_variables = new { },
            conversation_config_override = new { asr = new { user_input_audio_format = "pcm_16000" }, tts = new { agent_output_audio_format = "pcm_16000" } } }, token).ConfigureAwait(false);
        if (cartesia) await SendAsync(new { type = "session_create", audio = new { input_format = "pcm_16000", output_delivery = "speaking_pace" } }, token).ConfigureAwait(false);
        if (opper) await SendAsync(new { type = "session.start", config = new { } }, token).ConfigureAwait(false);
        while (true)
        {
            using var packet = await ReceiveAsync(token).ConfigureAwait(false) ?? throw Disconnected();
            var root = packet.RootElement;
            var type = ReadString(root, "type");
            if (type is "error" or "session.closed" or "session.ended" or "session.terminating") throw Disconnected();
            if (cartesia && type == "session_ready") return;
            if (superAgents)
            {
                if (type == "conversation_initiation_metadata" && ReadString(Field(root, "conversation_initiation_metadata_event"), "conversation_id") is { Length: > 0 }) return;
                if (type == "conversation_ended") throw Disconnected();
                if (type == "ping") await PongAsync(root, token).ConfigureAwait(false);
                continue;
            }
            if (opper && type == "session.started")
            {
                if (ReadString(root, "audio_format") != "pcm16") throw Disconnected();
                inputRate = OpperRate(root, "input_sample_rate");
                Audio = new(OpperRate(root, "output_sample_rate"));
                return;
            }
            if (!cartesia && !opper && type == "session.created")
            {
                if (Field(root, "sample_rate") is not { ValueKind: JsonValueKind.Number } rate || !rate.TryGetInt32(out var sampleRate)
                    || sampleRate is not (8000 or 16000 or 24000 or 44100)
                    || ReadString(root, "input_audio_format") is { } input && input != "pcm_16000"
                    || ReadString(root, "output_audio_format") is { } outputFormat && outputFormat != $"pcm_{sampleRate}") throw Disconnected();
                Audio = new(sampleRate);
                return;
            }
        }
    }

    public async Task<bool> SendPromptAsync(string text)
    {
        if (!SupportsText || Stopping || string.IsNullOrWhiteSpace(text) || text.Length > 16_000) return false;
        await SendAsync(new { type = superAgents ? "user_message" : opper ? "text.input" : "input_text.send", text }, lifetime).ConfigureAwait(false);
        return true;
    }

    public Task SendJpegAsync(byte[] jpeg, CancellationToken token) => Task.CompletedTask;

    public async Task CaptureMicrophoneAsync(IPcmAudioSource source, CancellationToken token)
    {
        await using var capture = await source.StartAsync(inputRate, token).ConfigureAwait(false);
        using var stop = token.Register(capture.Stop);
        // AudioGraph delivers small quanta; accumulate 100 ms for Super Agents Labs, otherwise 40 ms.
        var chunk = new byte[inputRate / (superAgents ? 10 : 25) * 2];
        var count = 0;
        await foreach (var frame in capture.ReadAsync(token).WithCancellation(token).ConfigureAwait(false))
        {
            if (Stopping) break;
            if (frame.Length % 2 != 0 || frame.Length > 128_000) throw Disconnected();
            for (var offset = 0; offset < frame.Length;)
            {
                var take = Math.Min(chunk.Length - count, frame.Length - offset);
                frame.Slice(offset, take).CopyTo(chunk.AsMemory(count));
                offset += take; count += take;
                if (count != chunk.Length) continue;
                if (superAgents) await SendAsync(new { user_audio_chunk = Convert.ToBase64String(chunk) }, lifetime).ConfigureAwait(false);
                else await SendAsync(new { type = cartesia ? "audio_input" : opper ? "audio.append" : "input_audio_buffer.append", audio = Convert.ToBase64String(chunk) }, lifetime).ConfigureAwait(false);
                count = 0;
            }
        }
    }

    public async Task ReceiveTurnsAsync(IProgress<RealtimeChatUpdate> updates)
    {
        try
        {
            while (true)
            {
                using var packet = await ReceiveAsync(lifetime).ConfigureAwait(false);
                if (packet is null)
                {
                    if (Stopping || socket.CloseStatus == WebSocketCloseStatus.NormalClosure) return;
                    throw Disconnected();
                }
                var root = packet.RootElement;
                var type = ReadString(root, "type");
                if (superAgents)
                {
                    switch (type)
                    {
                        case "error": throw Disconnected();
                        case "conversation_ended": return;
                        case "ping": await PongAsync(root, lifetime).ConfigureAwait(false); break;
                        case "interruption": ClearAudio(); break;
                        case "audio" when !Stopping: ReceiveAudio(Field(root, "audio_event"), "audio_base_64"); break;
                        case "user_transcript": Publish(updates, Role.user, $"user-{userIndex++}", root, true, false,
                            ReadString(Field(root, "user_transcription_event"), "user_transcript")); break;
                        case "agent_response": Publish(updates, Role.assistant, $"agent-{assistantIndex++}", root, true, false,
                            ReadString(Field(root, "agent_response_event"), "agent_response")); break;
                        case "client_tool_call" when !Stopping: ReceiveTool(Field(root, "client_tool_call")); break;
                    }
                    continue;
                }
                if (opper)
                {
                    if (ReceiveOpper(root, type, updates)) return;
                    continue;
                }
                if (type == "error")
                {
                    if (!cartesia || Field(root, "fatal").ValueKind == JsonValueKind.True) throw Disconnected();
                    updates.Report(new() { Notice = "Cartesia reported a voice session error." });
                }
                else if (type == (cartesia ? "audio_output" : "output_audio.delta") && !Stopping) ReceiveAudio(root);
                else if (type == (cartesia ? "audio_output_clear" : "interruption")) ClearAudio();
                else if (cartesia && type == "client_tool_call" && !Stopping) ReceiveTool(root);
                else if (cartesia && type is "turn_ended" or "turn_output_text_delta")
                {
                    if (Field(root, "turn") is not { ValueKind: JsonValueKind.Number } turn || !turn.TryGetInt64(out var id)) continue;
                    var role = type == "turn_output_text_delta" || ReadString(root, "role") == "agent" ? Role.assistant : ReadRole(root);
                    if (role is { } value) Publish(updates, value, id.ToString(System.Globalization.CultureInfo.InvariantCulture), root,
                        final: type == "turn_ended", append: type == "turn_output_text_delta");
                }
                else if (!cartesia && type is "transcript" or "transcript.delta")
                {
                    var role = ReadRole(root) ?? throw Disconnected();
                    var final = type == "transcript";
                    var id = ReadString(root, "item_id") ?? (role == Role.user ? userIndex : assistantIndex).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    Publish(updates, role, id, root, final, append: false);
                    if (final) { if (role == Role.user) userIndex++; else assistantIndex++; }
                }
                else if (!cartesia && type == "session.closed")
                {
                    if (ReadString(root, "reason") == "setup_failed") throw Disconnected();
                    return;
                }
            }
        }
        catch (Exception error) when (error is WebSocketException or JsonException)
        { if (!Stopping) { lifetime.ThrowIfCancellationRequested(); throw Disconnected(); } }
        finally { ClearAudio(); closed.TrySetResult(); }
    }

    private bool ReceiveOpper(JsonElement root, string? type, IProgress<RealtimeChatUpdate> updates)
    {
        switch (type)
        {
            case "error": throw Disconnected();
            case "session.terminating" or "session.ended": return true;
            case "speech.started": suppressAudio = true; ClearAudio(); break;
            case "response.started": suppressAudio = false; break;
            case "audio.delta" when !Stopping && !suppressAudio: ReceiveAudio(root); break;
            case "transcript.partial" or "transcript.committed":
                var id = ReadString(root, "item_id") ?? $"input-{userIndex}";
                var final = type == "transcript.committed";
                Publish(updates, Role.user, id, root, final, append: false, ReadString(root, "transcript"));
                if (final && ReadString(root, "item_id") is null) userIndex++;
                break;
            case "text.delta": Publish(updates, Role.assistant, $"response-{assistantIndex}", root, final: false, append: true, ReadString(root, "delta")); break;
            case "response.completed":
                var key = $"response-{assistantIndex++}";
                if (rows.TryGetValue((Role.assistant, key), out var row)) Publish(updates, Role.assistant, key, root, final: true, append: false, row.Text);
                break;
            case "tool.call" when !Stopping: ReceiveTool(root); break;
        }
        return false;
    }

    private static int OpperRate(JsonElement root, string name) => Field(root, name) is { ValueKind: JsonValueKind.Number } field
        && field.TryGetInt32(out var rate) && rate is >= 8000 and <= 48000 ? rate : throw Disconnected();

    private void Publish(IProgress<RealtimeChatUpdate> updates, Role role, string id, JsonElement root, bool final, bool append, string? providerText = null)
    {
        var text = providerText ?? ReadString(root, "text");
        if (id.Length > 256 || text is not { Length: <= TextLimit }) return;
        var key = (role, id);
        if (rows.TryGetValue(key, out var previous) && previous.Final) return;
        var value = append ? previous.Text + text : text;
        if (value.Length > TextLimit || previous.RowId is null && rows.Count >= 4096) return;
        var rowId = previous.RowId ?? Guid.NewGuid().ToString();
        rows[key] = (rowId, value, final);
        if (role == Role.user && !final) { updates.Report(new() { Caption = value }); return; }
        if (string.IsNullOrWhiteSpace(value)) return;
        var message = PortableConversations.Message(role, [new TextUIPart { Text = value }], rowId, DateTimeOffset.UtcNow);
        message.Metadata!["model"] = model.Id;
        message.Metadata["provider"] = RealtimeChatModels.AgentVoiceProvider(model)!;
        if (cartesia && final)
        {
            var native = new JsonObject();
            foreach (var name in new[] { "turn", "interrupted", "start_time", "end_time" })
                if (Field(root, name) is { ValueKind: JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False } field)
                    native[name] = JsonNode.Parse(field.GetRawText());
            message.Metadata["providerMetadata"] = new JsonObject { ["cartesia"] = native };
        }
        updates.Report(new(TurnComplete: final && role == Role.assistant) { Message = message, Provisional = !final, Caption = final && role == Role.user ? "" : null });
    }

    private static Role? ReadRole(JsonElement root) => ReadString(root, "role") switch { "user" => Role.user, "assistant" => Role.assistant, _ => null };

    private Task PongAsync(JsonElement root, CancellationToken token)
    {
        var id = Field(Field(root, "ping_event"), "event_id");
        if (id.ValueKind != JsonValueKind.Number) throw Disconnected();
        return SendAsync(new { type = "pong", event_id = id }, token);
    }

    private void ReceiveAudio(JsonElement root, string property = "audio")
    {
        if (Field(root, property) is not { ValueKind: JsonValueKind.String } field || !field.TryGetBytesFromBase64(out var bytes)) throw Disconnected();
        if (carry is { } last)
        {
            var joined = new byte[bytes.Length + 1];
            joined[0] = last; bytes.CopyTo(joined, 1); bytes = joined;
        }
        carry = bytes.Length % 2 == 0 ? null : bytes[^1];
        if (carry is not null) bytes = bytes[..^1];
        if (bytes.Length == 0) return;
        if (!audioActive) { Audio.Start(++playback); audioActive = true; }
        Audio.Add(playback, bytes);
    }

    private void ClearAudio()
    {
        if (audioActive) { Audio.Cancel(playback); audioActive = false; }
        carry = null;
        _ = Audio.Drain(progress: false);
    }

    private void ReceiveTool(JsonElement root)
    {
        if (ReadString(root, "tool_call_id") is not { Length: > 0 and <= 256 } id || !calls.Add(id)) return;
        if (calls.Count > 4096 || Volatile.Read(ref toolCount) >= 32) throw Disconnected();
        var parameters = Field(root, opper ? "tool_arguments" : "parameters");
        var args = parameters.ValueKind switch
        {
            JsonValueKind.String => parameters.GetString(),
            JsonValueKind.Object => parameters.GetRawText(),
            JsonValueKind.Undefined or JsonValueKind.Null => "{}",
            _ => opper ? null : "{}"
        };
        _ = RunToolAsync(id, ReadString(root, "tool_name"), args, opper || Field(root, "expects_response").ValueKind == JsonValueKind.True
            || superAgents && Field(root, "expects_response").ValueKind != JsonValueKind.False);
    }

    private async Task RunToolAsync(string id, string? name, string? args, bool reply)
    {
        Interlocked.Increment(ref toolCount);
        try
        {
            await Task.Yield();
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            budget.CancelAfter(TimeSpan.FromSeconds(60));
            var value = "Tool failed or is unavailable.";
            var isError = true;
            try
            {
                if (context is not null && name is not null && tools.TryGetValue(name, out var tool) && args is { Length: <= 65_536 })
                {
                    using var document = JsonDocument.Parse(args);
                    if (opper && (document.RootElement.ValueKind != JsonValueKind.Object || tool.RequiresGatewayApproval || tool.RequiresReview))
                        throw new ClientFailure("The voice tool is unavailable.");
                    var result = await LocalPlugins.ExecuteAsync(tool, document.RootElement, context, budget.Token).ConfigureAwait(false);
                    if (result.Error is null && result.Output is { } payload)
                    {
                        value = output.Filter(LocalToolWire.WithoutResultMetadata(payload), structuredText: true).GetRawText();
                        isError = Encoding.UTF8.GetByteCount(value) > 4096;
                        if (isError) value = "Tool result exceeds the 4096-byte limit.";
                    }
                }
            }
            catch (Exception) { }
            if (reply && !Stopping)
            {
                if (opper) await SendAsync(new { type = "tool.result", tool_call_id = id,
                    tool_result = isError ? (object)new { isError = true, error = value } : JsonNode.Parse(value)! }, lifetime).ConfigureAwait(false);
                else await SendAsync(new { type = "client_tool_result", tool_call_id = id, result = value, is_error = isError }, lifetime).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is OperationCanceledException or ClientFailure or ObjectDisposedException) { }
        finally { Interlocked.Decrement(ref toolCount); }
    }

    public async Task StopAsync()
    {
        if (Interlocked.Exchange(ref stopping, 1) != 0) return;
        using var grace = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        grace.CancelAfter(TimeSpan.FromMilliseconds(1500));
        try
        {
            if (cartesia || opper || superAgents)
            {
                await sending.WaitAsync(grace.Token).ConfigureAwait(false);
                try { await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, grace.Token).ConfigureAwait(false); }
                finally { sending.Release(); }
            }
            else await SendAsync(new { type = "session.close" }, grace.Token).ConfigureAwait(false);
            await closed.Task.WaitAsync(grace.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is OperationCanceledException or WebSocketException or ClientFailure or ObjectDisposedException) { socket.Abort(); }
    }

    private async Task SendAsync(object frame, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await sending.WaitAsync(deadline.Token).ConfigureAwait(false);
            try { await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(frame).AsMemory(), WebSocketMessageType.Text, true, deadline.Token).ConfigureAwait(false); }
            finally { sending.Release(); }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw Disconnected(); }
        catch (WebSocketException) { token.ThrowIfCancellationRequested(); throw Disconnected(); }
    }

    private async Task<JsonDocument?> ReceiveAsync(CancellationToken token)
    {
        using var buffer = new MemoryStream();
        ValueWebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(receiveBuffer.AsMemory(), token).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            if (result.MessageType != WebSocketMessageType.Text || buffer.Length + result.Count > 2_000_000) throw Disconnected();
            buffer.Write(receiveBuffer, 0, result.Count);
        } while (!result.EndOfMessage);
        var packet = JsonDocument.Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length));
        if (packet.RootElement.ValueKind == JsonValueKind.Object) return packet;
        packet.Dispose(); throw Disconnected();
    }

    public ValueTask DisposeAsync() { socket.Dispose(); return ValueTask.CompletedTask; }
    private static ClientFailure Disconnected() => new("The voice agent disconnected or rejected the session.");
    private static ClientFailure InvalidCredential() => new("The gateway returned an invalid or expired voice agent credential.");
}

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
    private static readonly HashSet<string> NonAtomsModels = new(["smallestai/.", "smallestai/..", "smallestai/electron", "smallestai/pulse", "smallestai/pulse-2", "smallestai/pulse-pro",
        "smallestai/lightning_v3.1", "smallestai/lightning_v3.1_pro"], StringComparer.OrdinalIgnoreCase);
    public static bool SupportsAgentVoice(this CatalogItem model) => AgentVoiceProvider(model) is not null;
    internal static string? AgentVoiceProvider(CatalogItem model) => model.Type == "audio" && model.Tags.Contains("realtime")
        ? CartesiaAgentId.IsMatch(model.Id) ? "cartesia" : AtomsAgentId.IsMatch(model.Id) && !NonAtomsModels.Contains(model.Id) ? "smallestai" : null
        : null;
}

public sealed partial class StreaikApi
{
    public async Task<AgentVoiceChat> ConnectAgentVoiceAsync(CatalogItem model, IEnumerable<LocalTool> tools, LocalToolContext context,
        ToolOutputPreferences output, CancellationToken token)
    {
        var provider = RealtimeChatModels.AgentVoiceProvider(model) ?? throw new ClientFailure("Choose a supported voice agent.");
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
        startup.CancelAfter(TimeSpan.FromSeconds(25));
        var socket = new ClientWebSocket();
        var connected = false;
        try
        {
            object options = provider == "cartesia" ? new { expires_in = 60 } : new { };
            var lease = await ReadRealtimeCredentialAsync("api/realtime/token/" + model.Id,
                new { sessionConfig = new { providerOptions = new Dictionary<string, object> { [provider] = options } } },
                new(ApiOperation.Chat, model, provider), startup.Token).ConfigureAwait(false);
            await socket.ConnectAsync(AgentVoiceChat.ReadTarget(model, lease, DateTimeOffset.UtcNow), RealtimeSocketHttp, startup.Token).ConfigureAwait(false);
            var available = tools.Where(tool => !tool.RequiresGatewayApproval).DistinctBy(tool => tool.Name).Take(32).ToDictionary(tool => tool.Name, StringComparer.Ordinal);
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
    private readonly SemaphoreSlim sending = new(1);
    private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly byte[] receiveBuffer = new byte[16384];
    private readonly Dictionary<(Role Role, string Id), (string RowId, string Text, bool Final)> rows = [];
    private readonly HashSet<string> calls = new(StringComparer.Ordinal);
    private int userIndex, assistantIndex, stopping, toolCount, playback;
    private byte? carry;
    private bool audioActive;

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
    }

    public bool SupportsVideo => false;
    public bool SupportsText => !cartesia;
    public OmnioAudio Audio { get; private set; } = new(InputRate);
    private bool Stopping => Volatile.Read(ref stopping) != 0;

    internal static Uri ReadTarget(CatalogItem model, JsonElement credential, DateTimeOffset now)
    {
        var provider = RealtimeChatModels.AgentVoiceProvider(model);
        if (Field(credential, "expiresAt") is not { ValueKind: JsonValueKind.Number } expires || !expires.TryGetInt64(out var epoch)
            || epoch <= now.ToUnixTimeSeconds() || ReadString(credential, "token") is not { Length: > 0 and <= 4096 } secret
            || secret.Any(c => c is < '!' or > '~')) throw InvalidCredential();
        var url = ReadString(credential, "url");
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
        if (cartesia) await SendAsync(new { type = "session_create", audio = new { input_format = "pcm_16000", output_delivery = "speaking_pace" } }, token).ConfigureAwait(false);
        while (true)
        {
            using var packet = await ReceiveAsync(token).ConfigureAwait(false) ?? throw Disconnected();
            var root = packet.RootElement;
            var type = ReadString(root, "type");
            if (type is "error" or "session.closed") throw Disconnected();
            if (cartesia && type == "session_ready") return;
            if (!cartesia && type == "session.created")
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
        await SendAsync(new { type = "input_text.send", text }, lifetime).ConfigureAwait(false);
        return true;
    }

    public Task SendJpegAsync(byte[] jpeg, CancellationToken token) => Task.CompletedTask;

    public async Task CaptureMicrophoneAsync(IPcmAudioSource source, CancellationToken token)
    {
        await using var capture = await source.StartAsync(InputRate, token).ConfigureAwait(false);
        using var stop = token.Register(capture.Stop);
        // AudioGraph can deliver small quanta; send up to 40 ms per WebSocket message.
        var chunk = new byte[1280];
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
                await SendAsync(new { type = cartesia ? "audio_input" : "input_audio_buffer.append", audio = Convert.ToBase64String(chunk) }, lifetime).ConfigureAwait(false);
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

    private void Publish(IProgress<RealtimeChatUpdate> updates, Role role, string id, JsonElement root, bool final, bool append)
    {
        var text = ReadString(root, "text");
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
        message.Metadata["provider"] = cartesia ? "cartesia" : "smallestai";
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

    private void ReceiveAudio(JsonElement root)
    {
        if (Field(root, "audio") is not { ValueKind: JsonValueKind.String } field || !field.TryGetBytesFromBase64(out var bytes)) throw Disconnected();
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
        var parameters = Field(root, "parameters");
        var args = parameters.ValueKind switch { JsonValueKind.String => parameters.GetString(), JsonValueKind.Object => parameters.GetRawText(), _ => "{}" };
        _ = RunToolAsync(id, ReadString(root, "tool_name"), args, Field(root, "expects_response").ValueKind == JsonValueKind.True);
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
                await SendAsync(new { type = "client_tool_result", tool_call_id = id, result = value, is_error = isError }, lifetime).ConfigureAwait(false);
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
            if (cartesia)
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

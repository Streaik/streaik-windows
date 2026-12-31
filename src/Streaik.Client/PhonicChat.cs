using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Streaik.Vercel.Models;
using static Streaik.Client.PortableConversations;

namespace Streaik.Client;

public static partial class RealtimeChatModels
{
    public static bool SupportsPhonic(this CatalogItem model) => model.Type == "audio" && model.Tags.Contains("realtime")
        && Regex.IsMatch(model.Id, @"\Aphonic/(?:phonic-(?:1\.1|1|0\.5)|agents/(?!\.{1,2}/)[\w%~.-]+/(?!\.{1,2}\z)[\w%~.-]+)\z");
}

public sealed partial class StreaikApi
{
    public async Task<PhonicChat> ConnectPhonicAsync(CatalogItem model, JsonObject? native, string? instructions,
        IEnumerable<LocalTool> tools, LocalToolContext context, ToolOutputPreferences output, ChatToolChoice choice, ChatToolPolicy policy,
        Func<ChatToolApproval, CancellationToken, Task<bool>> approve, CancellationToken token)
    {
        if (!model.SupportsPhonic()) throw new ClientFailure("Choose a Phonic voice model.");
        async Task<WebSocket> Open(string? conversation, CancellationToken ct)
        {
            var path = string.Join('/', model.Id.Split('/').Select(Uri.EscapeDataString));
            var lease = await ReadRealtimeCredentialAsync("api/realtime/token/" + path, new { }, new(ApiOperation.Chat, model, "phonic"), ct).ConfigureAwait(false);
            var target = PhonicChat.Target(lease, DateTimeOffset.UtcNow, conversation);
            var socket = new ClientWebSocket();
            try { await socket.ConnectAsync(target, RealtimeSocketHttp, ct).ConfigureAwait(false); return socket; }
            catch { socket.Dispose(); throw; }
        }

        var (config, enabled) = PhonicChat.Setup(model.Id, native, instructions, tools, choice);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
        startup.CancelAfter(TimeSpan.FromSeconds(25));
        PhonicChat? session = null;
        try
        {
            var socket = await Open(null, startup.Token).ConfigureAwait(false);
            session = new(socket, Open, enabled, context, output, policy.ForTools(enabled.Values), approve, token);
            await session.StartAsync(config, startup.Token).ConfigureAwait(false);
            return session;
        }
        catch (Exception error)
        {
            if (session != null) await session.DisposeAsync().ConfigureAwait(false);
            if (error is ClientFailure || token.IsCancellationRequested) throw;
            throw PhonicChat.Disconnected();
        }
    }
}

public sealed class PhonicChat : IRealtimeChatSession
{
    private const string Endpoint = "wss://api.phonic.ai/v1/sts/ws";
    private readonly Func<string?, CancellationToken, Task<WebSocket>> open;
    private readonly IReadOnlyDictionary<string, LocalTool> tools;
    private readonly LocalToolContext context;
    private readonly ToolOutputPreferences output;
    private readonly ChatToolPolicy policy;
    private readonly Func<ChatToolApproval, CancellationToken, Task<bool>> approve;
    private readonly CancellationTokenSource life;
    private readonly SemaphoreSlim sending = new(1, 1);
    private readonly HashSet<string> seen = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> pending = new();
    private readonly ConcurrentDictionary<string, JsonElement> outbox = new();
    private readonly byte[] buffer = new byte[8192];
    private WebSocket socket;
    private string? conversation;
    private int attempts, calls, sequence;
    private bool toolsStopped, pushToTalk;
    private volatile bool muted, resuming, ending;
    private CancellationTokenSource? resumeDeadline;
    public OmnioAudio Audio { get; } = new(24000);
    public bool SupportsVideo => false;
    public Task SendJpegAsync(byte[] jpeg, CancellationToken token) => Task.CompletedTask;
    public void SetMuted(bool value) => muted = value;

    internal PhonicChat(WebSocket socket, Func<string?, CancellationToken, Task<WebSocket>> open, IReadOnlyDictionary<string, LocalTool> tools,
        LocalToolContext context, ToolOutputPreferences output, ChatToolPolicy policy, Func<ChatToolApproval, CancellationToken, Task<bool>> approve, CancellationToken token)
    {
        this.socket = socket; this.open = open; this.tools = tools; this.context = context; this.output = output;
        this.policy = policy; this.approve = approve; life = CancellationTokenSource.CreateLinkedTokenSource(token);
    }

    internal static ClientFailure Disconnected() => new("Phonic could not complete the voice session.");
    internal static Uri Target(JsonElement lease, DateTimeOffset now, string? conversation)
    {
        if (String(lease, "url") != Endpoint || String(lease, "token") is not { } secret || !Regex.IsMatch(secret, @"\Aph_session_[a-zA-Z0-9._-]{1,4085}\z")
            || Value(lease, "expiresAt") is not { ValueKind: JsonValueKind.Number } expiry || !expiry.TryGetInt64(out var unix)
            || unix <= now.ToUnixTimeSeconds() || unix > now.ToUnixTimeSeconds() + 65) throw new ClientFailure("Invalid or expired Phonic credential.");
        return new(Endpoint + "?session_token=" + Uri.EscapeDataString(secret) + (conversation is null ? "" : "&reconnect_conv_id=" + Uri.EscapeDataString(conversation)));
    }

    internal static (JsonObject, Dictionary<string, LocalTool>) Setup(string model, JsonObject? native, string? instructions,
        IEnumerable<LocalTool> tools, ChatToolChoice choice)
    {
        var config = new JsonObject { ["type"] = "config", ["input_format"] = "pcm_16000", ["output_format"] = "pcm_24000",
            ["input_modality"] = "speech", ["output_modality"] = "speech", ["push_to_talk"] = native?["push_to_talk"]?.GetValue<bool>() == true };
        if (model.Split('/') is ["phonic", "agents", var project, var name])
        {
            config["agent"] = Uri.UnescapeDataString(name); config["project"] = Uri.UnescapeDataString(project);
        }
        else config["model"] = model["phonic/".Length..];
        if (!string.IsNullOrWhiteSpace(instructions)) config["system_prompt"] = instructions;
        foreach (var field in new[] { "voice_id", "default_language", "audio_speed", "turn_taking", "welcome_message", "intelligence_level",
            "vad_threshold", "vad_min_speech_duration_ms", "vad_min_silence_duration_ms", "min_words_to_interrupt", "template_variables",
            "boosted_keywords", "additional_languages", "multilingual_mode", "pronunciation_dictionary", "system_prompt" })
            if (native?[field] is { } value) config[field] = value.DeepClone();
        var enabled = new Dictionary<string, LocalTool>(StringComparer.Ordinal);
        var definitions = new JsonArray();
        foreach (var tool in tools)
        {
            if (choice == ChatToolChoice.None || tool.RequiresGatewayApproval || tool.Name == "local_conversations_delete_conversation"
                || !Regex.IsMatch(tool.Name, @"\A[A-Za-z0-9_-]{1,64}\z") || tool.Schema.ValueKind != JsonValueKind.Object || !enabled.TryAdd(tool.Name, tool)) continue;
            definitions.Add(JsonSerializer.SerializeToNode(new { type = "custom_websocket", execution_mode = "sync", tool_call_output_timeout_ms = 180000,
                tool_schema = new { type = "function", function = new { name = tool.Name, description = tool.Description, strict = true, parameters = tool.Schema } } }));
        }
        if (choice == ChatToolChoice.None || definitions.Count > 0) config["tools"] = definitions;
        return (config, enabled);
    }

    internal async Task StartAsync(JsonObject config, CancellationToken ct)
    {
        pushToTalk = config["push_to_talk"]!.GetValue<bool>();
        if (!await SendAsync(config, ct).ConfigureAwait(false)) throw Disconnected();
        while (true)
        {
            using var packet = await ReadAsync(ct).ConfigureAwait(false) ?? throw Disconnected();
            switch (String(packet.RootElement, "type"))
            {
                case "ready_to_start_conversation": return;
                case "conversation_created": conversation = String(packet.RootElement, "conversation_id"); break;
                case "warning": break;
                default: throw Disconnected();
            }
        }
    }

    public Task<bool> SendPromptAsync(string text) => SendAsync(new { type = "generate_reply", user_message = text }, life.Token);

    public async Task CaptureMicrophoneAsync(IPcmAudioSource source, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(life.Token, cancellationToken);
        var ct = linked.Token;
        await using var capture = await source.StartAsync(16000, ct).ConfigureAwait(false);
        bool? lastMuted = null;
        await foreach (var frame in capture.ReadAsync(ct).WithCancellation(ct).ConfigureAwait(false))
        {
            if (ending) return;
            if (frame.Length % 2 != 0 || frame.Length > 128000) throw Disconnected();
            var silent = muted;
            if (pushToTalk && lastMuted != silent && await SendAsync(new { type = silent ? "mute" : "unmute" }, ct).ConfigureAwait(false)) lastMuted = silent;
            for (var offset = 0; offset < frame.Length; offset += 640)
            {
                var part = frame.Slice(offset, Math.Min(640, frame.Length - offset));
                var audio = silent ? Convert.ToBase64String(new byte[part.Length]) : Convert.ToBase64String(part.Span);
                await SendAsync(new { type = "audio_chunk", audio }, ct).ConfigureAwait(false);
            }
        }
    }

    internal static bool Recoverable(int code, string? reason) => code is 1006 or 1012 || code == 1001 && reason == "restarting";
    private async Task ResumeAsync(IProgress<RealtimeChatUpdate> updates)
    {
        if (string.IsNullOrWhiteSpace(conversation)) throw Disconnected();
        resuming = true;
        updates.Report(new() { Notice = "Reconnecting to Phonic…" });
        if (resumeDeadline is null)
        {
            resumeDeadline = CancellationTokenSource.CreateLinkedTokenSource(life.Token);
            resumeDeadline.CancelAfter(TimeSpan.FromSeconds(30));
        }
        var ct = resumeDeadline.Token;
        while (attempts < 10)
        {
            if (attempts > 0) await Task.Delay(Math.Min(500 << (attempts - 1), 5000), ct).ConfigureAwait(false);
            attempts++;
            WebSocket replacement;
            try { replacement = await open(conversation, ct).ConfigureAwait(false); }
            catch (Exception error) when (error is WebSocketException or HttpRequestException) { continue; }
            await sending.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try { socket.Dispose(); socket = replacement; resuming = false; }
            finally { sending.Release(); }
            return; // Resumed conversations must never receive another config.
        }
        throw Disconnected();
    }

    public async Task ReceiveTurnsAsync(IProgress<RealtimeChatUpdate> updates)
    {
        var user = ""; var assistant = ""; string? language = null;
        void Publish(Role role, string content)
        {
            if (string.IsNullOrWhiteSpace(content)) return;
            var row = Message(role, [new TextUIPart { Text = content }], timestamp: DateTimeOffset.UtcNow);
            row.Metadata!["providerMetadata"] = JsonSerializer.SerializeToElement(new { phonic = new { conversation_id = conversation, language = role == Role.user ? language : null } });
            updates.Report(new() { Message = row, Caption = "" });
        }
        void CommitUser() { Publish(Role.user, user); user = ""; language = null; }
        var ct = life.Token;
        try
        {
            while (!ending)
            {
                JsonDocument? packet;
                try { packet = await ReadAsync(resumeDeadline?.Token ?? ct).ConfigureAwait(false); }
                catch (WebSocketException) when (!ct.IsCancellationRequested) { packet = null; }
                using var owner = packet;
                if (packet is null)
                {
                    var code = (int?)socket.CloseStatus ?? 1006;
                    if (Recoverable(code, socket.CloseStatusDescription)) { await ResumeAsync(updates).ConfigureAwait(false); continue; }
                    if (code is 1000 or 1001 or 4001 or 4500 or 4505) break;
                    throw new ClientFailure($"Phonic session ended ({code}).");
                }
                var frame = packet.RootElement;
                switch (String(frame, "type"))
                {
                    case "conversation_created": conversation ??= String(frame, "conversation_id"); break;
                    case "conversation_reconnected":
                        attempts = 0; resumeDeadline?.Dispose(); resumeDeadline = null;
                        updates.Report(new() { Notice = "" });
                        foreach (var pendingId in outbox.Keys) await DeliverAsync(pendingId, ct).ConfigureAwait(false);
                        break;
                    case "user_started_speaking": CommitUser(); Audio.Drop(sequence); break;
                    case "input_text":
                        user += String(frame, "text"); language = String(frame, "language");
                        updates.Report(new() { Caption = user }); break;
                    case "input_cancelled": user = ""; updates.Report(new() { Caption = "" }); break;
                    // user_finished_speaking is not a transcript boundary: a late input_text can follow it.
                    case "assistant_chose_not_to_respond": CommitUser(); break;
                    case "assistant_started_speaking": CommitUser(); assistant = ""; Audio.Drain(false); Audio.Start(++sequence); break;
                    case "audio_chunk":
                        var pcm = Convert.FromBase64String(String(frame, "audio") ?? throw Disconnected());
                        Audio.Add(sequence, pcm); assistant += String(frame, "text");
                        updates.Report(new() { Caption = assistant }); break;
                    case "assistant_finished_speaking": Audio.End(sequence); Publish(Role.assistant, assistant); assistant = ""; break;
                    case "interrupted_response": Audio.Drop(sequence); Publish(Role.assistant, String(frame, "text") ?? ""); assistant = ""; break;
                    case "tool_call": Dispatch(frame, updates, ct); break;
                    case "tool_call_interrupted": case "tool_call_output_processed":
                        if (String(frame, "tool_call_id") is { } id)
                        {
                            outbox.TryRemove(id, out _);
                            if (pending.TryRemove(id, out var call)) await call.CancelAsync().ConfigureAwait(false);
                        }
                        break;
                    case "warning": updates.Report(new() { Notice = "Phonic reported a conversation warning." }); break;
                    case "error": throw Disconnected();
                    case "assistant_ended_conversation":
                        ending = true; Audio.End(sequence);
                        for (var i = 0; i < 160 && !Audio.Drain(false).Idle; i++) await Task.Delay(100, ct).ConfigureAwait(false);
                        break;
                }
            }
            CommitUser();
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, ct).ConfigureAwait(false);
        }
        catch (Exception error) when (!ct.IsCancellationRequested && error is not ClientFailure) { throw Disconnected(); }
        finally { ending = true; await life.CancelAsync().ConfigureAwait(false); Audio.Stop(); }
    }

    private void Dispatch(JsonElement frame, IProgress<RealtimeChatUpdate> updates, CancellationToken ct)
    {
        if (String(frame, "tool_call_id") is not { Length: > 0 } id || !seen.Add(id)) return;
        var name = String(frame, "tool_name") ?? "";
        var input = Value(frame, "parameters");
        var tool = input.ValueKind == JsonValueKind.Object && !toolsStopped && calls < (policy.MaxToolCalls ?? int.MaxValue) ? tools.GetValueOrDefault(name) : null;
        if (tool != null) { calls++; toolsStopped = policy.StopTools.Contains(name, StringComparer.Ordinal); }
        var call = CancellationTokenSource.CreateLinkedTokenSource(ct);
        pending[id] = call;
        _ = ExecuteAsync(id, name, input.ValueKind == JsonValueKind.Object ? input.Clone() : JsonSerializer.SerializeToElement(new { }), tool, call, updates);
    }

    private async Task ExecuteAsync(string id, string name, JsonElement input, LocalTool? tool, CancellationTokenSource call, IProgress<RealtimeChatUpdate> updates)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(call.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(179));
        var ct = deadline.Token;
        JsonElement? wire = null, result = null;
        var error = "The client could not complete this tool call.";
        await Task.Yield();
        try
        {
            if (tool is null) error = "Tool not enabled or invalid input.";
            else if (tool.RequiresReview && !await approve(new(tool.DisplayName ?? name, input, tool.Source), ct).WaitAsync(ct).ConfigureAwait(false))
                error = "The user declined the tool call.";
            else
            {
                ct.ThrowIfCancellationRequested();
                var execution = await LocalPlugins.ExecuteAsync(tool, input, context, ct).AsTask().WaitAsync(ct).ConfigureAwait(false);
                if (execution.Error == null && execution.Output is { } value)
                {
                    var filtered = output.Filter(LocalToolWire.WithoutResultMetadata(value), structuredText: true);
                    if (filtered.GetRawText().Length > 16000) error = "Tool output exceeds 16000 characters.";
                    else { wire = filtered; result = value; }
                }
            }
        }
        catch (Exception) { if (ct.IsCancellationRequested) error = "Tool interrupted or timed out."; }
        try
        {
            if (call.IsCancellationRequested || ending) return;
            outbox[id] = wire ?? JsonSerializer.SerializeToElement(new { error });
            await DeliverAsync(id, call.Token).ConfigureAwait(false);
            var part = result is { } content ? JsonSerializer.SerializeToElement(new { type = "dynamic-tool", toolName = name, toolCallId = id, state = "output-available", input, output = content })
                : JsonSerializer.SerializeToElement(new { type = "dynamic-tool", toolName = name, toolCallId = id, state = "output-error", input, errorText = error });
            updates.Report(new() { Message = Message(Role.assistant, [Part(part)], timestamp: DateTimeOffset.UtcNow) });
        }
        catch (OperationCanceledException) when (call.IsCancellationRequested) { }
        finally { pending.TryRemove(id, out _); call.Dispose(); }
    }

    private async Task DeliverAsync(string id, CancellationToken ct)
    {
        if (outbox.TryRemove(id, out var value) && !await SendAsync(new { type = "tool_call_output", tool_call_id = id, output = value }, ct).ConfigureAwait(false))
            outbox[id] = value;
    }

    private async Task<bool> SendAsync(object frame, CancellationToken ct)
    {
        await sending.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (ending || resuming || socket.State != WebSocketState.Open) return false;
            await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(frame).AsMemory(), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
            return true;
        }
        catch (WebSocketException) { return false; } // The reader owns reconnects.
        finally { sending.Release(); }
    }

    private async Task<JsonDocument?> ReadAsync(CancellationToken ct)
    {
        using var data = new MemoryStream();
        ValueWebSocketReceiveResult frame;
        do
        {
            frame = await socket.ReceiveAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (frame.MessageType == WebSocketMessageType.Close) return null;
            if (frame.MessageType != WebSocketMessageType.Text || data.Length + frame.Count > 4000000) throw Disconnected();
            data.Write(buffer, 0, frame.Count);
        } while (!frame.EndOfMessage);
        return JsonDocument.Parse(data.GetBuffer().AsMemory(0, (int)data.Length));
    }

    public async ValueTask DisposeAsync()
    {
        ending = true;
        await life.CancelAsync().ConfigureAwait(false);
        socket.Dispose(); Audio.Stop(); resumeDeadline?.Dispose(); life.Dispose();
    }
}

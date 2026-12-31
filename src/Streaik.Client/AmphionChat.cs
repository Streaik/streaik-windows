using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Vercel.Models;
using static Streaik.Client.RealtimeTranscriptionRequest;

namespace Streaik.Client;

public static partial class RealtimeChatModels
{
    public static bool SupportsAmphion(this CatalogItem item) => item.Type == "audio" && item.Tags.Contains("realtime")
        && item.Id is "fourhz/AmphionLive-Pro/light" or "fourhz/AmphionLive-Pro/thinking";
}

public sealed partial class StreaikApi
{
    public async Task<AmphionChat> ConnectAmphionAsync(CatalogItem model, JsonObject? native, string instructions,
        IEnumerable<LocalTool> tools, LocalToolContext context, ToolOutputPreferences output, AmphionChat.PlayClip play,
        Func<string, CancellationToken, Task<bool>> confirm, CancellationToken lifetime)
    {
        if (!model.SupportsAmphion()) throw new ClientFailure("Select an AmphionLive-Pro engine.");
        var engine = model.Id.Split('/')[2];
        var selected = tools.Where(t => !t.RequiresGatewayApproval && t.Schema.ValueKind == JsonValueKind.Object)
            .DistinctBy(t => t.Name).ToDictionary(t => t.Name, StringComparer.Ordinal);
        var session = new AmphionChat(engine, native, instructions, selected, context, output, play, confirm, Connect, lifetime);
        await session.StartAsync();
        return session;

        async Task<WebSocket> Connect(CancellationToken token)
        {
            var lease = await ReadRealtimeCredentialAsync("api/realtime/token/" + model.Id, new { }, new(ApiOperation.Chat, model, "fourhz"), token);
            var url = $"wss://api.fourhz.ai/v1/agent/realtime?model=AmphionLive-Pro&engine={engine}&audio=binary";
            if (ReadString(lease, "url") != url || ReadString(lease, "token") is not { Length: > 0 and <= 8192 } secret
                || secret.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) || Field(lease, "expiresAt") is not { ValueKind: JsonValueKind.Number } expiry
                || !expiry.TryGetInt64(out var end) || end <= DateTimeOffset.UtcNow.ToUnixTimeSeconds()) throw new ClientFailure("Invalid 4Hz voice credential.");
            var socket = new ClientWebSocket();
            try
            {
                await socket.ConnectAsync(new(url), RealtimeSocketHttp, token);
                var auth = JsonSerializer.SerializeToUtf8Bytes(new { type = "session.authenticate", access_token = secret });
                await socket.SendAsync(auth.AsMemory(), WebSocketMessageType.Text, true, token);
                return socket;
            }
            catch { socket.Dispose(); throw; }
        }
    }
}

public sealed class AmphionChat(string engine, JsonObject? native, string instructions, IReadOnlyDictionary<string, LocalTool> tools,
    LocalToolContext context, ToolOutputPreferences output, AmphionChat.PlayClip play, Func<string, CancellationToken, Task<bool>> confirm,
    Func<CancellationToken, Task<WebSocket>> connect, CancellationToken lifetime) : IRealtimeChatSession
{
    public delegate Task<int> PlayClip(byte[] wav, Func<int, Task> started, CancellationToken token);
    private WebSocket? socket;
    private readonly SemaphoreSlim sending = new(1, 1);
    private readonly ConcurrentDictionary<string, (string TaskId, CancellationTokenSource Stop)> calls = new();
    private readonly HashSet<string> seen = [];
    private CancellationTokenSource playback = new();
    private Task queue = Task.CompletedTask;
    private string? resume;
    private volatile bool ready, ended, mounted;
    private long generation = -1;
    public bool SupportsVideo => false;
    public Task SendJpegAsync(byte[] jpeg, CancellationToken token) => Task.CompletedTask;
    private static ClientFailure Failed() => new("4Hz voice session failed or disconnected.");

    internal async Task StartAsync()
    {
        using var start = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        start.CancelAfter(TimeSpan.FromSeconds(25));
        var ct = start.Token;
        try
        {
            socket = await connect(ct);
            var hello = await VoiceLabSocket.ReadAsync(socket, ct);
            if (ReadString(hello, "type") != "hello") throw Failed();
            if (resume is not null)
            {
                await Send(new { type = "resume_session", token = resume }, ct);
                var restored = await VoiceLabSocket.ReadAsync(socket, ct);
                if (ReadString(restored, "type") != "session_restored") throw Failed();
                resume = ReadString(restored, "resumeToken");
            }
            else resume = ReadString(hello, "resumeToken");
            var config = new JsonObject { ["type"] = "configure", ["engine"] = engine, ["scene"] = "general", ["vision"] = false,
                ["speakerMode"] = "plain", ["language"] = "en", ["asrLanguage"] = "auto", ["voiceStart"] = false };
            if (!string.IsNullOrWhiteSpace(instructions)) config["instructions"] = instructions;
            foreach (var name in new[] { "instructions", "timezone", "language", "asrLanguage", "mode", "speakerMode", "speakerId", "voiceMode", "voiceId", "voiceStart", "backgroundSpeechRejection" })
                if (native?[name] is { } value) config[name] = value.DeepClone();
            if (Field(Field(hello, "capabilities"), "clientContext").ValueKind == JsonValueKind.True && native?["context"] is { } snapshot)
                config["context"] = snapshot.DeepClone();
            await Send(config, ct);
            var receipt = await VoiceLabSocket.ReadAsync(socket, ct);
            if (ReadString(receipt, "type") != "configured" || ReadString(receipt, "engine") is { } applied && applied != engine) throw Failed();
            if (tools.Count > 0) await Send(new { type = "mount_capabilities", manifest = new { protocolVersion = 1, manifestVersion = 1,
                skills = Array.Empty<object>(), tools = tools.Values.Select(t => new { name = t.Name, description = t.Description, version = "1", readOnly = false, inputSchema = t.Schema }) } }, ct);
            ready = true;
        }
        catch { socket?.Dispose(); lifetime.ThrowIfCancellationRequested(); throw Failed(); }
    }

    private Task Send(object value, CancellationToken ct) => Write(JsonSerializer.SerializeToUtf8Bytes(value), WebSocketMessageType.Text, ct);
    private async Task Write(byte[] data, WebSocketMessageType type, CancellationToken ct)
    {
        await sending.WaitAsync(ct).ConfigureAwait(false);
        try { await socket!.SendAsync(data.AsMemory(), type, true, ct).ConfigureAwait(false); }
        catch (WebSocketException) { throw Failed(); }
        finally { sending.Release(); }
    }

    public async Task<bool> SendPromptAsync(string text)
    {
        if (!ready || string.IsNullOrWhiteSpace(text) || text.Length > 4000) return false;
        await Send(new { type = "text", text }, lifetime);
        return true;
    }

    public async Task CaptureMicrophoneAsync(IPcmAudioSource source, CancellationToken token)
    {
        await using var capture = await source.StartAsync(16000, token).ConfigureAwait(false);
        using var registration = token.Register(capture.Stop);
        var frame = new byte[1280];
        var count = 0;
        await foreach (var input in capture.ReadAsync(token).ConfigureAwait(false))
        {
            if (!ready) { count = 0; continue; }
            var remaining = input;
            while (!remaining.IsEmpty)
            {
                var n = Math.Min(remaining.Length, frame.Length - count);
                remaining[..n].CopyTo(frame.AsMemory(count)); count += n; remaining = remaining[n..];
                if (count < frame.Length) continue;
                if (ready) await Write(frame, WebSocketMessageType.Binary, lifetime).ConfigureAwait(false);
                count = 0;
            }
        }
    }

    private void Interrupt()
    {
        playback.Cancel(); playback.Dispose(); playback = new();
    }

    private async Task PlayAsync(Task before, JsonElement clip, byte[] wav, CancellationToken stop)
    {
        await before.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        var id = ReadString(clip, "id");
        var version = Field(clip, "generation").GetInt64();
        var duration = 0;
        var start = 0L;
        object report;
        try
        {
            stop.ThrowIfCancellationRequested();
            if (id is null || wav.Length != Field(clip, "bytes").GetInt32() || !wav.AsSpan().StartsWith("RIFF"u8)) throw Failed();
            duration = await play(wav, ms =>
            {
                duration = ms; start = Environment.TickCount64;
                return Send(new { type = "playback_started", id, generation = version, durationMs = ms }, lifetime);
            }, stop);
            report = new { type = "played", id, generation = version, durationMs = duration };
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            report = new { type = "played", id, generation = version, interrupted = true, durationMs = duration,
                playedMs = start == 0 ? 0 : Math.Clamp(Environment.TickCount64 - start, 0, duration) };
        }
        catch { report = new { type = "played", id, generation = version, failed = true }; }
        if (ready) await Send(report, lifetime);
    }

    private async Task ToolAsync(JsonElement e)
    {
        if (ReadString(e, "callId") is not { } id || ReadString(e, "taskId") is not { } task || !seen.Add(id)) return;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        calls[id] = (task, timeout);
        try
        {
            var name = ReadString(e, "name");
            var args = Field(e, "arguments");
            var receipt = new JsonObject { ["type"] = "client_tool_result", ["callId"] = id, ["taskId"] = task, ["manifestVersion"] = 1,
                ["protocolVersion"] = 1, ["toolVersion"] = "1", ["isError"] = true, ["result"] = new JsonObject { ["reason"] = "Tool unavailable, denied or failed." } };
            try
            {
                var remaining = Field(e, "expiresAt").GetInt64() - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (!mounted || name is null || !tools.TryGetValue(name, out var tool) || ReadString(e, "toolVersion") != "1" || remaining <= 0
                    || Field(e, "protocolVersion").GetInt32() != 1 || Field(e, "manifestVersion").GetInt32() != 1 || args.ValueKind != JsonValueKind.Object) throw Failed();
                timeout.CancelAfter(TimeSpan.FromMilliseconds(Math.Min(remaining, Field(e, "timeoutMs").GetInt32())));
                var approval = Field(e, "requiresConfirmation").GetBoolean();
                if (approval && !await confirm(name + "\n" + args.GetRawText(), timeout.Token)) throw Failed();
                timeout.Token.ThrowIfCancellationRequested();
                var result = await LocalPlugins.ExecuteAsync(tool, args, context, timeout.Token);
                if (result.Error is null && result.Output is { } value)
                {
                    var filtered = output.Filter(LocalToolWire.WithoutResultMetadata(value), structuredText: true);
                    if (filtered.GetRawText().Length > 32000) throw Failed();
                    receipt["result"] = JsonNode.Parse(filtered.GetRawText());
                    receipt["isError"] = Field(filtered, "isError").ValueKind == JsonValueKind.True;
                    if (approval) receipt["confirmed"] = true;
                }
            }
            catch (Exception) when (!timeout.IsCancellationRequested) { /* Return a structured failure, never an exception or secret. */ }
            if (!timeout.IsCancellationRequested && ready) await Send(receipt, lifetime);
        }
        catch (OperationCanceledException) { }
        finally { calls.TryRemove(id, out _); }
    }

    public async Task ReceiveTurnsAsync(IProgress<RealtimeChatUpdate> updates)
    {
        var rows = new Dictionary<string, (string Id, string Text)>();
        JsonElement? clip = null;
        var recovered = false;
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                JsonElement e;
                using var read = new CancellationTokenSource();
                var next = VoiceLabSocket.ReadAsync(socket!, read.Token, wav =>
                {
                    if (clip is not { } header) throw Failed();
                    clip = null;
                    var version = Field(header, "generation").GetInt64();
                    generation = Math.Max(generation, version);
                    queue = PlayAsync(queue, header, wav, version < generation ? new CancellationToken(true) : playback.Token);
                });
                try { e = await next.WaitAsync(lifetime); }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
                {
                    await EndAsync(); read.Cancel(); await ((Task)next).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing); return;
                }
                catch (WebSocketException) when (!recovered && resume is not null && !lifetime.IsCancellationRequested)
                {
                    recovered = true; ready = mounted = false; Interrupt(); clip = null;
                    foreach (var call in calls.Values) call.Stop.Cancel();
                    socket!.Dispose(); await StartAsync(); continue;
                }
                var type = ReadString(e, "type");
                if (Field(e, "fatal").ValueKind == JsonValueKind.True) throw Failed();
                switch (type)
                {
                    case "session_ended": ended = true; return;
                    case "capabilities_mounted": mounted = true; break;
                    case "client_tool_call": _ = ToolAsync(e); break;
                    case "client_tool_cancel" when ReadString(e, "callId") is { } id && calls.TryGetValue(id, out var call)
                        && ReadString(e, "taskId") == call.TaskId && Field(e, "manifestVersion").GetInt32() == 1: call.Stop.Cancel(); break;
                    case "interrupt": generation++; Interrupt(); rows.Clear(); break;
                    case "audio": clip = e; break;
                    case "transcript" when ReadString(e, "text") is { } speech:
                        if (Field(e, "final").ValueKind == JsonValueKind.True) Publish(Role.user, speech, Guid.NewGuid().ToString("N"), e);
                        else updates.Report(new() { Caption = speech, Provisional = true });
                        break;
                    case "assistant_delta" or "assistant_done":
                        var turn = Field(e, "turnId").ToString();
                        if (!rows.TryGetValue(turn, out var row)) row = (Guid.NewGuid().ToString("N"), "");
                        if (type == "assistant_delta") { row.Text += ReadString(e, "text"); rows[turn] = row; }
                        else rows.Remove(turn);
                        Publish(Role.assistant, row.Text, row.Id, e); break;
                    case "turn_failed" or "error": updates.Report(new(TurnComplete: true) { Notice = ReadString(e, "code") ?? "4Hz voice turn failed." }); break;
                }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or JsonException or InvalidOperationException) { throw Failed(); }
        finally { ready = false; Interrupt(); foreach (var call in calls.Values) call.Stop.Cancel(); }

        void Publish(Role role, string text, string id, JsonElement e)
        {
            var message = PortableConversations.Message(role, [new TextUIPart { Text = text }], id, DateTimeOffset.UtcNow);
            message.Metadata!["providerMetadata"] = JsonSerializer.SerializeToElement(new { fourhz = e });
            updates.Report(new(TurnComplete: ReadString(e, "type") == "assistant_done") { Message = message });
        }
    }

    private async Task EndAsync()
    {
        if (ended || socket?.State != WebSocketState.Open) return;
        ended = true;
        using var timeout = new CancellationTokenSource(1000);
        try { await Send(new { type = "end_session" }, timeout.Token); }
        catch (Exception ex) when (ex is ClientFailure or OperationCanceledException or InvalidOperationException) { }
    }
    public async ValueTask DisposeAsync()
    {
        ready = false; playback.Cancel(); await EndAsync(); socket?.Dispose(); playback.Dispose();
    }
}

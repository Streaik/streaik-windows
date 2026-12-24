using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Streaik.Vercel.Models;
using static Streaik.Client.PortableConversations;

namespace Streaik.Client;

public static partial class RealtimeChatModels
{
    public static bool SupportsSuisseSpeech(this CatalogItem model) => model.Type == "audio" && model.Tags.Contains("realtime")
        && model.Id == "suissespeech/voice-agent-realtime";
}

public sealed partial class StreaikApi
{
    public async Task<SuisseSpeechChat> ConnectSuisseSpeechAsync(CatalogItem model, JsonObject? native, string? instructions,
        IEnumerable<LocalTool> tools, LocalToolContext context, ToolOutputPreferences output, ChatToolChoice choice, ChatToolPolicy policy, CancellationToken token)
    {
        if (!model.SupportsSuisseSpeech()) throw new ClientFailure("Choose a SuisseSpeech voice agent.");
        var (payload, enabled) = SuisseSpeechChat.Setup(native, instructions, choice == ChatToolChoice.None ? [] : tools);
        var locked = native?["lock"] is JsonValue flag && flag.TryGetValue<bool>(out var value) && value;
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
        startup.CancelAfter(TimeSpan.FromSeconds(25));
        var socket = new ClientWebSocket();
        SuisseSpeechChat? session = null;
        var connected = false;
        try
        {
            var options = locked ? new JsonObject { ["session"] = payload.DeepClone(), ["lock"] = true } : new();
            var lease = await ReadRealtimeCredentialAsync("api/realtime/token/" + model.Id,
                new { sessionConfig = new { providerOptions = new { suissespeech = options } } }, new(ApiOperation.Chat, model, "suissespeech"), startup.Token).ConfigureAwait(false);
            var target = SuisseSpeechChat.ReadTarget(lease, DateTimeOffset.UtcNow);
            foreach (var protocol in target.Subprotocols) socket.Options.AddSubProtocol(protocol);
            await socket.ConnectAsync(target.Uri, RealtimeSocketHttp, startup.Token).ConfigureAwait(false);
            session = new(socket, enabled, context, output, policy.ForTools(enabled.Values), token);
            await session.StartAsync(locked ? new() : payload, startup.Token).ConfigureAwait(false);
            connected = true;
            return session;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw SuisseSpeechChat.Disconnected(); }
        catch (Exception error) when (error is JsonException or HttpRequestException or WebSocketException) { throw SuisseSpeechChat.Disconnected(); }
        finally { if (!connected) { if (session is not null) await session.DisposeAsync().ConfigureAwait(false); else socket.Dispose(); } }
    }
}

public sealed class SuisseSpeechChat(WebSocket socket, IReadOnlyDictionary<string, LocalTool> tools, LocalToolContext context,
    ToolOutputPreferences output, ChatToolPolicy policy, CancellationToken token) : IRealtimeChatSession
{
    private const string Endpoint = "wss://api.suisse-speech.ch/v1/agent/stream";
    private const int InputRate = 16000, OutputRate = 24000;
    private static readonly string[] Fields = ["instructions", "language", "dialect", "voice", "greeting", "turn_taking", "vocabulary",
        "max_duration_s", "transcripts", "languages", "pronunciations", "speed", "end_conversation", "transfer_targets"];
    private readonly CancellationTokenSource life = CancellationTokenSource.CreateLinkedTokenSource(token);
    private readonly SemaphoreSlim sending = new(1), marking = new(1);
    private readonly ConcurrentDictionary<int, string> track = new();
    private readonly Dictionary<string, Reply> replies = new(StringComparer.Ordinal);
    private readonly HashSet<string> called = new(StringComparer.Ordinal);
    private readonly byte[] receiveBuffer = new byte[8192];
    private int sequence, ending, disposed, executed;
    private bool toolsStopped;
    private volatile bool complete;
    private sealed class Reply(int index)
    {
        internal int Index { get; } = index;
        internal string Row { get; } = Guid.NewGuid().ToString();
        internal string Draft = "";
        internal bool Done;
    }

    public OmnioAudio Audio { get; } = new(OutputRate);
    public bool SupportsVideo => false;
    public bool ManualTurns { get; private set; }
    public Task SendJpegAsync(byte[] jpeg, CancellationToken token) => Task.CompletedTask;
    private bool Ending => Volatile.Read(ref ending) != 0;
    internal static ClientFailure Disconnected() => new("SuisseSpeech did not complete the voice session. Start a new call to try again.");

    internal static RealtimeSocketTarget ReadTarget(JsonElement lease, DateTimeOffset now)
    {
        if (String(lease, "url") != Endpoint || String(lease, "token") is not { } secret || !Regex.IsMatch(secret, @"\Asat_[A-Za-z0-9_-]{32}\z")
            || Value(lease, "expiresAt") is not { ValueKind: JsonValueKind.Number } expiry || !expiry.TryGetInt64(out var unix)
            || unix <= now.ToUnixTimeSeconds() || unix > now.ToUnixTimeSeconds() + 65)
            throw new ClientFailure("The gateway returned an invalid or expired SuisseSpeech credential.");
        return new(new Uri(Endpoint), ["suisse.v1", "key." + secret]);
    }

    internal static (JsonObject Payload, Dictionary<string, LocalTool> Tools) Setup(JsonObject? native, string? instructions, IEnumerable<LocalTool> tools)
    {
        var payload = new JsonObject();
        if (!string.IsNullOrWhiteSpace(instructions)) payload["instructions"] = instructions;
        foreach (var field in Fields)
            if (native?.TryGetPropertyValue(field, out var value) == true) payload[field] = value?.DeepClone();
        payload["input"] = new JsonObject { ["encoding"] = "pcm16", ["sample_rate_hz"] = InputRate };
        payload["output"] = new JsonObject { ["encoding"] = "pcm16", ["sample_rate_hz"] = OutputRate, ["transport"] = "json" };
        var available = new Dictionary<string, LocalTool>(StringComparer.Ordinal);
        var definitions = new JsonArray();
        foreach (var tool in tools)
        {
            if (tool.RequiresGatewayApproval || tool.RequiresReview || tool.Name is "local_conversations_delete_conversation" or "end_conversation" or "transfer_to_human"
                || !Regex.IsMatch(tool.Name, @"\A[A-Za-z0-9_-]{1,64}\z") || !available.TryAdd(tool.Name, tool)) continue;
            definitions.Add(new JsonObject { ["name"] = tool.Name, ["description"] = tool.Description, ["parameters"] = JsonNode.Parse(tool.Schema.GetRawText()) });
        }
        payload["tools"] = definitions;
        return (payload, available);
    }

    internal async Task StartAsync(JsonObject payload, CancellationToken startup)
    {
        payload["type"] = "session.start";
        await SendAsync(payload, startup).ConfigureAwait(false);
        using var packet = await ReadAsync(startup).ConfigureAwait(false) ?? throw Disconnected();
        var frame = packet.RootElement;
        var input = Value(frame, "input"); var output = Value(frame, "output");
        if (String(frame, "type") != "session.ready" || String(input, "encoding") != "pcm16" || Number(input, "sample_rate_hz") != InputRate
            || String(output, "encoding") != "pcm16" || Number(output, "sample_rate_hz") != OutputRate || String(output, "transport") != "json") throw Disconnected();
        ManualTurns = String(Value(frame, "turn_taking"), "mode") == "manual";
    }

    public async Task<bool> SendPromptAsync(string text)
    {
        if (Ending || complete || string.IsNullOrWhiteSpace(text)) return false;
        await SendAsync(new { type = "text.input", text }, life.Token).ConfigureAwait(false);
        return true;
    }

    public Task CommitAsync() => ManualTurns && !Ending && !complete ? SendAsync(new { type = "input.commit" }, life.Token) : Task.CompletedTask;
    public async Task InterruptAsync()
    {
        if (Ending || complete) return;
        foreach (var index in track.Keys) Audio.Drop(index);
        await MarkAsync(life.Token).ConfigureAwait(false);
        await SendAsync(new { type = "interrupt" }, life.Token).ConfigureAwait(false);
    }

    public async Task StopAsync()
    {
        if (Interlocked.Exchange(ref ending, 1) != 0 || complete) return;
        life.CancelAfter(TimeSpan.FromSeconds(10));
        foreach (var index in track.Keys) Audio.Drop(index);
        await MarkAsync(life.Token).ConfigureAwait(false);
        await SendAsync(new { type = "session.end" }, life.Token).ConfigureAwait(false);
    }

    public async Task CaptureMicrophoneAsync(IPcmAudioSource source, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, life.Token);
        var ct = linked.Token;
        await using var capture = await source.StartAsync(InputRate, ct).ConfigureAwait(false);
        await foreach (var frame in capture.ReadAsync(ct).WithCancellation(ct).ConfigureAwait(false))
        {
            if (Ending || complete) return;
            if (frame.Length % 2 != 0 || frame.Length > 128_000) throw Disconnected();
            for (var offset = 0; offset < frame.Length; offset += 1280)
                await WriteAsync(frame.Slice(offset, Math.Min(1280, frame.Length - offset)), WebSocketMessageType.Binary, ct).ConfigureAwait(false);
        }
    }

    public async Task ReceiveTurnsAsync(IProgress<RealtimeChatUpdate> updates)
    {
        using var pump = CancellationTokenSource.CreateLinkedTokenSource(life.Token);
        var marks = PlaybackMarksAsync(pump.Token);
        try
        {
            while (true)
            {
                using var packet = await ReadAsync(pump.Token).ConfigureAwait(false) ?? throw Disconnected();
                var frame = packet.RootElement;
                var replyId = String(frame, "reply_id") ?? "";
                replies.TryGetValue(replyId, out var reply);
                switch (String(frame, "type"))
                {
                    case "user.transcript.partial": updates.Report(new() { Caption = String(frame, "text") }); break;
                    case "user.transcript.final": PublishText(Role.user, String(frame, "text"), null, frame, updates); break;
                    case "reply.started" when !Ending && replyId.Length > 0 && reply is null:
                        Audio.Start(sequence);
                        track[sequence] = replyId;
                        replies.Add(replyId, new(sequence++));
                        break;
                    case "reply.transcript.delta" when reply is not null:
                        reply.Draft += String(frame, "text");
                        if (reply.Draft.Length > 128_000) throw Disconnected();
                        updates.Report(new() { Caption = reply.Draft });
                        break;
                    case "audio.chunk" when !Ending && reply is not null && String(frame, "data") is { } encoded:
                        var bytes = Convert.FromBase64String(encoded);
                        if (bytes.Length is <= 0 or > 1920 || bytes.Length % 2 != 0) throw Disconnected();
                        Audio.Add(reply.Index, bytes);
                        break;
                    case "audio.clear":
                        if (reply is not null) Audio.Drop(reply.Index);
                        else foreach (var index in track.Keys) Audio.Drop(index);
                        updates.Report(new() { Caption = "" });
                        break;
                    case "reply.audio_done" when reply is not null: Audio.End(reply.Index); break;
                    case "reply.done" when reply is not null && !reply.Done:
                        reply.Done = true;
                        Audio.End(reply.Index);
                        PublishText(Role.assistant, String(frame, "transcript") ?? (String(frame, "status") == "completed" ? reply.Draft : null), reply.Row, frame, updates);
                        replies.Remove(replyId);
                        break;
                    case "tool.call" when !Ending: DispatchTool(frame, updates, pump.Token); break;
                    case "transfer.requested": updates.Report(new() { Notice = $"Transfer requested: {String(frame, "target")}" }); break;
                    case "error":
                        if (String(frame, "code") is { } code && Regex.IsMatch(code, @"\Aagent\.[a-z_]{1,60}\z")) updates.Report(new() { Notice = $"SuisseSpeech: {code}" });
                        break;
                    case "session.complete":
                        complete = true;
                        var row = Message(Role.assistant, [], timestamp: DateTimeOffset.UtcNow);
                        var usage = JsonNode.Parse(frame.GetRawText())!.AsObject();
                        usage["usageScope"] = "session"; usage["usageFinal"] = true;
                        row.Metadata!["providerMetadata"] = JsonSerializer.SerializeToElement(new { suissespeech = usage });
                        if (Number(frame, "duration_s") is { } duration) row.Metadata["usage"] = JsonSerializer.SerializeToElement(new { durationInSeconds = duration });
                        updates.Report(new() { Message = row, Caption = "" });
                        if (!Ending)
                            for (var i = 0; i < 30 && !Audio.Drain(false).Idle; i++) await Task.Delay(100, pump.Token).ConfigureAwait(false);
                        return;
                }
            }
        }
        catch (Exception error) when (error is JsonException or WebSocketException or FormatException || error is OperationCanceledException && !token.IsCancellationRequested)
        { throw Disconnected(); }
        finally
        {
            await pump.CancelAsync().ConfigureAwait(false);
            await marks.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            Audio.Stop();
        }
    }

    private async Task PlaybackMarksAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(240));
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false) && !complete)
        {
            try { await MarkAsync(ct).ConfigureAwait(false); }
            catch (ClientFailure) { return; }
        }
    }

    private async Task MarkAsync(CancellationToken ct)
    {
        await marking.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (var position in Audio.Drain(true).Updates)
            {
                if (track.TryGetValue(position.Index, out var replyId) && position.Seconds > 0)
                    await SendAsync(new { type = "playback.mark", reply_id = replyId, played_ms = (int)Math.Floor(position.Seconds * 1000) }, ct).ConfigureAwait(false);
                if (position.Done) track.TryRemove(position.Index, out _);
            }
        }
        finally { marking.Release(); }
    }

    private void DispatchTool(JsonElement frame, IProgress<RealtimeChatUpdate> updates, CancellationToken ct)
    {
        if (String(frame, "call_id") is not { Length: > 0 } id || !called.Add(id)) return;
        var name = String(frame, "name") ?? "";
        var tool = !toolsStopped && executed < (policy.MaxToolCalls ?? int.MaxValue) ? tools.GetValueOrDefault(name) : null;
        if (tool is not null) { executed++; toolsStopped = policy.StopTools.Contains(name, StringComparer.Ordinal); }
        var input = Value(frame, "arguments");
        _ = ExecuteToolAsync(id, name, input.ValueKind == JsonValueKind.Object ? input.Clone() : JsonSerializer.SerializeToElement(new { }),
            input.ValueKind == JsonValueKind.Object ? tool : null, updates, ct);
    }

    private async Task ExecuteToolAsync(string id, string name, JsonElement input, LocalTool? tool, IProgress<RealtimeChatUpdate> updates, CancellationToken ct)
    {
        var row = Guid.NewGuid().ToString();
        var error = "The client could not complete this tool call.";
        JsonElement? result = null, wire = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(27));
        await Task.Yield();
        try
        {
            if (tool is not null && input.ValueKind == JsonValueKind.Object)
            {
                var execution = await LocalPlugins.ExecuteAsync(tool, input, context, deadline.Token).AsTask().WaitAsync(deadline.Token).ConfigureAwait(false);
                if (execution.Error is null && execution.Output is { } outputValue && Value(outputValue, "isError").ValueKind != JsonValueKind.True)
                {
                    var filtered = output.Filter(LocalToolWire.WithoutResultMetadata(outputValue), structuredText: true);
                    if (Encoding.UTF8.GetByteCount(filtered.GetRawText()) <= 60_000) { result = outputValue; wire = filtered; }
                }
            }
        }
        catch (Exception) when (!ct.IsCancellationRequested) { /* Return a native error result within the provider deadline. */ }
        catch (Exception) { return; }
        if (ct.IsCancellationRequested || Ending) return;
        try
        {
            await SendAsync(new { type = "tool.result", call_id = id, output = wire ?? JsonSerializer.SerializeToElement(new { error }) }, ct).ConfigureAwait(false);
            var part = result is { } content ? JsonSerializer.SerializeToElement(new { type = "dynamic-tool", toolName = name, toolCallId = id, state = "output-available", input, output = content })
                : JsonSerializer.SerializeToElement(new { type = "dynamic-tool", toolName = name, toolCallId = id, state = "output-error", input, errorText = error });
            updates.Report(new() { Message = Message(Role.assistant, [Part(part)], row, DateTimeOffset.UtcNow) });
        }
        catch (Exception exception) when (exception is ClientFailure or OperationCanceledException or ObjectDisposedException) { }
    }

    private static void PublishText(Role role, string? text, string? id, JsonElement frame, IProgress<RealtimeChatUpdate> updates)
    {
        if (string.IsNullOrWhiteSpace(text)) { updates.Report(new() { Caption = "" }); return; }
        var row = Message(role, [new TextUIPart { Text = text }], id, DateTimeOffset.UtcNow);
        row.Metadata!["providerMetadata"] = JsonSerializer.SerializeToElement(new { suissespeech = frame });
        updates.Report(new() { Message = row, Caption = "" });
    }

    private Task SendAsync(object frame, CancellationToken ct) => WriteAsync(JsonSerializer.SerializeToUtf8Bytes(frame), WebSocketMessageType.Text, ct);
    private async Task WriteAsync(ReadOnlyMemory<byte> bytes, WebSocketMessageType type, CancellationToken ct)
    {
        await sending.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (socket.State != WebSocketState.Open) throw Disconnected();
            await socket.SendAsync(bytes, type, true, ct).ConfigureAwait(false);
        }
        catch (WebSocketException) { throw Disconnected(); }
        finally { sending.Release(); }
    }

    private async Task<JsonDocument?> ReadAsync(CancellationToken ct)
    {
        using var data = new MemoryStream();
        ValueWebSocketReceiveResult frame;
        do
        {
            frame = await socket.ReceiveAsync(receiveBuffer.AsMemory(), ct).ConfigureAwait(false);
            if (frame.MessageType == WebSocketMessageType.Close) return null;
            if (frame.MessageType != WebSocketMessageType.Text || data.Length + frame.Count > 4_000_000) throw Disconnected();
            data.Write(receiveBuffer, 0, frame.Count);
        } while (!frame.EndOfMessage);
        return JsonDocument.Parse(data.GetBuffer().AsMemory(0, (int)data.Length));
    }

    private static double? Number(JsonElement frame, string name) => Value(frame, name) is { ValueKind: JsonValueKind.Number } value
        && value.TryGetDouble(out var number) && double.IsFinite(number) && number >= 0 ? number : null;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        await life.CancelAsync().ConfigureAwait(false);
        socket.Dispose(); Audio.Stop(); life.Dispose();
    }
}

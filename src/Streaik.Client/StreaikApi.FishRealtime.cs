using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using static Streaik.Client.RealtimeTranscriptionRequest;

namespace Streaik.Client;

public sealed partial class StreaikApi
{
    public async Task<FishRealtimeChat> ConnectFishRealtimeAsync(CatalogItem model, JsonObject? native,
        string? instructions, IEnumerable<LocalTool> tools, LocalToolContext context, ToolOutputPreferences output, CancellationToken token)
    {
        if (!model.SupportsFishRealtime()) throw new ClientFailure("Choose a Fish Audio Realtime1-Mini model.");
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
        startup.CancelAfter(TimeSpan.FromSeconds(25));
        var socket = new ClientWebSocket();
        var connected = false;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(root, "api/realtime/token/" + model.Id)) { Content = JsonContent.Create(new { }) };
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.CacheControl = new() { NoStore = true };
            using var response = await SendAsync(request, new(ApiOperation.Chat, model, "fishaudio"), startup.Token).ConfigureAwait(false);
            await using var body = await response.Content.ReadAsStreamAsync(startup.Token).ConfigureAwait(false);
            var bytes = new byte[32 * 1024 + 1];
            var length = await body.ReadAtLeastAsync(bytes, bytes.Length, false, startup.Token).ConfigureAwait(false);
            if (length == bytes.Length) throw new ClientFailure("The gateway returned an oversized Fish Audio credential.");
            using var json = JsonDocument.Parse(bytes.AsMemory(0, length));
            var target = FishAudioWire.Target(json.RootElement, "v1/realtime", "realtime-1-mini", DateTimeOffset.UtcNow);
            socket.Options.SetRequestHeader("Authorization", "Bearer " + target.Subprotocols[1]);
            await socket.ConnectAsync(target.Uri, RealtimeSocketHttp, startup.Token).ConfigureAwait(false);
            var selected = tools.Where(tool => !tool.RequiresGatewayApproval && tool.Name is { Length: > 0 and <= 64 }
                && tool.Name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') && tool.Schema.ValueKind == JsonValueKind.Object
                && tool.Schema.GetRawText().Length <= 12_000).DistinctBy(tool => tool.Name).Take(32).ToDictionary(tool => tool.Name, StringComparer.Ordinal);
            var chat = new FishRealtimeChat(socket, selected, context, output, token);
            await chat.StartAsync(native, instructions, startup.Token).ConfigureAwait(false);
            connected = true;
            return chat;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new ClientFailure("The Fish Audio connection timed out."); }
        catch (Exception error) when (error is JsonException or WebSocketException) { throw new ClientFailure("Could not connect to Fish Audio Realtime."); }
        finally { if (!connected) socket.Dispose(); }
    }
}

public sealed class FishRealtimeChat : IRealtimeChatSession
{
    private const int Rate = 24000;
    private readonly WebSocket socket;
    private readonly IReadOnlyDictionary<string, LocalTool> tools;
    private readonly LocalToolContext context;
    private readonly ToolOutputPreferences output;
    private readonly CancellationToken token;
    private readonly SemaphoreSlim sending = new(1);
    private readonly HashSet<string> calls = new(StringComparer.Ordinal);
    private readonly byte[] receiveBuffer = new byte[16 * 1024];
    private int playback;
    private bool activeAudio, interrupted, interruptResponse = true;
    public OmnioAudio Audio { get; } = new(Rate);
    public bool SupportsVideo => false;

    internal FishRealtimeChat(WebSocket socket, IReadOnlyDictionary<string, LocalTool> tools, LocalToolContext context,
        ToolOutputPreferences output, CancellationToken token)
        => (this.socket, this.tools, this.context, this.output, this.token) = (socket, tools, context, output, token);

    internal async Task StartAsync(JsonObject? native, string? instructions, CancellationToken startup)
    {
        var session = (JsonObject?)native?.DeepClone() ?? new();
        session.Remove("model");
        session["type"] = "realtime";
        if (!string.IsNullOrWhiteSpace(instructions)) session["instructions"] ??= instructions;
        var audio = session["audio"] as JsonObject ?? new();
        var input = audio["input"] as JsonObject ?? new();
        var speech = audio["output"] as JsonObject ?? new();
        input["format"] = new JsonObject { ["type"] = "audio/pcm", ["rate"] = Rate };
        if (!input.ContainsKey("transcription")) input["transcription"] = new JsonObject();
        speech["format"] = new JsonObject { ["type"] = "audio/pcm", ["rate"] = Rate };
        if (audio["input"] != input) audio["input"] = input;
        if (audio["output"] != speech) audio["output"] = speech;
        if (session["audio"] != audio) session["audio"] = audio;
        session["tools"] = new JsonArray(tools.Values.Select(tool => (JsonNode?)new JsonObject { ["type"] = "function", ["name"] = tool.Name,
            ["description"] = tool.Description[..Math.Min(1024, tool.Description.Length)], ["parameters"] = JsonNode.Parse(tool.Schema.GetRawText()) }).ToArray());
        bool configured = false;
        while (true)
        {
            using var frame = await ReceiveAsync(startup).ConfigureAwait(false) ?? throw Disconnected();
            var root = frame.RootElement;
            switch (ReadString(root, "type"))
            {
                case "session.created" when !configured:
                    configured = true;
                    await SendAsync(new { type = "session.update", session }, startup).ConfigureAwait(false);
                    break;
                case "session.updated" when configured:
                    var turn = Field(Field(Field(Field(root, "session"), "audio"), "input"), "turn_detection");
                    interruptResponse = Field(turn, "interrupt_response").ValueKind != JsonValueKind.False;
                    return;
                case "error": throw Disconnected();
            }
        }
    }

    public async Task<bool> SendPromptAsync(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 16_000) return false;
        await SendAsync(new { type = "conversation.item.create", item = new { type = "message", role = "user", content = new[] { new { type = "input_text", text } } } }, token).ConfigureAwait(false);
        await SendAsync(new { type = "response.create" }, token).ConfigureAwait(false);
        return true;
    }

    public async Task CaptureMicrophoneAsync(IPcmAudioSource source, CancellationToken cancellationToken)
    {
        await using var capture = await source.StartAsync(Rate, cancellationToken).ConfigureAwait(false);
        using var stopping = cancellationToken.Register(capture.Stop);
        var chunk = new byte[Rate * 2 / 25]; // 40 ms of mono PCM16.
        var used = 0;
        await foreach (var frame in capture.ReadAsync(cancellationToken).WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            for (var offset = 0; offset < frame.Length;)
            {
                var length = Math.Min(frame.Length - offset, chunk.Length - used);
                frame.Slice(offset, length).CopyTo(chunk.AsMemory(used));
                used += length; offset += length;
                if (used != chunk.Length) continue;
                await SendAsync(new { type = "input_audio_buffer.append", audio = Convert.ToBase64String(chunk) }, cancellationToken).ConfigureAwait(false);
                used = 0;
            }
        }
    }

    public Task SendJpegAsync(byte[] jpeg, CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task ReceiveTurnsAsync(IProgress<RealtimeChatUpdate> updates)
    {
        try
        {
            while (true)
            {
                using var frame = await ReceiveAsync(token).ConfigureAwait(false);
                if (frame is null) return;
                var root = frame.RootElement;
                _ = Audio.Drain(false);
                switch (ReadString(root, "type"))
                {
                    case "input_audio_buffer.speech_started" when interruptResponse:
                        interrupted = true; Audio.Stop(); activeAudio = false;
                        break;
                    case "response.created":
                        interrupted = false; activeAudio = false;
                        break;
                    case "response.output_audio.delta" when !interrupted:
                        if (!activeAudio) { Audio.Start(++playback); activeAudio = true; }
                        if (Field(root, "delta") is not { ValueKind: JsonValueKind.String } audio || !audio.TryGetBytesFromBase64(out var pcm)) throw Disconnected();
                        Audio.Add(playback, pcm);
                        break;
                    case "conversation.item.input_audio_transcription.completed":
                        if (ReadString(root, "transcript") is { } input) updates.Report(new(Input: input));
                        break;
                    case "response.output_audio_transcript.delta" or "response.output_text.delta" when !interrupted:
                        if (ReadString(root, "delta") is { } text) updates.Report(new(Text: text));
                        break;
                    case "response.done":
                        if (activeAudio) Audio.End(playback);
                        activeAudio = false;
                        updates.Report(new(TurnComplete: true));
                        break;
                    case "response.function_call_arguments.done":
                        if (ReadString(root, "call_id") is { Length: > 0 and <= 256 } id && calls.Count < 256 && calls.Add(id))
                            _ = ToolAsync(id, ReadString(root, "name"), ReadString(root, "arguments"));
                        break;
                    case "error": throw Disconnected();
                }
            }
        }
        catch (Exception error) when (error is WebSocketException or JsonException) { throw Disconnected(); }
        finally { Audio.Stop(); }
    }

    private async Task ToolAsync(string id, string? name, string? args)
    {
        await Task.Yield(); // Do not block receipt or playback while a configured local tool runs.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(110));
        var wire = "{\"isError\":true,\"message\":\"Tool failed or is unavailable.\"}";
        try
        {
            if (name is not null && tools.TryGetValue(name, out var tool) && args is { Length: <= 65_536 })
            {
                using var document = JsonDocument.Parse(args.Length == 0 ? "{}" : args);
                var result = await LocalPlugins.ExecuteAsync(tool, document.RootElement, context, timeout.Token).ConfigureAwait(false);
                if (result.Error is null && result.Output is { } value)
                {
                    var filtered = output.Filter(LocalToolWire.WithoutResultMetadata(value), structuredText: true).GetRawText();
                    if (Encoding.UTF8.GetByteCount(filtered) <= 48_000) wire = filtered;
                }
            }
        }
        catch (Exception) { }
        try { await SendAsync(new { type = "conversation.item.create", item = new { type = "function_call_output", call_id = id, output = wire } }, token).ConfigureAwait(false); }
        catch (Exception error) when (error is OperationCanceledException or ClientFailure or ObjectDisposedException) { }
    }

    private async Task SendAsync(object frame, CancellationToken cancellationToken)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(frame);
        if (data.Length > 240 * 1024) throw Disconnected();
        await sending.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await socket.SendAsync(data.AsMemory(), WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false); }
        catch (WebSocketException) { throw Disconnected(); }
        finally { sending.Release(); }
    }

    private async Task<JsonDocument?> ReceiveAsync(CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        ValueWebSocketReceiveResult frame;
        do
        {
            frame = await socket.ReceiveAsync(receiveBuffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (frame.MessageType == WebSocketMessageType.Close) return null;
            if (frame.MessageType != WebSocketMessageType.Text || buffer.Length + frame.Count > 240 * 1024) throw Disconnected();
            buffer.Write(receiveBuffer, 0, frame.Count);
        } while (!frame.EndOfMessage);
        return JsonDocument.Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length));
    }

    public ValueTask DisposeAsync() { socket.Dispose(); return ValueTask.CompletedTask; }
    private static ClientFailure Disconnected() => new("The Fish Audio Realtime voice session disconnected or was rejected.");
}

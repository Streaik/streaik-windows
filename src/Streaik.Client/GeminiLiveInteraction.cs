using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Streaik.Vercel.Models;
using static Streaik.Client.RealtimeTranscriptionRequest;

namespace Streaik.Client;

public sealed class GeminiLiveInteraction : IRealtimeChatSession
{
    private const int ChunkBytes = 1280; // 40 ms, 16 kHz mono signed LE PCM
    private readonly CatalogItem model;
    private readonly string id;
    private readonly Func<CancellationToken, Task<WebSocket>> connect;
    private readonly IReadOnlyDictionary<string, LocalTool> tools;
    private readonly LocalToolContext context;
    private readonly ToolOutputPreferences output;
    private readonly CancellationTokenSource lifetime;
    private readonly CancellationToken token;
    private readonly SemaphoreSlim sending = new(1);
    private readonly Channel<byte[]> microphone = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(2) { FullMode = BoundedChannelFullMode.DropOldest });
    private WebSocket? socket;
    private int stopping, disposed;
    private int audioStream = 1;
    private long lastFrame;

    private GeminiLiveInteraction(CatalogItem model, string id, Func<CancellationToken, Task<WebSocket>> connect,
        IReadOnlyDictionary<string, LocalTool> tools, LocalToolContext context, ToolOutputPreferences output, CancellationToken cancellationToken)
    {
        (this.model, this.id, this.connect, this.tools, this.context, this.output) = (model, id, connect, tools, context, output);
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        token = lifetime.Token;
        Audio.Start(audioStream);
    }

    public OmnioAudio Audio { get; } = new(24_000);
    private bool Duplex => model.Id == RealtimeChatModels.Duplex;
    public bool SupportsText => !Duplex;
    public bool SupportsVideo => model.SupportsCamera();

    internal static async Task<GeminiLiveInteraction> StartAsync(CatalogItem model, string id, Func<CancellationToken, Task<WebSocket>> connect,
        IReadOnlyDictionary<string, LocalTool> tools, LocalToolContext context, ToolOutputPreferences output,
        CancellationToken cancellationToken, CancellationToken startup)
    {
        var session = new GeminiLiveInteraction(model, id, connect, tools, context, output, cancellationToken);
        try { session.socket = await session.ConnectAsync(startup).ConfigureAwait(false); return session; }
        catch { await session.DisposeAsync().ConfigureAwait(false); throw; }
    }

    private async Task<WebSocket> ConnectAsync(CancellationToken cancellationToken)
    {
        var connection = await connect(cancellationToken).ConfigureAwait(false);
        try
        {
            await WriteAsync(connection, new { event_type = "interaction.connect", id }, cancellationToken).ConfigureAwait(false);
            using var frame = await ReadAsync(connection, cancellationToken).ConfigureAwait(false);
            if (frame is null || ReadString(frame.RootElement, "event_type") != "interaction.connected")
                throw new ClientFailure("Google did not accept the Gemini Live interaction.");
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    public Task<bool> SendPromptAsync(string text) => !SupportsText || string.IsNullOrWhiteSpace(text) || text.Length > 16_000
        ? Task.FromResult(false) : SendAsync(new { event_type = "input", content = new[] { new { type = "text", text } } }, token);

    public async Task CaptureMicrophoneAsync(IPcmAudioSource source, CancellationToken cancellationToken)
    {
        var buffer = new byte[ChunkBytes];
        var count = 0;
        var sent = false;
        try
        {
            await using var capture = await source.StartAsync(16_000, cancellationToken).ConfigureAwait(false);
            await foreach (var frame in capture.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if ((frame.Length & 1) != 0) throw new ClientFailure("The microphone returned invalid audio.");
                var rest = frame;
                while (!rest.IsEmpty)
                {
                    var length = Math.Min(rest.Length, ChunkBytes - count);
                    rest[..length].CopyTo(buffer.AsMemory(count));
                    rest = rest[length..]; count += length;
                    if (count != ChunkBytes) continue;
                    cancellationToken.ThrowIfCancellationRequested();
                    if (Duplex) { microphone.Writer.TryWrite(buffer); buffer = new byte[ChunkBytes]; }
                    else sent |= await SendAudioAsync(buffer, cancellationToken).ConfigureAwait(false);
                    count = 0;
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            throw new ClientFailure("The microphone stopped unexpectedly.");
        }
        finally
        {
            while (microphone.Reader.TryRead(out _)) { }
            if (!Duplex && sent && !token.IsCancellationRequested && Volatile.Read(ref stopping) == 0)
            {
                try { await SendAsync(new { event_type = "input.audio.stop" }, token).ConfigureAwait(false); }
                catch (Exception error) when (error is OperationCanceledException or ClientFailure or ObjectDisposedException) { }
            }
        }
    }

    private Task<bool> SendAudioAsync(byte[] pcm, CancellationToken cancellationToken)
        => SendAsync(new { event_type = "input.audio.append", data = Convert.ToBase64String(pcm) }, cancellationToken, opportunistic: true);

    private async Task SendDuplexAudioAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(40));
        var silence = new byte[ChunkBytes];
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false) && Volatile.Read(ref stopping) == 0)
            await SendAudioAsync(microphone.Reader.TryRead(out var pcm) ? pcm : silence, cancellationToken).ConfigureAwait(false);
    }

    public async Task SendJpegAsync(byte[] jpeg, CancellationToken cancellationToken)
    {
        if (!SupportsVideo || jpeg.Length is 0 or > 180_000) return;
        var now = Stopwatch.GetTimestamp();
        if (lastFrame != 0 && Stopwatch.GetElapsedTime(lastFrame, now) < TimeSpan.FromSeconds(1)) return;
        if (await SendAsync(new { event_type = "input.video.append", mime_type = "image/jpeg", data = Convert.ToBase64String(jpeg) },
            cancellationToken, opportunistic: true).ConfigureAwait(false)) lastFrame = now;
    }

    public void Stop()
    {
        if (Interlocked.Exchange(ref stopping, 1) != 0) return;
        Audio.Stop();
        lifetime.CancelAfter(TimeSpan.FromMilliseconds(1200));
        _ = CompleteAsync();
    }

    private async Task CompleteAsync()
    {
        try { await SendAsync(new { event_type = "interaction.complete" }, token, terminal: true).ConfigureAwait(false); }
        catch (Exception error) when (error is OperationCanceledException or ClientFailure or ObjectDisposedException) { }
    }

    private async Task<bool> SendAsync(object value, CancellationToken cancellationToken, bool opportunistic = false, bool terminal = false)
    {
        if (opportunistic) { if (!sending.Wait(0, cancellationToken)) return false; }
        else await sending.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref stopping) != 0 && !terminal || socket is not { State: WebSocketState.Open } active) return false;
            await WriteAsync(active, value, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (WebSocketException) when (opportunistic) { return false; } // The receive loop owns reconnect/terminal handling.
        catch (WebSocketException) { throw new ClientFailure("The Gemini Live connection was interrupted."); }
        finally { sending.Release(); }
    }

    public async Task ReceiveTurnsAsync(IProgress<RealtimeChatUpdate> updates)
    {
        using var media = CancellationTokenSource.CreateLinkedTokenSource(token);
        var pacing = Duplex ? SendDuplexAudioAsync(media.Token) : Task.CompletedTask;
        using var toolWork = CancellationTokenSource.CreateLinkedTokenSource(token);
        var transcripts = new Dictionary<string, (Role Role, string Text)>(StringComparer.Ordinal);
        var finished = new HashSet<string>(StringComparer.Ordinal);
        var calls = new HashSet<string>(StringComparer.Ordinal);
        var usageEvents = new HashSet<string>(StringComparer.Ordinal);
        var stepUsage = new Dictionary<int, JsonElement>();
        JsonElement usage = default;
        var usageFinal = false;
        try
        {
            while (socket is { } current)
            {
                using var document = await ReadAsync(current, token).ConfigureAwait(false);
                if (document is null) break;
                var frame = document.RootElement;
                var kind = ReadString(frame, "event_type");
                if (kind is "interaction.status_update" or "interaction.completed" or "interaction.cancelled" or "step.stop" or "step.delta")
                {
                    var sample = kind == "step.delta" ? Field(Field(frame, "metadata"), "total_usage") : Field(frame, "usage");
                    var step = kind == "step.stop" ? Field(frame, "step_usage") : default;
                    if ((RealtimeUsage.Has(sample) || RealtimeUsage.Has(step)) && (ReadString(frame, "event_id") is not { } eventId || usageEvents.Add(eventId)))
                    {
                        usage = RealtimeUsage.Merge(usage, sample);
                        if (RealtimeUsage.Has(step) && Field(frame, "index") is { ValueKind: JsonValueKind.Number } index && index.TryGetInt32(out var number) && number >= 0)
                            stepUsage[number] = step.Clone();
                        usageFinal |= (kind is "interaction.completed" or "interaction.cancelled") && RealtimeUsage.Has(sample);
                    }
                }
                switch (kind)
                {
                    case "interaction.requires_reconnection" when Volatile.Read(ref stopping) == 0:
                        await ReconnectAsync(current).ConfigureAwait(false);
                        break;
                    case "interaction.cancelled" or "interaction.completed": return;
                    case "interaction.status_update" when ReadString(frame, "status") == "idle" && !Duplex:
                        updates.Report(new(TurnComplete: true));
                        break;
                    case "interaction.status_update" when ReadString(frame, "status") == "failed":
                    case "error": throw new ClientFailure("The Gemini Live interaction failed.");
                    case "output.interrupted" when !Duplex:
                        Audio.Stop(); Audio.Start(++audioStream); Audio.Drain(progress: false);
                        break;
                    case "output.audio.append" when Volatile.Read(ref stopping) == 0 && ReadString(frame, "data") is { Length: > 0 } data:
                        var pcm = Convert.FromBase64String(data);
                        if (Duplex) Audio.AddLatest(audioStream, pcm, 12_000); // 250 ms at 24 kHz
                        else Audio.Add(audioStream, pcm);
                        break;
                    case "output.transcript.start" when ReadString(frame, "transcript_id") is { Length: > 0 } started && !finished.Contains(started):
                        transcripts.TryAdd(started, (ReadString(frame, "source") == "user" ? Role.user : Role.assistant, ""));
                        break;
                    case "output.transcript.delta" when ReadString(frame, "transcript_id") is { } delta && transcripts.TryGetValue(delta, out var transcript)
                        && ReadString(frame, "transcription_type") != "interim" && ReadString(frame, "text") is { Length: > 0 } text:
                        transcripts[delta] = (transcript.Role, transcript.Text + text[..Math.Min(text.Length, 32_000 - transcript.Text.Length)]);
                        break;
                    case "output.transcript.stop" when ReadString(frame, "transcript_id") is { } ended:
                        Publish(ended);
                        break;
                    case "function_call" when Volatile.Read(ref stopping) == 0 && ReadString(frame, "call_id") is { Length: > 0 } callId &&
                        ReadString(frame, "name") is { Length: > 0 } name && calls.Add(callId):
                        _ = ExecuteAsync(callId, name, Field(frame, "arguments").ValueKind == JsonValueKind.Undefined
                            ? JsonSerializer.SerializeToElement(new { }) : Field(frame, "arguments").Clone(), updates, toolWork.Token);
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (Volatile.Read(ref stopping) != 0) { }
        catch (Exception error) when (error is JsonException or FormatException or WebSocketException)
        { throw new ClientFailure("The Gemini Live session disconnected."); }
        finally
        {
            toolWork.Cancel();
            media.Cancel();
            await pacing.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            foreach (var transcript in transcripts.Keys.ToArray()) Publish(transcript);
            if (RealtimeUsage.Has(usage) || stepUsage.Count > 0)
            {
                var row = PortableConversations.Message(Role.assistant, [], timestamp: DateTimeOffset.UtcNow);
                row.Metadata!["model"] = model.Id;
                RealtimeUsage.Apply(row, usage, "google-interaction", "session", final: usageFinal, steps: stepUsage);
                updates.Report(new() { Message = row });
            }
        }

        void Publish(string key)
        {
            if (transcripts.Remove(key, out var value) && !string.IsNullOrWhiteSpace(value.Text))
                updates.Report(new() { Message = Message(value.Role, [new TextUIPart { Text = value.Text }]) });
            finished.Add(key);
        }
    }

    private async Task ReconnectAsync(WebSocket current)
    {
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
        startup.CancelAfter(TimeSpan.FromSeconds(20));
        await sending.WaitAsync(startup.Token).ConfigureAwait(false);
        try
        {
            using var detach = CancellationTokenSource.CreateLinkedTokenSource(startup.Token);
            detach.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                if (current.State == WebSocketState.Open)
                    await WriteAsync(current, new { event_type = "interaction.disconnect" }, detach.Token).ConfigureAwait(false);
                if (current.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    await current.CloseAsync(WebSocketCloseStatus.NormalClosure, null, detach.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is WebSocketException or OperationCanceledException) { }
            finally { current.Dispose(); socket = null; }
            if (Volatile.Read(ref stopping) == 0) socket = await ConnectAsync(startup.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new ClientFailure("Gemini Live could not reconnect in time."); }
        finally { sending.Release(); }
    }

    private async Task ExecuteAsync(string callId, string name, JsonElement input, IProgress<RealtimeChatUpdate> updates, CancellationToken cancellationToken)
    {
        await Task.Yield(); // Never block the audio/event receive loop on client tools.
        try
        {
            string? error = null;
            JsonElement? visual = null, wire = null;
            if (!tools.TryGetValue(name, out var tool)) error = "The tool is not enabled.";
            else
            {
                try
                {
                    var result = await LocalPlugins.ExecuteAsync(tool, input, context, cancellationToken).ConfigureAwait(false);
                    error = result.Error;
                    visual = result.Output;
                    if (visual is { } value)
                    {
                        if (Field(value, "isError").ValueKind == JsonValueKind.True || Field(value, "is_error").ValueKind == JsonValueKind.True)
                            error ??= "The tool returned an error.";
                        wire = output.Filter(LocalToolWire.WithoutResultMetadata(value), structuredText: true);
                    }
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested) { error = "The client could not complete the tool call."; }
            }
            cancellationToken.ThrowIfCancellationRequested();
            var sent = await SendAsync(new { event_type = "function_result", call_id = callId, name, is_error = error is not null,
                result = error is not null ? (object)new { error } : wire }, cancellationToken).ConfigureAwait(false);
            if (sent && tool is not null) updates.Report(new() { Message = Message(Role.assistant, [new ToolInvocationPart
            {
                Type = "dynamic-tool", ToolCallId = callId, ToolName = name, Input = input, Output = visual ?? JsonSerializer.SerializeToElement<object?>(null),
                State = error is null ? "output-available" : "output-error", ErrorText = error,
            }]) });
        }
        catch (Exception error) when (error is OperationCanceledException or ClientFailure or ObjectDisposedException) { }
    }

    private UIMessage Message(Role role, List<UIMessagePart> parts)
    {
        var row = PortableConversations.Message(role, parts, timestamp: DateTimeOffset.UtcNow);
        if (role == Role.assistant) { row.Metadata!["model"] = model.Id; row.Metadata["provider"] = "google"; }
        return row;
    }

    private static async Task<JsonDocument?> ReadAsync(WebSocket connection, CancellationToken token)
    {
        var buffer = new byte[16 * 1024];
        using var content = new MemoryStream();
        ValueWebSocketReceiveResult result;
        do
        {
            result = await connection.ReceiveAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            if (result.MessageType != WebSocketMessageType.Text || content.Length + result.Count > 512_000)
                throw new JsonException("Invalid Gemini Live message.");
            content.Write(buffer, 0, result.Count);
        } while (!result.EndOfMessage);
        return JsonDocument.Parse(content.GetBuffer().AsMemory(0, (int)content.Length));
    }

    private static ValueTask WriteAsync(WebSocket connection, object value, CancellationToken token)
        => connection.SendAsync(JsonSerializer.SerializeToUtf8Bytes(value).AsMemory(), WebSocketMessageType.Text, true, token);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        await lifetime.CancelAsync().ConfigureAwait(false);
        socket?.Dispose();
        Audio.Stop();
        lifetime.Dispose();
    }
}

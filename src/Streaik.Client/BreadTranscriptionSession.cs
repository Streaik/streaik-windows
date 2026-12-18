using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using static Streaik.Client.RealtimeTranscriptionRequest;

namespace Streaik.Client;

internal static class BreadTranscriptionSession
{
    private const int Rate = 16000, FrameBytes = 3200, MaxMessage = 4_000_000;

    internal static async Task<Transcript> RunAsync(RealtimeSocketTarget target, HttpMessageInvoker transport, IPcmAudioSource source,
        CancellationToken stop, CancellationToken cancellation, CancellationToken startup, IProgress<RealtimeTranscriptionUpdate>? preview,
        Action listening, IProgress<string>? turns)
    {
        var state = new BreadTranscriptionState(preview, turns);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        using var drain = stop.Register(() => lifetime.CancelAfter(TimeSpan.FromSeconds(15)));
        var queue = Channel.CreateBounded<byte[]>(256);
        var buffer = new byte[8192];
        Task? capture = null;
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                lifetime.Token.ThrowIfCancellationRequested();
                var resuming = attempt > 0;
                var uri = target.Uri;
                if (resuming)
                {
                    if (state.ResumeToken is not { } resume || state.ResumeExpires <= DateTimeOffset.UtcNow || attempt > 3)
                        throw Disconnected();
                    uri = new(uri.AbsoluteUri + "&resume_token=" + Uri.EscapeDataString(resume));
                }
                state.Connect(resuming);
                using var socket = new ClientWebSocket();
                if (!resuming) foreach (var protocol in target.Subprotocols) socket.Options.AddSubProtocol(protocol);
                using var setup = CancellationTokenSource.CreateLinkedTokenSource(resuming ? lifetime.Token : startup);
                setup.CancelAfter(TimeSpan.FromSeconds(20));
                using var connection = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                var ct = connection.Token;
                Task? send = null;
                Task? receive = null;
                var finalizing = 0;
                try
                {
                    await socket.ConnectAsync(uri, transport, setup.Token).ConfigureAwait(false);
                    while (!state.Ready)
                    {
                        using var packet = await ReadAsync(socket, buffer, setup.Token).ConfigureAwait(false);
                        state.Receive(packet.RootElement, false);
                    }
                    if (capture is null)
                    {
                        var microphone = await source.StartAsync(Rate, setup.Token).ConfigureAwait(false);
                        capture = CaptureAsync(microphone, queue.Writer, stop, lifetime.Token);
                        listening();
                    }
                    send = SendAsync();
                    receive = ReceiveAsync();
                    var completed = await Task.WhenAny(send, receive).ConfigureAwait(false);
                    await completed.ConfigureAwait(false);
                    if (completed == send) await receive.ConfigureAwait(false);
                    return state.Snapshot();
                }
                catch (RetryableDisconnect) when (state.ResumeToken is not null) { }
                catch (WebSocketException) when (!state.Terminal && state.ResumeToken is not null
                    && (socket.CloseStatus is null || (int)socket.CloseStatus is 1006 or 4503)) { }
                finally
                {
                    await connection.CancelAsync().ConfigureAwait(false);
                    socket.Abort();
                    if (send is not null) await send.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    if (receive is not null) await receive.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }

                async Task SendAsync()
                {
                    foreach (var frame in state.Replay()) await SendFrame(frame).ConfigureAwait(false);
                    await foreach (var bytes in queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                        await SendFrame(state.Enqueue(bytes)).ConfigureAwait(false);
                    Volatile.Write(ref finalizing, 1);
                    await socket.SendAsync("{\"type\":\"finalize\",\"ack\":true}"u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
                }

                async ValueTask SendFrame(BreadTranscriptionState.Frame frame)
                {
                    state.MarkSent(frame.End);
                    await socket.SendAsync(frame.Bytes, WebSocketMessageType.Binary, true, ct).ConfigureAwait(false);
                }

                async Task ReceiveAsync()
                {
                    while (true)
                    {
                        using var packet = await ReadAsync(socket, buffer, ct).ConfigureAwait(false);
                        if (state.Receive(packet.RootElement, Volatile.Read(ref finalizing) != 0)) return;
                    }
                }
            }
        }
        catch (RetryableDisconnect) { throw Disconnected(); }
        finally
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            if (capture is not null) await capture.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private static async Task CaptureAsync(IPcmAudioCapture microphone, ChannelWriter<byte[]> queue, CancellationToken stop, CancellationToken ct)
    {
        try
        {
            await using (microphone.ConfigureAwait(false))
            using (stop.Register(microphone.Stop))
            using (ct.Register(microphone.Stop))
                await foreach (var pcm in microphone.ReadAsync(ct).WithCancellation(ct).ConfigureAwait(false))
                {
                    if (pcm.Length % 2 != 0 || pcm.Length > 128_000) throw new ClientFailure("The microphone returned an invalid audio frame.");
                    for (int i = 0; i < pcm.Length; i += FrameBytes)
                        await queue.WriteAsync(pcm.Slice(i, Math.Min(FrameBytes, pcm.Length - i)).ToArray(), ct).ConfigureAwait(false);
                }
            if (!stop.IsCancellationRequested) throw new ClientFailure("The microphone stopped unexpectedly.");
            queue.TryComplete();
        }
        catch (Exception error) { queue.TryComplete(error); throw; }
    }

    private static async Task<JsonDocument> ReadAsync(WebSocket socket, byte[] buffer, CancellationToken ct)
    {
        using var message = new MemoryStream();
        ValueWebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                if ((int?)socket.CloseStatus is 1006 or 4503) throw new RetryableDisconnect();
                throw Disconnected();
            }
            if (result.MessageType != WebSocketMessageType.Text || message.Length + result.Count > MaxMessage) throw Disconnected();
            message.Write(buffer, 0, result.Count);
        } while (!result.EndOfMessage);
        return JsonDocument.Parse(message.GetBuffer().AsMemory(0, (int)message.Length));
    }

    private sealed class RetryableDisconnect : Exception;
    internal static ClientFailure Disconnected() => new("BreadTTS microphone transcription disconnected or failed.");
}

// Rebase provider timestamps to the same local sample clock across reconnects.
internal sealed class BreadTranscriptionState(IProgress<RealtimeTranscriptionUpdate>? preview, IProgress<string>? turns)
{
    internal sealed record Frame(long Start, long End, ReadOnlyMemory<byte> Bytes);
    private readonly object gate = new();
    private readonly LinkedList<Frame> frames = new();
    private readonly List<TranscriptSegment> segments = [];
    private const long BufferLimit = 3_000_000;
    private const int TextLimit = 2_000_000;
    private long captured, sent, offset, upstreamBase, upstreamLimit, confirmed, seq = -1;
    private long? pendingTurn;
    private bool resuming, sessionSeen;
    private string? session;
    private string text = "", pending = "";
    internal bool Ready { get; private set; }
    internal bool Terminal { get; private set; }
    internal string? ResumeToken { get; private set; }
    internal DateTimeOffset ResumeExpires { get; private set; }

    internal void Connect(bool isResume)
    {
        resuming = isResume;
        if (Ready) upstreamLimit = offset + sent;
        Ready = false;
        sessionSeen = false;
        seq = -1;
        sent = frames.First?.Value.Start ?? captured;
        if (isResume) Publish("");
    }

    internal Frame Enqueue(byte[] pcm)
    {
        lock (gate)
        {
            var frame = new Frame(captured, captured + pcm.Length / 2, pcm);
            if (frame.End - (frames.First?.Value.Start ?? frame.Start) > BufferLimit)
                throw new ClientFailure("BreadTTS has not confirmed enough microphone audio to continue safely.");
            captured = frame.End;
            frames.AddLast(frame);
            return frame;
        }
    }

    internal Frame[] Replay() { lock (gate) return [.. frames]; }
    internal void MarkSent(long end) { lock (gate) sent = end; }
    internal Transcript Snapshot() { lock (gate) return new(text, [.. segments]); }

    internal bool Receive(JsonElement packet, bool finalizing)
    {
        lock (gate)
        {
            var type = ReadString(packet, "type");
            if (type == "closing" || type == "error" && ReadString(packet, "code") is not ("engine_unavailable" or "bad_config" or "bad_audio" or "bad_message"))
            {
                Terminal = true;
                throw new ClientFailure("BreadTTS ended the microphone session.");
            }
            if (type == "session")
            {
                var incoming = ReadString(packet, "session_id");
                if (incoming is not { Length: > 5 and <= 256 } || !incoming.StartsWith("sess_", StringComparison.Ordinal)
                    || resuming && incoming != session) throw BreadTranscriptionSession.Disconnected();
                session = incoming;
                sessionSeen = true;
                return false;
            }
            if (type == "ready")
            {
                var position = resuming ? Long(packet, "mic_position") : 0;
                if (Ready || !sessionSeen || (Field(packet, "resumed").ValueKind == JsonValueKind.True) != resuming
                    || position is not { } start || start < upstreamBase || start > upstreamLimit || ReadResumeToken(packet) is null)
                    throw BreadTranscriptionSession.Disconnected();
                upstreamBase = start;
                offset = start - sent;
                Ready = true;
            }
            if (!Ready) return false;
            if (Long(packet, "seq") is { } sequence)
            {
                if (sequence <= seq) return false;
                seq = sequence;
            }
            if (type is "ready" or "resume_token" && ReadResumeToken(packet) is { } credential)
            {
                ResumeToken = credential;
                ResumeExpires = DateTimeOffset.UtcNow.AddMinutes(5);
            }
            if (type == "partial" && !finalizing) Publish(Text(packet));
            if (type == "speech_started" && resuming && pending.Length > 0 && Long(packet, "turn_id") is { } resumedTurn) pendingTurn = resumedTurn;
            if (type == "final")
            {
                var from = Long(packet, "start_ms"); var to = Long(packet, "end_ms");
                if (from is null || to is null || from > to || to > 86_400_000) throw BreadTranscriptionSession.Disconnected();
                var end = to.Value * 16 - offset;
                if (end <= confirmed) return false;
                if (end > sent + 16) throw BreadTranscriptionSession.Disconnected();
                var start = Math.Max(confirmed, from.Value * 16 - offset);
                confirmed = Math.Min(end, sent);
                while (frames.First is { Value.End: var covered } && covered <= confirmed) frames.RemoveFirst();
                if (frames.First is { } head && head.Value.Start < confirmed)
                    head.Value = head.Value with { Bytes = head.Value.Bytes[(int)((confirmed - head.Value.Start) * 2)..], Start = confirmed };
                var next = Text(packet);
                if (next.Length > 0 && turns is not null)
                {
                    pendingTurn = Long(packet, "turn_id");
                    pending = Join(pending, next);
                }
                else if (next.Length > 0)
                {
                    if (segments.Count >= 100_000) throw BreadTranscriptionSession.Disconnected();
                    text = Join(text, next);
                    segments.Add(new(next, start / 16000d, end / 16000d));
                }
                Publish("");
            }
            if (type == "speech_ended" && !finalizing && turns is not null && pending.Length > 0
                && (pendingTurn is null || pendingTurn == Long(packet, "turn_id")))
            {
                var complete = pending;
                pending = "";
                pendingTurn = null;
                turns.Report(complete);
            }
            return type == "finalized" && finalizing;
        }
    }

    private void Publish(string interim) => preview?.Report(new(Snapshot(), interim));
    private static long? Long(JsonElement packet, string name) => Field(packet, name) is { ValueKind: JsonValueKind.Number } value
        && value.TryGetInt64(out var number) && number >= 0 ? number : null;
    private static string Text(JsonElement packet) => ReadString(packet, "text") is { Length: <= TextLimit } value ? value.Trim() : "";
    private static string Join(string a, string b) => a.Length + b.Length + 1 > TextLimit ? throw BreadTranscriptionSession.Disconnected()
        : a.Length == 0 ? b : $"{a} {b}";
    private static string? ReadResumeToken(JsonElement packet) => ReadString(packet, "resume_token") is { Length: > 3 } token
        && token.StartsWith("rs_", StringComparison.Ordinal) && IsProtocolToken(token) ? token : null;
}

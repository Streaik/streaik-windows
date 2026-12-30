using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using static Streaik.Client.RealtimeTranscriptionRequest;

namespace Streaik.Client;

internal sealed class MeetWaveSession(RealtimeTranscriptionRequest request, CancellationToken stop,
    IProgress<RealtimeTranscriptionUpdate>? preview, IProgress<string>? turns, Action? speechStarted)
{
    private const int BytesPerSecond = 32000;
    private readonly List<TranscriptSegment> segments = [];
    private readonly List<JsonElement> words = [];
    private readonly Queue<double> pauses = new();
    private readonly List<byte> backlog = [];
    private string? session, transcript;
    private string text = "", pending = "", partial = "";
    private double end, partialEnd, lastSpeech;
    private long ack, recorded;
    private bool speaking;
    private OpenAIChatAudio? detector;
    internal static bool Live(string? language) => language is "en" or "es" or "pt" or "ru" or "de" or "fr" or "it";
    private static ClientFailure Invalid() => new("Invalid or interrupted MeetWave session.");
    private static double Time(JsonElement packet, string name) => Field(packet, name) is { ValueKind: JsonValueKind.Number } number
        && number.TryGetDouble(out var value) && double.IsFinite(value) && value >= 0 ? value : throw Invalid();

    // Audio and socket events are processed on one loop. Never run detection on replayed bytes.
    internal async Task AudioAsync(ReadOnlyMemory<byte> frame)
    {
        recorded += frame.Length;
        if (turns == null || stop.IsCancellationRequested) return;
        detector ??= new(16000, quietMs: 800, maxMs: null, onSpeech: () =>
        {
            lastSpeech = (double)recorded / BytesPerSecond;
            if (!speaking) speechStarted?.Invoke();
            speaking = true;
        });
        await detector.PushAsync(frame, _ => ValueTask.CompletedTask, () =>
        {
            speaking = false;
            pauses.Enqueue(lastSpeech);
            Commit();
            return ValueTask.CompletedTask;
        }).ConfigureAwait(false);
    }

    private void Commit()
    {
        if (turns == null || stop.IsCancellationRequested || pending.Length == 0 || partial.Length > 0) return;
        while (pauses.TryPeek(out var old) && old < end - 0.8) pauses.Dequeue();
        // A forced boundary can split a word. Never treat its continuation as timing jitter.
        var tolerance = end - segments[^1].StartSecond >= 19.8 ? 0 : 0.25;
        if (!pauses.TryPeek(out var pause) || end + tolerance < pause) return;
        pauses.Dequeue();
        var turn = pending.Trim();
        pending = "";
        if (turn.Length > 0) turns.Report(turn);
    }

    internal void Phrase(JsonElement packet)
    {
        var start = Time(packet, "start");
        var through = Time(packet, "end");
        var phrase = ReadString(packet, "text") ?? throw Invalid();
        if (start > through) throw Invalid();
        if (through <= end || string.IsNullOrWhiteSpace(phrase)) return;
        if (ReadString(packet, "type") == "partial") { partial = phrase; partialEnd = through; }
        else
        {
            var tight = Field(packet, "joins_previous").ValueKind == JsonValueKind.True;
            text += (tight || text.Length == 0 ? "" : " ") + phrase;
            if (turns != null) pending += (tight || pending.Length == 0 ? "" : " ") + phrase;
            segments.Add(new(phrase, start, through));
            if (Field(packet, "words") is { ValueKind: JsonValueKind.Array } list)
                words.AddRange(list.EnumerateArray().Select(word => word.Clone()));
            end = through;
            if (partialEnd <= end || start <= partialEnd && partialEnd - end < 0.25) partial = "";
            Commit();
        }
        preview?.Report(new(new(text, segments.ToArray(), end, request.MeetWaveLanguage) { Words = JsonSerializer.SerializeToElement(words) }, partial));
    }

    private static async IAsyncEnumerable<byte[]> Frames(IPcmAudioCapture capture, [EnumeratorCancellation] CancellationToken ct)
    {
        var block = new byte[3200];
        var used = 0;
        await foreach (var frame in capture.ReadAsync(ct).WithCancellation(ct).ConfigureAwait(false))
        {
            var rest = frame;
            while (!rest.IsEmpty)
            {
                var size = Math.Min(block.Length - used, rest.Length);
                rest[..size].CopyTo(block.AsMemory(used));
                rest = rest[size..]; used += size;
                if (used != block.Length) continue;
                yield return block;
                block = new byte[3200]; used = 0;
            }
        }
        if (used >= 640) yield return block[..(used & ~1)];
    }

    internal async Task<string> RunAsync(Func<CancellationToken, Task<WebSocket>> connect, IPcmAudioSource source, Action listening, CancellationToken ct)
    {
        if (request.MeetWaveTier is not ("text" or "speakers" or "names") || turns != null && !Live(request.MeetWaveLanguage)) throw Invalid();
        using var run = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var onStop = stop.Register(() => run.CancelAfter(TimeSpan.FromSeconds(20)));
        IPcmAudioCapture? capture = null;
        IAsyncEnumerator<byte[]>? frames = null;
        Task<bool>? next = null;
        CancellationTokenRegistration stopCapture = default;
        try
        {
            for (var attempt = 0; attempt < 4; attempt++)
            {
                var packetBuffer = new byte[8192];
                using var startup = CancellationTokenSource.CreateLinkedTokenSource(run.Token);
                startup.CancelAfter(TimeSpan.FromSeconds(25));
                using var socket = await connect(startup.Token).ConfigureAwait(false);
                try
                {
                    var config = new JsonObject { ["type"] = "config", ["tier"] = request.MeetWaveTier, ["language"] = request.MeetWaveLanguage,
                        ["encoding"] = "pcm_s16le", ["sample_rate"] = 16000 };
                    if (session != null) config["resume"] = new JsonObject { ["session_id"] = session, ["from_s"] = (double)ack / BytesPerSecond, ["last_final_end"] = end };
                    await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(config).AsMemory(), WebSocketMessageType.Text, true, startup.Token).ConfigureAwait(false);
                    using var first = await RealtimeTranscriptionSession.ReadPacketAsync(socket, packetBuffer, startup.Token).ConfigureAwait(false) ?? throw Invalid();
                    var ready = first.RootElement;
                    if (ReadString(ready, "type") != "ready" || ReadString(ready, "session_id") is not { Length: > 0 } id
                        || ReadString(ready, "transcript_id") is not { } job || !job.StartsWith("tr_", StringComparison.Ordinal)
                        || session != null && (session != id || transcript != job) || Field(ready, "live").ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                        || turns != null && !Field(ready, "live").GetBoolean()) throw Invalid();
                    session = id; transcript = job;
                    if (capture == null)
                    {
                        capture = await source.StartAsync(16000, startup.Token).ConfigureAwait(false);
                        stopCapture = stop.Register(capture.Stop);
                        frames = Frames(capture, run.Token).GetAsyncEnumerator();
                        next = frames.MoveNextAsync().AsTask();
                        if (!stop.IsCancellationRequested) listening();
                    }
                    var sent = ack;
                    var stopping = false;
                    var receive = RealtimeTranscriptionSession.ReadPacketAsync(socket, packetBuffer, run.Token).AsTask();
                    while (true)
                    {
                        var available = (int)(recorded - sent);
                        while (available >= 640)
                        {
                            var size = Math.Min(available, BytesPerSecond);
                            if (available - size is > 0 and < 640) size -= 640;
                            var bytes = backlog.GetRange((int)(sent - ack), size).ToArray();
                            await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Binary, true, run.Token).ConfigureAwait(false);
                            sent += size; available -= size;
                        }
                        if (next == null && !stopping)
                        {
                            stopping = true;
                            await socket.SendAsync("{\"type\":\"stop\"}"u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, run.Token).ConfigureAwait(false);
                        }
                        if (next != null && await Task.WhenAny(receive, next).ConfigureAwait(false) == next)
                        {
                            if (await next.ConfigureAwait(false))
                            {
                                var frame = frames!.Current;
                                backlog.AddRange(frame);
                                if (backlog.Count > 120 * BytesPerSecond) throw Invalid();
                                await AudioAsync(frame).ConfigureAwait(false);
                                next = frames.MoveNextAsync().AsTask();
                            }
                            else if (stop.IsCancellationRequested) next = null;
                            else throw new ClientFailure("The microphone stopped unexpectedly.");
                            continue;
                        }
                        using var message = await receive.ConfigureAwait(false);
                        if (message == null)
                        {
                            if ((int?)socket.CloseStatus is 1001 or 1006 or 1011 or 1012 or 1013) break;
                            throw Invalid();
                        }
                        var packet = message.RootElement;
                        switch (ReadString(packet, "type"))
                        {
                            case "partial": case "final": Phrase(packet); break;
                            case "warning": break;
                            case "ack":
                                var offset = (long)Math.Round(Time(packet, "audio_s") * 16000) * 2;
                                if (offset < ack || offset > sent) throw Invalid();
                                backlog.RemoveRange(0, (int)(offset - ack)); ack = offset;
                                break;
                            case "stopped" when stopping && ReadString(packet, "transcript_id") == transcript && ReadString(packet, "status") is "completed" or "processing":
                                return transcript;
                            default: throw Invalid();
                        }
                        receive = RealtimeTranscriptionSession.ReadPacketAsync(socket, packetBuffer, run.Token).AsTask();
                    }
                }
                catch (WebSocketException) when (session != null && !run.IsCancellationRequested && (int?)socket.CloseStatus is null or 1001 or 1006 or 1011 or 1012 or 1013) { }
            }
            throw Invalid();
        }
        finally
        {
            run.Cancel(); stopCapture.Dispose(); capture?.Stop();
            if (next != null) try { await next.ConfigureAwait(false); } catch (OperationCanceledException) { }
            if (frames != null) await frames.DisposeAsync().ConfigureAwait(false);
            if (capture != null) await capture.DisposeAsync().ConfigureAwait(false);
        }
    }
}

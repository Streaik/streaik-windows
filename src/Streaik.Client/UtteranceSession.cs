using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using static Streaik.Client.RealtimeTranscriptionRequest;

namespace Streaik.Client;

internal sealed class UtteranceSession(WebSocket socket, RealtimeTranscriptionRequest request, CancellationToken stop,
    IProgress<RealtimeTranscriptionUpdate>? preview, IProgress<string>? turns, Action? speechStarted)
{
    private readonly bool continuous = request.Provider == "duudlaga";
    private readonly List<JsonElement> clips = [], words = [];
    private readonly List<TranscriptSegment> segments = [];
    private long ended;
    private double offset;
    private string? language;
    private string confirmed = "", fragment = "";
    private static ClientFailure Invalid() => new("Invalid or interrupted microphone session.");
    private ValueTask Send(object message, CancellationToken token) => socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message).AsMemory(), WebSocketMessageType.Text, true, token);
    private static string Join(string first, string second) => (first + " " + second).Trim();
    private Transcript Snapshot() => new(confirmed, [.. segments], continuous ? null : offset, language)
    {
        Words = words.Count == 0 ? null : JsonSerializer.SerializeToElement(words),
        ProviderMetadata = continuous ? null : JsonSerializer.SerializeToElement(new { voicelab = new { clips } })
    };

    internal async Task<Transcript> RunAsync(IPcmAudioSource source, Action listening, CancellationToken startup, CancellationToken cancellation)
    {
        if (continuous && turns != null)
        {
            await Send(new { type = "hello" }, startup).ConfigureAwait(false);
            var hello = await VoiceLabSocket.ReadAsync(socket, startup).ConfigureAwait(false);
            if (ReadString(hello, "type") != "hello" || Field(hello, "features") is not { ValueKind: JsonValueKind.Array } features
                || !features.EnumerateArray().Any(f => f.GetString() == "finalize")) throw Invalid();
        }
        else if (!continuous)
        {
            var ready = await VoiceLabSocket.ReadAsync(socket, startup).ConfigureAwait(false);
            if (ReadString(ready, "event") != "ready" || ReadString(ready, "audio_format") != "pcm_s16le"
                || Field(ready, "sample_rate").GetInt32() != 16000 || Field(ready, "channels").GetInt32() != 1) throw Invalid();
        }
        await using var capture = await source.StartAsync(16000, startup).ConfigureAwait(false);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        using var registration = stop.Register(() => { capture.Stop(); lifetime.CancelAfter(TimeSpan.FromSeconds(10)); });
        var ct = lifetime.Token;
        // A null frame is a VAD boundary. Keep capture and barge-in responsive during a slow commit.
        var frames = Channel.CreateBounded<byte[]?>(1800);
        var producer = Capture();
        var consumer = SendFrames();
        var receiver = continuous ? ReceiveContinuous() : consumer;
        try
        {
            listening();
            var first = await Task.WhenAny(receiver, consumer).ConfigureAwait(false);
            await first.ConfigureAwait(false);
            if (continuous && first == consumer)
            {
                lifetime.CancelAfter(TimeSpan.FromSeconds(10));
                await receiver.ConfigureAwait(false);
            }
            return Snapshot();
        }
        finally
        {
            capture.Stop(); lifetime.Cancel();
            await Task.WhenAll(producer, consumer, receiver).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        async Task Capture()
        {
            bool speaking = false;
            var vad = new OpenAIChatAudio(16000, 550, continuous ? null : 34500, () =>
            {
                if (!speaking && !stop.IsCancellationRequested) speechStarted?.Invoke();
                speaking = true;
            });
            try
            {
                await foreach (var input in capture.ReadAsync(ct).ConfigureAwait(false))
                {
                    if (input.Length % 2 != 0) throw Invalid();
                    for (int i = 0; i < input.Length; i += 1280)
                    {
                        var frame = input.Slice(i, Math.Min(input.Length - i, 1280));
                        if (continuous) await frames.Writer.WriteAsync(frame.ToArray(), ct).ConfigureAwait(false);
                        if (!continuous || turns != null) await vad.PushAsync(frame,
                            bytes => continuous ? ValueTask.CompletedTask : frames.Writer.WriteAsync(bytes.ToArray(), ct),
                            () => { speaking = false; return frames.Writer.WriteAsync(null, ct); }).ConfigureAwait(false);
                    }
                }
                frames.Writer.TryComplete();
            }
            catch (Exception ex) { frames.Writer.TryComplete(ex); }
        }

        async Task SendFrames()
        {
            int count = 0;
            await foreach (var frame in frames.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (frame == null)
                {
                    if (continuous) await Send(new { type = "finalize" }, ct).ConfigureAwait(false);
                    else await Commit(count, ct).ConfigureAwait(false);
                    count = 0; continue;
                }
                if (!continuous && count == 0) await Send(new { type = "start", language = request.CommitLanguage, audio_format = "pcm_s16le",
                    sample_rate = 16000, channels = 1, word_timestamps = true }, ct).ConfigureAwait(false);
                await socket.SendAsync(frame.AsMemory(), WebSocketMessageType.Binary, true, ct).ConfigureAwait(false);
                count += frame.Length;
            }
            if (continuous) await Send(new { type = "stop" }, ct).ConfigureAwait(false);
            else if (count > 0) await Commit(count, ct).ConfigureAwait(false);
        }

        async Task ReceiveContinuous()
        {
            while (!ReceiveDuudlaga(await VoiceLabSocket.ReadAsync(socket, ct).ConfigureAwait(false))) { }
        }
    }

    internal bool ReceiveDuudlaga(JsonElement packet)
    {
        var type = ReadString(packet, "type");
        if (type == "error") throw Invalid();
        if (type == "final" && Field(packet, "complete").ValueKind == JsonValueKind.True) return true;
        var text = ReadString(packet, "text")?.Trim() ?? "";
        if (turns != null)
        {
            if (Field(packet, "seq") is not { ValueKind: JsonValueKind.Number } number || !number.TryGetInt64(out var seq) || seq <= ended) return false;
            if (type == "utterance_end")
            {
                ended = seq; fragment = ""; confirmed = Join(confirmed, text);
                if (text.Length > 0 && !stop.IsCancellationRequested) turns.Report(text);
            }
            else if (type == "final") fragment = Join(fragment, text);
        }
        else if (type == "final") confirmed = Join(confirmed, text);
        preview?.Report(new(Snapshot(), type == "interim" ? Join(fragment, text) : fragment));
        return false;
    }

    private async Task Commit(int count, CancellationToken ct)
    {
        if (count is < 3200 or > 1120000) throw Invalid();
        await Send(new { type = "commit" }, ct).ConfigureAwait(false);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        var packet = await VoiceLabSocket.ReadAsync(socket, deadline.Token).ConfigureAwait(false);
        var kind = ReadString(packet, "event");
        if (kind == "interrupted" || kind == "error" && ReadString(packet, "code") is "no_speech_detected" or "audio_too_long") return;
        if (kind != "final" || ReadString(packet, "text") is not { } text) throw Invalid();
        clips.Add(packet);
        language = ReadString(packet, "language");
        if (Field(packet, "segments") is { ValueKind: JsonValueKind.Array } items)
            foreach (var s in items.EnumerateArray())
            {
                segments.Add(new(ReadString(s, "text") ?? "", Time(s, "start_ms"), Time(s, "end_ms"), ReadString(s, "speaker")));
                if (Field(s, "words") is { ValueKind: JsonValueKind.Array } tokens)
                    foreach (var word in tokens.EnumerateArray()) words.Add(JsonSerializer.SerializeToElement(new { text = ReadString(word, "text"),
                        startSecond = Time(word, "start_ms"), endSecond = Time(word, "end_ms") }));
            }
        offset += Field(packet, "duration_ms") is { ValueKind: JsonValueKind.Number } duration ? duration.GetDouble() / 1000 : count / 32000d;
        confirmed = Join(confirmed, text);
        preview?.Report(new(Snapshot(), ""));
        if (!string.IsNullOrWhiteSpace(text) && !stop.IsCancellationRequested) turns?.Report(text.Trim());
        double Time(JsonElement item, string field) => offset + Field(item, field).GetDouble() / 1000;
    }
}

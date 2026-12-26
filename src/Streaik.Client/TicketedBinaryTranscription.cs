using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Text.Json;
using static Streaik.Client.RealtimeTranscriptionRequest;

namespace Streaik.Client;

// Select this transport by the catalog capability and validated broker target, not a provider ID.
internal static class TicketedBinaryTranscription
{
    internal static async Task<Transcript> RunAsync(WebSocket socket, IPcmAudioSource source, CancellationToken stop,
        CancellationToken cancellation, CancellationToken startup, IProgress<RealtimeTranscriptionUpdate>? preview, Action listening)
    {
        var buffer = new byte[8192];
        var (session, initialClose) = await ReceiveAsync(startup).ConfigureAwait(false);
        if (initialClose is { } closeCode) throw Closed(closeCode);
        var rate = Number(session, "sample_rate");
        var encoding = ReadString(session, "encoding");
        if (ReadString(session, "type") != "session.created" || Number(session, "channels") != 1
            || (encoding, rate) is not (("pcm16", 16000) or ("mulaw", 8000)))
            throw new ClientFailure("The microphone session did not confirm a supported audio format.");

        await using var capture = await source.StartAsync((int)rate!.Value, startup).ConfigureAwait(false);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        using var remote = new CancellationTokenSource();
        using var stopRegistration = stop.Register(StopCapture);
        using var remoteRegistration = remote.Token.Register(StopCapture);
        var interim = new Dictionary<string, string>(StringComparer.Ordinal);
        var settled = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        JsonElement? usage = null;
        var receive = ReadTranscriptAsync();
        var send = SendAudioAsync();
        try
        {
            listening();
            if (await Task.WhenAny(receive, send).ConfigureAwait(false) == send)
            {
                await send.ConfigureAwait(false);
                lifetime.CancelAfter(TimeSpan.FromSeconds(10));
            }
            var result = await receive.ConfigureAwait(false);
            await send.ConfigureAwait(false);
            if (socket.State == WebSocketState.CloseReceived)
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, lifetime.Token).ConfigureAwait(false);
            return result;
        }
        finally
        {
            if (!receive.IsCompleted || !send.IsCompleted)
            {
                await lifetime.CancelAsync().ConfigureAwait(false);
                socket.Abort();
            }
            await Task.WhenAll(receive, send).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        void StopCapture()
        {
            capture.Stop();
            lifetime.CancelAfter(TimeSpan.FromSeconds(10));
        }

        async Task<Transcript> ReadTranscriptAsync()
        {
            var failed = false;
            try
            {
                while (true)
                {
                    var (entry, closed) = await ReceiveAsync(lifetime.Token).ConfigureAwait(false);
                    if (closed is { } code)
                    {
                        if (failed || usage is null || code is not (1000 or 4409)) throw Closed(code);
                        return Snapshot();
                    }
                    switch (ReadString(entry, "type"))
                    {
                        case "error": failed = true; remote.Cancel(); break;
                        case "usage" when usage is null: usage = entry; interim.Clear(); remote.Cancel(); Publish(); break;
                        case "transcript.delta" when ReadString(entry, "item_id") is { } id && ReadString(entry, "text") is { } text
                            && !settled.ContainsKey(id): interim[id] = text; Publish(); break;
                        case "transcript.completed" when ReadString(entry, "item_id") is { } id && ReadString(entry, "text") is not null:
                            interim.Remove(id); settled[id] = entry; Publish(); break;
                    }
                }
            }
            finally { remote.Cancel(); }
        }

        void Publish() => preview?.Report(new(Snapshot(), string.Join(' ', interim.Values)));

        Transcript Snapshot() => new(string.Join(' ', settled.Values.Select(part => ReadString(part, "text"))),
            settled.Values.Where(part => Number(part, "start") is not null && Number(part, "end") is not null)
                .Select(part => new TranscriptSegment(ReadString(part, "text")!, Number(part, "start")!.Value, Number(part, "end")!.Value, ReadString(part, "speaker"))).ToArray(),
            usage is { } counters ? Number(counters, "audio_seconds") : null)
        { TranscriptionResponse = JsonSerializer.SerializeToElement(new { session, segments = settled.Values.ToArray(), usage }) };

        async Task SendAudioAsync()
        {
            var frame = new byte[(int)rate!.Value / 5]; // roughly 100 ms of mono PCM16
            var filled = 0;
            await foreach (var chunk in capture.ReadAsync(lifetime.Token).ConfigureAwait(false))
            {
                var remaining = chunk;
                while (!remaining.IsEmpty && !remote.IsCancellationRequested)
                {
                    var take = Math.Min(remaining.Length, frame.Length - filled);
                    remaining[..take].CopyTo(frame.AsMemory(filled));
                    remaining = remaining[take..];
                    filled += take;
                    if (filled != frame.Length) continue;
                    await SendFrameAsync(frame).ConfigureAwait(false);
                    filled = 0;
                }
                if (remote.IsCancellationRequested) return;
            }
            if (remote.IsCancellationRequested) return;
            if ((filled & 1) != 0) throw new ClientFailure("Microphone capture ended with an incomplete PCM sample.");
            if (filled > 0) await SendFrameAsync(frame.AsMemory(0, filled)).ConfigureAwait(false);
            if (!remote.IsCancellationRequested)
            {
                await socket.SendAsync("{\"type\":\"input_audio.commit\"}"u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, lifetime.Token).ConfigureAwait(false);
                await socket.SendAsync("{\"type\":\"session.close\"}"u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, lifetime.Token).ConfigureAwait(false);
            }
        }

        ValueTask SendFrameAsync(ReadOnlyMemory<byte> frame) => socket.SendAsync(encoding == "mulaw" ? EncodeMuLaw(frame.Span) : frame,
            WebSocketMessageType.Binary, true, lifetime.Token);

        async Task<(JsonElement Message, int? Close)> ReceiveAsync(CancellationToken token)
        {
            using var bytes = new MemoryStream();
            while (true)
            {
                var frame = await socket.ReceiveAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                if (frame.MessageType == WebSocketMessageType.Close) return (default, (int?)socket.CloseStatus ?? 1006);
                if (frame.MessageType != WebSocketMessageType.Text || bytes.Length + frame.Count > 4_000_000)
                    throw new ClientFailure("The microphone session returned an invalid event.");
                bytes.Write(buffer, 0, frame.Count);
                if (frame.EndOfMessage)
                {
                    using var document = JsonDocument.Parse(bytes.GetBuffer().AsMemory(0, (int)bytes.Length));
                    return (document.RootElement.Clone(), null);
                }
            }
        }
    }

    internal static byte[] EncodeMuLaw(ReadOnlySpan<byte> pcm)
    {
        var samples = new byte[pcm.Length / 2];
        for (var i = 0; i < samples.Length; i++) samples[i] = TelenowChat.EncodeMuLaw(BinaryPrimitives.ReadInt16LittleEndian(pcm[(i * 2)..]));
        return samples;
    }

    private static double? Number(JsonElement data, string key) => Field(data, key) is { ValueKind: JsonValueKind.Number } number
        && number.TryGetDouble(out var value) && double.IsFinite(value) ? value : null;

    private static ClientFailure Closed(int code) => new($"The microphone session ended before settling ({code}). Start again.");
}

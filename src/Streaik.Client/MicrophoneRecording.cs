namespace Streaik.Client;

public static class MicrophoneRecording
{
    public const string FileName = "microphone.wav", MediaType = "audio/wav";
    private const int MaxSeconds = 60;

    // Stop drains captured samples; cancellation discards them. Dispose capture before returning audio for upload.
    public static async Task<ReadOnlyMemory<byte>> RecordAsync(IPcmAudioSource source, int uploadLimit,
        CancellationToken stop, CancellationToken cancellationToken)
    {
        const int headerSize = TranscriptionChunks.HeaderSize;
        ArgumentOutOfRangeException.ThrowIfLessThan(uploadLimit, headerSize + sizeof(short));
        var limit = Math.Min(uploadLimit - headerSize, MaxSeconds * TranscriptionChunks.SampleRate * sizeof(short));
        limit -= limit % sizeof(short);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(stop, cancellationToken);
        startup.CancelAfter(TimeSpan.FromSeconds(25));
        IPcmAudioCapture capture;
        try { capture = await source.StartAsync(TranscriptionChunks.SampleRate, startup.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && stop.IsCancellationRequested) { return default; }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw new IOException("Microphone capture timed out."); }
        await using var release = capture.ConfigureAwait(false);
        using var onStop = stop.Register(capture.Stop);
        using var wave = new MemoryStream();
        wave.SetLength(headerSize);
        wave.Position = headerSize;
        await foreach (var frame in capture.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (frame.Length % sizeof(short) != 0) throw new InvalidDataException("Invalid microphone PCM.");
            var remaining = headerSize + limit - (int)wave.Length;
            wave.Write(frame.Span[..Math.Min(frame.Length, remaining)]);
            if (wave.Length == headerSize + limit) break;
        }
        cancellationToken.ThrowIfCancellationRequested();
        var size = (int)wave.Length;
        if (size == headerSize) return default;
        var bytes = wave.GetBuffer();
        TranscriptionChunks.WriteHeader(bytes, size - headerSize);
        return bytes.AsMemory(0, size);
    }
}

using System.Buffers.Binary;
using System.Text.Json;
using Streaik.Client;

internal static class TranscriptionSplitChecks
{
    internal static async Task RunAsync(CancellationToken token)
    {
        var defaults = new TranscriptionSplitPreferences();
        Check(defaults is { Enabled: true, OverlapSeconds: 5, ChunkSizeMb: 15 }, "web defaults");
        Check(defaults.ChunkLimit(TranscriptionRoute.ApiStream) == 15 * 1024 * 1024, "configured size below route cap");
        foreach (var route in Enum.GetValues<TranscriptionRoute>())
            Check((defaults with { ChunkSizeMb = 100 }).ChunkLimit(route) == route.UploadLimit(), "route cap applies to each chunk");

        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var state = new LocalState(folder.FullName);
            state.SaveTranscriptionSettings("a", new() { Model = "openai/whisper-1", Split = new() { Enabled = false, OverlapSeconds = 90, ChunkSizeMb = 0 } });
            Check(state.ReadTranscriptionSettings("a") is { Model: "openai/whisper-1", Split: { Enabled: false, OverlapSeconds: 60, ChunkSizeMb: 1 } }
                && state.ReadTranscriptionSettings("b").Split == defaults, "normalized settings are profile-scoped");
            var path = Directory.GetFiles(Path.Combine(folder.FullName, "transcription-settings")).Single();
            await File.WriteAllTextAsync(path, """{"model":"openai/whisper-1","openAI":{"language":"nl"}}""", token);
            Check(state.ReadTranscriptionSettings("a") is { Model: "openai/whisper-1", OpenAI.Language: "nl" } legacy && legacy.Split == defaults, "existing settings get defaults");
            Check(JsonSerializer.Deserialize<TranscriptionSettings>("{\"Split\":null}")!.Normalized().Split == defaults, "null settings get defaults");
        }
        finally { folder.Delete(true); }

        const int rate = TranscriptionChunks.SampleRate, bytesPerSecond = rate * 2, limit = 44 + 2 * bytesPerSecond;
        var pcm = Wave(5 * bytesPerSecond / 2);
        pcm[44 + bytesPerSecond] = 42;
        using var wave = new MemoryStream(pcm);
        var previews = new List<string>();
        var calls = 0;
        var merged = await TranscriptionChunks.TranscribeAsync(wave, limit, 1, (audio, preview, cancel) =>
        {
            cancel.ThrowIfCancellationRequested();
            var bytes = audio.Span;
            Check(bytes[..4].SequenceEqual("RIFF"u8) && bytes.Slice(8, 4).SequenceEqual("WAVE"u8)
                && BinaryPrimitives.ReadInt32LittleEndian(bytes[24..]) == rate
                && BinaryPrimitives.ReadInt32LittleEndian(bytes[40..]) == bytes.Length - 44 && bytes.Length <= limit, "valid WAV bytes within cap");
            if (++calls == 1)
            {
                Check(audio.Length == limit, "first chunk fills byte budget");
                return Task.FromResult(new Transcript("Start repeat words.", [new("Start repeat words.", 0, 2, "Speaker A")], Language: "en") { SubtitleFormat = "srt" });
            }
            Check(audio.Length == 44 + 3 * bytesPerSecond / 2 && bytes[44] == 42, "second chunk starts at one-second overlap");
            preview?.Report("Repeat words, then finish.");
            return Task.FromResult(new Transcript("Repeat words, then finish.", [new("Repeat words", 0, .9), new("then finish.", 1.1, 1.5, "Speaker B")]) { SubtitleFormat = "srt" });
        }, token, new InlineProgress(previews.Add));
        Check(calls == 2 && merged is { Text: "Start repeat words. then finish.", DurationInSeconds: 2.5, Language: "en",
            Segments: [{ Speaker: "Speaker A" }, { StartSecond: 2.1, EndSecond: 2.5, Speaker: "Speaker B" }] }, "shift timestamps and remove repeated boundary text and segments");
        Check(merged.SubtitleText?.Contains("00:00:02,100 --> 00:00:02,500", StringComparison.Ordinal) == true, "rebuild downloadable subtitles on source timeline");
        Check(previews.SequenceEqual(["Start repeat words. Repeat words, then finish."]), "stream preview includes prior chunks");

        var noOverlap = new TranscriptionChunks.Merge();
        noOverlap.Append(new("keep these words", []), 0, 1);
        noOverlap.Append(new("these words remain", []), 1, 2);
        Check(noOverlap.Text == "keep these words these words remain", "no deduplication without overlap");

        var offsets = new List<byte>();
        var shortWave = Wave(12);
        for (var i = 0; i < 6; i++) shortWave[44 + 2 * i] = (byte)i;
        using var clamped = new MemoryStream(shortWave);
        await TranscriptionChunks.TranscribeAsync(clamped, 52, 60, (audio, _, _) =>
        {
            offsets.Add(audio.Span[44]);
            return Task.FromResult(new Transcript("", []));
        }, token);
        Check(offsets.SequenceEqual(new byte[] { 0, 2 }), "large overlap is clamped to half and final chunk is not repeated");

        using var cancelRun = CancellationTokenSource.CreateLinkedTokenSource(token);
        calls = 0;
        await ThrowsAsync<OperationCanceledException>(() => TranscriptionChunks.TranscribeAsync(wave, limit, 1, (_, _, _) =>
        {
            calls++;
            cancelRun.Cancel();
            return Task.FromResult(new Transcript("partial only", []));
        }, cancelRun.Token));
        Check(calls == 1, "cancellation prevents subsequent uploads and discards partial results");
        calls = 0;
        await ThrowsAsync<ClientFailure>(() => TranscriptionChunks.TranscribeAsync(wave, limit, 1, (_, _, _) =>
        {
            calls++;
            throw new ClientFailure("upload failed");
        }, token));
        Check(calls == 1, "upload failure prevents subsequent chunks");

        const int longAudioLength = (TranscriptionSplitPreferences.MaxDurationSeconds + 1) * bytesPerSecond;
        using var tooLong = new HeaderOnlyWave(Wave(longAudioLength, headerOnly: true), 44L + longAudioLength);
        await ThrowsAsync<SplitAudioTooLongException>(() => TranscriptionChunks.TranscribeAsync(tooLong, limit, 1,
            (_, _, _) => throw new InvalidOperationException("duration must be validated before sending"), token));
    }

    private static byte[] Wave(int length, bool headerOnly = false)
    {
        using var buffer = new MemoryStream(44 + (headerOnly ? 0 : length));
        using var wave = new BinaryWriter(buffer);
        const int rate = TranscriptionChunks.SampleRate;
        wave.Write("RIFF"u8); wave.Write(length + 36); wave.Write("WAVEfmt "u8); wave.Write(16);
        wave.Write((short)1); wave.Write((short)1); wave.Write(rate); wave.Write(rate * 2);
        wave.Write((short)2); wave.Write((short)16); wave.Write("data"u8); wave.Write(length);
        if (!headerOnly) buffer.SetLength(44 + length);
        return buffer.ToArray();
    }

    private static async Task ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected transcription split to throw {typeof(T).Name}.");
    }

    private static void Check(bool valid, string label)
    {
        if (!valid) throw new InvalidOperationException($"Transcription split: {label}");
    }

    private sealed class HeaderOnlyWave(byte[] header, long declaredLength) : MemoryStream(header)
    {
        public override long Length => declaredLength;
    }

    private sealed class InlineProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }
}

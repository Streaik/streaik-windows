using Streaik.Client;
using Streaik.Windows;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage.Streams;

var folder = Directory.CreateTempSubdirectory("streaik-transcription-test-");
try
{
    const int rate = 44100, seconds = 2, channels = 2, bytesPerFrame = channels * sizeof(short);
    var path = Path.Combine(folder.FullName, "source.wav");
    using (var wave = new BinaryWriter(File.Create(path)))
    {
        const int length = rate * bytesPerFrame * seconds;
        wave.Write("RIFF"u8); wave.Write(length + 36); wave.Write("WAVEfmt "u8); wave.Write(16);
        wave.Write((short)1); wave.Write((short)channels); wave.Write(rate); wave.Write(rate * bytesPerFrame);
        wave.Write((short)bytesPerFrame); wave.Write((short)16); wave.Write("data"u8); wave.Write(length);
        for (var sample = 0; sample < rate * seconds; sample++)
        {
            var tone = (short)(Math.Sin(sample * Math.Tau * 440 / rate) * 10000);
            wave.Write(tone); wave.Write(tone);
        }
    }
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    var token = timeout.Token;
    await VerifyAsync(path, token);

    var mp3Path = Path.Combine(folder.FullName, "encoded.mp3");
    await using (var input = File.OpenRead(path))
    using (var output = new InMemoryRandomAccessStream())
    {
        var encode = await new MediaTranscoder().PrepareStreamTranscodeAsync(input.AsRandomAccessStream(), output, MediaEncodingProfile.CreateMp3(AudioEncodingQuality.Medium)).AsTask(token);
        if (!encode.CanTranscode) throw new InvalidOperationException($"MP3 fixture: {encode.FailureReason}");
        await encode.TranscodeAsync().AsTask(token);
        output.Seek(0);
        using var encoded = output.AsStreamForRead();
        await using var file = File.Create(mp3Path);
        await encoded.CopyToAsync(file, token);
    }
    await VerifyAsync(mp3Path, token);
    VerifyMute();
    Console.WriteLine("Windows WAV and MP3 decoding and microphone mute state checks passed.");
}
finally { folder.Delete(recursive: true); }

static async Task VerifyAsync(string path, CancellationToken token)
{
    var calls = 0;
    var nonSilent = false;
    string temporaryFile;
    await using var source = File.OpenRead(path);
    await using (var wave = await WindowsTranscriptionAudio.DecodeAsync(source, token))
    {
        temporaryFile = wave.Name;
        var transcript = await TranscriptionChunks.TranscribeAsync(wave, 32044, 0, (bytes, _, _) =>
        {
            calls++;
            nonSilent |= bytes.Span[44..].IndexOfAnyExcept((byte)0) >= 0;
            return Task.FromResult(new Transcript("audio", []));
        }, token);
        if (calls < 2 || transcript.DurationInSeconds is not (>= 1.9 and <= 2.1) || !nonSilent)
            throw new InvalidOperationException($"Could not resample and chunk {Path.GetExtension(path)}: {calls} chunks, {transcript.DurationInSeconds}s.");
    }
    if (File.Exists(temporaryFile)) throw new InvalidOperationException("Temporary decoded audio was not removed.");
}

static void VerifyMute()
{
    var mic = new WindowsMicrophone();
    var beforeMute = mic.CaptureVersion;
    byte[] queued = [1, 2];
    mic.SilenceStaleFrame(beforeMute, queued);
    if (mic.IsMuted || queued[0] != 1) throw new InvalidOperationException("New sessions start unmuted.");
    mic.IsMuted = true;
    mic.SilenceStaleFrame(beforeMute, queued);
    if (!mic.IsMuted || queued[0] != 0 || queued[1] != 0) throw new InvalidOperationException("Mute must silence queued PCM.");
    mic.IsMuted = false;
    queued = [3, 4];
    mic.SilenceStaleFrame(beforeMute, queued);
    if (mic.IsMuted || queued[0] != 0) throw new InvalidOperationException("Rapid unmute must not release outdated audio.");
    queued = [5, 6];
    mic.SilenceStaleFrame(mic.CaptureVersion, queued);
    if (queued[0] != 5 || new WindowsMicrophone().IsMuted) throw new InvalidOperationException("Unmute must restore fresh audio without persisting state.");
}

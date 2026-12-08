using Streaik.Client;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;

namespace Streaik.Windows;

internal static class WindowsTranscriptionAudio
{
    internal static async Task<FileStream> DecodeAsync(Stream source, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var path = Path.Combine(Path.GetTempPath(), $"streaik-transcription-{Guid.NewGuid():N}.wav");
        var output = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 8192,
            FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        try
        {
            var profile = MediaEncodingProfile.CreateWav(AudioEncodingQuality.Low);
            profile.Audio = AudioEncodingProperties.CreatePcm(TranscriptionChunks.SampleRate, 1, 16);
            // Decode just beyond the duration cap so the WAV reader can reject long input rather than truncating it.
            var transcoder = new MediaTranscoder { AlwaysReencode = true, TrimStopTime = TimeSpan.FromSeconds(TranscriptionSplitPreferences.MaxDurationSeconds + 1) };
            var prepared = await transcoder.PrepareStreamTranscodeAsync(source.AsRandomAccessStream(), output.AsRandomAccessStream(), profile)
                .AsTask(token).ConfigureAwait(false);
            if (!prepared.CanTranscode) throw new InvalidDataException($"Audio decoder: {prepared.FailureReason}.");
            await prepared.TranscodeAsync().AsTask(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return output;
        }
        catch
        {
            await output.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}

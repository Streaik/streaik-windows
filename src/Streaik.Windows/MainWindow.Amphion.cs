using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private async Task<bool> ConfirmAmphionAsync(string details, CancellationToken token)
    {
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(async () =>
        {
            if (token.IsCancellationRequested) { result.TrySetResult(false); return; }
            try
            {
                var dialog = new ContentDialog { XamlRoot = Content.XamlRoot, Title = "4Hz", PrimaryButtonText = "Allow",
                    CloseButtonText = "Deny", DefaultButton = ContentDialogButton.Close,
                    Content = new TextBox { Text = details, IsReadOnly = true, TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap, MaxHeight = 400 } };
                using var registration = token.Register(() => DispatcherQueue.TryEnqueue(() => dialog.Hide()));
                result.TrySetResult(await dialog.ShowAsync() == ContentDialogResult.Primary);
            }
            catch { result.TrySetResult(false); }
        })) return false;
        return await result.Task.WaitAsync(token);
    }

    private static async Task<int> PlayAmphionAsync(byte[] wav, Func<int, Task> started, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var stream = new MemoryStream(wav, writable: false).AsRandomAccessStream();
        using var source = MediaSource.CreateFromStream(stream, "audio/wav");
        using var player = new MediaPlayer { Source = source };
        var playing = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.PlaybackSession.PlaybackStateChanged += (session, _) =>
        {
            if (session.PlaybackState == MediaPlaybackState.Playing)
                playing.TrySetResult((int)Math.Round(session.NaturalDuration.TotalMilliseconds));
        };
        player.MediaEnded += (_, _) => ended.TrySetResult();
        player.MediaFailed += (_, _) => ended.TrySetException(new ClientFailure("4Hz voice playback failed."));
        try
        {
            player.Play();
            await Task.WhenAny(playing.Task, ended.Task).WaitAsync(TimeSpan.FromSeconds(15), token);
            if (!playing.Task.IsCompletedSuccessfully) throw new ClientFailure("4Hz playback did not start.");
            var duration = await playing.Task;
            await started(duration);
            await ended.Task.WaitAsync(TimeSpan.FromMilliseconds(duration + 15000), token);
            return duration;
        }
        finally { player.Pause(); }
    }
}

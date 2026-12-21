using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private Action? _stopModelSpeechPreview;

    private string SpeechPreviewText => string.IsNullOrWhiteSpace(_preferences.SpeechPreviewText)
        ? L.Text("DefaultSpeechPreview") : _preferences.SpeechPreviewText;

    private Button ModelPreviewButton(CatalogItem model, InfoBar error)
    {
        var play = L.Ref("PlaySpeechPreview", model.Name);
        var stop = L.Ref("StopSpeechPreview", model.Name);
        var button = IconButton(play, Icon.Play);
        button.IsEnabled = !_connecting && _edition.Gateway is not null;
        Action? active = null;
        button.Unloaded += (_, _) => active?.Invoke();
        button.Click += async (_, _) =>
        {
            if (active is not null) { active(); return; }
            if (_closed || _page != "models" || _connecting || _edition.Gateway is not { } gateway) return;
            _stopModelSpeechPreview?.Invoke();
            error.IsOpen = false;

            using var run = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            MediaPlayer? playing = null;
            Action stopRun = Stop;
            active = _stopModelSpeechPreview = stopRun;
            SetAction(stop, Icon.Stop);
            try
            {
                var text = SpeechPreviewText;
                // The catalog ID selects the voice without overrides from the Speech workspace.
                var settings = new SpeechSettings { Route = SpeechRoutes.ForPreview(model) };
                var clip = await Task.Run(() => gateway.GenerateSpeechAsync(model, text, settings, run.Token), run.Token);
                run.Token.ThrowIfCancellationRequested();
                if (!clip.MediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
                    throw new ClientFailure(L.Text("SpeechPreviewPlaybackFailed"));

                using var stream = new MemoryStream(clip.Bytes, writable: false).AsRandomAccessStream();
                using var source = MediaSource.CreateFromStream(stream, clip.MediaType);
                using var player = new MediaPlayer { AutoPlay = false };
                var ended = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                player.MediaEnded += (_, _) => ended.TrySetResult(true);
                player.MediaFailed += (_, _) => ended.TrySetResult(false);
                playing = player;
                try
                {
                    player.Source = source;
                    player.Play();
                    if (!await ended.Task.WaitAsync(run.Token)) throw new ClientFailure(L.Text("SpeechPreviewPlaybackFailed"));
                }
                finally { playing = null; }
            }
            catch (Exception failure)
            {
                if (!run.IsCancellationRequested)
                {
                    error.Message = L.Text("SpeechPreviewFailed", Problem(failure));
                    error.IsOpen = true;
                }
            }
            finally { if (ReferenceEquals(active, stopRun)) Stop(); }

            void Stop()
            {
                _stopModelSpeechPreview = active = null;
                run.Cancel();
                playing?.Pause();
                SetAction(play, Icon.Play);
            }
        };
        return button;

        void SetAction(LocalizedText label, Icon icon)
        {
            button.Content = FluentIconOf(icon);
            button.Localize(AutomationProperties.NameProperty, label).Localize(ToolTipService.ToolTipProperty, label);
        }
    }
}

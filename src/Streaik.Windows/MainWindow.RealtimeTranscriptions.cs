using Streaik.Client;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private CancellationTokenSource? _realtimeStop;
    private WindowsMicrophone? _realtimeMicrophone;

    private bool CanStartRealtimeTranscription(CatalogItem? model) => CanChangeConnection && CanEditTranscriptions && _composerDictation is null
        && _edition.Gateway is not null && _transcriptionLibrary is not null && !_loadingTranscriptions && model?.SupportsRealtime() == true;

    private async Task RunRealtimeTranscriptionAsync(int version, Action showPreview)
    {
        if (!CurrentTranscriptionsPage(version) || TranscriptionChoice() is not { } model || !CanStartRealtimeTranscription(model)
            || _edition.Gateway is not { } gateway || _transcriptionLibrary is not { } library) return;

        using var run = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        using var stop = new CancellationTokenSource();
        _transcriptionRun = run;
        _realtimeStop = stop;
        var microphone = _realtimeMicrophone = new WindowsMicrophone();
        _transcriptionError = _streamingTranscriptionPreview = null;
        var receiving = true;
        var confirmed = "";
        var preview = new Progress<RealtimeTranscriptionUpdate>(update =>
        {
            if (!receiving || !Current()) return;
            confirmed = update.Confirmed.Text;
            _streamingTranscriptionPreview = JoinTranscript(update);
            _refreshTranscriptionPage?.Invoke();
        });
        var language = _transcriptionSettings.RealtimeLanguage(model);
        var snapshotOnly = model.Id.StartsWith("speechall/", StringComparison.Ordinal);

        try
        {
            showPreview();
            _refreshTranscriptionPage?.Invoke();
            string? snapshot = null;
            var result = await gateway.TranscribeRealtimeAsync(model, microphone, stop.Token, run.Token, preview,
                language: language, region: _transcriptionSettings.SpeechmaticsRegion, native: _transcriptionSettings.LiveOptions?.GetValueOrDefault(model.Id),
                snapshotOnStop: text => snapshot = text);
            _realtimeMicrophone = null;
            receiving = false;
            if (!Current()) return;
            _streamingTranscriptionPreview = snapshotOnly ? snapshot ?? _streamingTranscriptionPreview : result.Text;
            _refreshTranscriptionPage?.Invoke();
            if (snapshotOnly || string.IsNullOrWhiteSpace(result.Text)) return;

            var entry = new CompletedTranscription(Guid.NewGuid(), model.Id, L.Text("MicrophoneTranscription"), DateTimeOffset.UtcNow, result);
            try { await Task.Run(() => library.SaveAsync(entry, run.Token), run.Token); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { if (Current()) _transcriptionError = error is ContentStorageFailure ? error.Message : L.Text("SaveTranscriptionFailed"); }
            if (_closed || !ReferenceEquals(library, _transcriptionLibrary)) return;
            _transcriptions.Add(entry);
            _renderTranscriptions?.Invoke();
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested) { }
        catch (ClientFailure error) { Report(error.Message); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException
            or InvalidOperationException or ArgumentException or InvalidCastException)
        { Report(L.Text("MicrophoneTranscriptionFailed")); }
        finally
        {
            receiving = false;
            _realtimeMicrophone = null;
            _realtimeStop = _transcriptionRun = null;
            RefreshDictationControls();
        }

        bool Current() => CurrentTranscriptionsPage(version) && !run.IsCancellationRequested && ReferenceEquals(library, _transcriptionLibrary);

        void Report(string message)
        {
            if (!Current()) return;
            if (!snapshotOnly) _streamingTranscriptionPreview = confirmed;
            _transcriptionError = message;
        }
    }
}

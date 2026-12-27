using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private sealed class ComposerDictationRun(string page, TextBox input, CancellationTokenSource cancel, CancellationTokenSource stop)
    {
        public readonly string Page = page, Draft = input.Text;
        public readonly TextBox Input = input;
        public readonly int Start = input.SelectionStart, Length = input.SelectionLength;
        public readonly CancellationTokenSource Cancel = cancel, Stop = stop;
        public string Displayed = input.Text;
        public bool Rendering;
    }

    private ComposerDictationRun? _composerDictation;
    private Func<IPcmAudioSource> _createDictationMicrophone = static () => new WindowsMicrophone();

    private CatalogItem? ComposerDictationModel() => _edition.Gateway is not null
        ? Dictation.ComposerModel(ResolveAppAgent(AppAgentRole.Transcription), _models) : null;

    private bool ComposerDictating(string page) => _composerDictation is { } run && run.Page == page && !run.Cancel.IsCancellationRequested;
    private bool ComposerDictating(TextBox input) => _composerDictation is { } run && run.Input == input && !run.Cancel.IsCancellationRequested;

    private Button BuildComposerDictation(string page, TextBox input, Func<bool> canEdit, Action<string> commit, Action<LocalizedText> report)
    {
        input.TextChanging += (_, _) =>
        {
            if (_composerDictation is { Rendering: false } run && run.Input == input && input.Text != run.Displayed) run.Cancel.Cancel();
        };
        var button = IconButton(L.Ref("Dictate"), Icon.Mic, async (_, _) =>
        {
            if (_composerDictation is { } active)
            {
                if (active.Input != input || active.Cancel.IsCancellationRequested || active.Stop.IsCancellationRequested) return;
                active.Stop.Cancel();
                RefreshDictationControls();
                return;
            }
            if (_closed || _page != page || !canEdit() || input.IsReadOnly || !input.IsEnabled) return;
            if (_preferences.Dictate == DictationMode.Windows)
            {
                if (!WindowsVoiceTyping.TryStart(input, WinRT.Interop.WindowNative.GetWindowHandle(this)))
                {
                    report(L.Ref("WindowsDictationFailed"));
                    RefreshDictationControls();
                }
                return;
            }
            if (_preferences.Dictate == DictationMode.Transcriptions && _edition.Gateway is { } gateway && ComposerDictationModel() is { } model)
                await RunComposerDictationAsync(page, input, commit, report, gateway, model);
        });
        button.Name = "ComposerDictate";
        return button;
    }

    private void UpdateComposerDictation(Button button, TextBox input, bool canEdit)
    {
        var active = ComposerDictating(input);
        SetDictationButton(button, active);
        button.Visibility = _preferences.Dictate == DictationMode.Off ? Visibility.Collapsed : Visibility.Visible;
        button.IsEnabled = active ? _composerDictation?.Stop.IsCancellationRequested == false
            : _composerDictation is null && canEdit && (_preferences.Dictate switch
            {
                DictationMode.Windows => true,
                DictationMode.Transcriptions => ComposerDictationModel() is not null,
                _ => false
            });
    }

    private static void SetDictationButton(Button button, bool recording)
    {
        if (Equals(button.Tag, recording) || button.Tag is null && !recording) return;
        button.Tag = recording;
        button.Content = FluentIconOf(recording ? Icon.Stop : Icon.Mic);
        var label = recording ? "StopDictation" : "Dictate";
        button.Localize(AutomationProperties.NameProperty, label).Localize(ToolTipService.ToolTipProperty, label);
    }

    private void RefreshDictationControls()
    {
        if (_closed) return;
        switch (_page)
        {
            case "chat": RefreshChatControls(); break;
            case "images": _refreshImagePage?.Invoke(); break;
            case "videos": _refreshVideoPage?.Invoke(); break;
            case "speech": _refreshSpeechPage?.Invoke(); break;
            case "transcriptions": _refreshTranscriptionPage?.Invoke(); break;
        }
    }

    private void CancelComposerDictation()
    {
        if (_composerDictation is not { } run || run.Cancel.IsCancellationRequested) return;
        run.Cancel.Cancel();
        RestoreComposerDraft(run);
    }

    private static void RestoreComposerDraft(ComposerDictationRun run)
    {
        if (run.Input.Text != run.Displayed || run.Input.Text == run.Draft) return;
        run.Displayed = run.Draft;
        run.Input.Text = run.Draft;
        run.Input.Select(run.Start, run.Length);
    }

    private async Task RunComposerDictationAsync(string page, TextBox input, Action<string> commit, Action<LocalizedText> report,
        StreaikApi gateway, CatalogItem model)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        using var stop = new CancellationTokenSource();
        var run = _composerDictation = new(page, input, cancel, stop);
        var profile = _edition.Profile;
        var conversation = _conversation;
        var settings = _transcriptionSettings with { Route = Dictation.ComposerFileRoute };
        var committed = false;
        RefreshDictationControls();

        try
        {
            var microphone = _createDictationMicrophone();
            string draftText;
            if (model.SupportsRealtime())
            {
                var progress = new Progress<RealtimeTranscriptionUpdate>(update => RenderPreview(JoinTranscript(update)));
                var snapshot = "";
                var transcript = await gateway.TranscribeRealtimeAsync(model, microphone, stop.Token, cancel.Token, progress,
                    language: settings.RealtimeLanguage(model), region: settings.SpeechmaticsRegion, native: settings.LiveOptions?.GetValueOrDefault(model.Id),
                    snapshotOnStop: text => snapshot = text);
                draftText = model.Id.StartsWith("speechall/", StringComparison.Ordinal) ? snapshot : transcript.Text;
            }
            else
            {
                var audio = await MicrophoneRecording.RecordAsync(microphone, settings.Route.UploadLimit(), stop.Token, cancel.Token);
                if (!Current() || audio.IsEmpty) return;
                stop.Cancel(); // Capture has ended, including when it reached the recording limit.
                RefreshDictationControls();
                var progress = new Progress<string>(RenderPreview);
                draftText = (await gateway.TranscribeAsync(model, MicrophoneRecording.FileName, audio, settings, cancel.Token, progress, MicrophoneRecording.MediaType)).Text;
            }

            if (!Current() || string.IsNullOrWhiteSpace(draftText)) return;
            var text = Dictation.Insert(run.Draft, run.Start, run.Length, draftText, out var caret);
            committed = true;
            _composerDictation = null;
            commit(text);
            input.Text = text;
            input.Select(caret, 0);
            if (input.XamlRoot is not null && _settingsDialog is null) input.Focus(FocusState.Programmatic);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (Exception error) when (IsDictationFailure(error))
        {
            if (Current()) report(error is ClientFailure ? L.Ref("TranscriptionFailed") : L.Ref("MicrophoneTranscriptionFailed"));
        }
        finally
        {
            if (!committed && !_closed) RestoreComposerDraft(run);
            if (_composerDictation == run) _composerDictation = null;
            RefreshDictationControls();
        }

        bool Current() => !_closed && _composerDictation == run && !cancel.IsCancellationRequested && _page == page
            && _edition.Profile == profile && ReferenceEquals(_edition.Gateway, gateway) && (page != "chat" || _conversation == conversation)
            && input.Text == run.Displayed;

        void RenderPreview(string text)
        {
            if (!Current()) return;
            var display = Dictation.Insert(run.Draft, run.Start, run.Length, text, out var caret);
            if (display == run.Displayed) return;
            run.Rendering = true;
            try { input.Text = display; run.Displayed = input.Text; }
            finally { run.Rendering = false; }
            if (display == run.Draft) input.Select(run.Start, run.Length);
            else input.Select(caret, 0);
        }
    }

    private static string JoinTranscript(RealtimeTranscriptionUpdate update) => update.Confirmed.Text.Length == 0 ? update.Partial
        : update.Partial.Length == 0 ? update.Confirmed.Text : $"{update.Confirmed.Text} {update.Partial}";

    private static bool IsDictationFailure(Exception error) => error is ClientFailure or IOException or UnauthorizedAccessException or HttpRequestException
        or System.Text.Json.JsonException or System.Runtime.InteropServices.COMException or InvalidOperationException or ArgumentException or InvalidCastException;
}

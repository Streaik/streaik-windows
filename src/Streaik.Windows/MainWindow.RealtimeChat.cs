using Microsoft.UI.Xaml;
using FluentIcons.WinUI;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Streaik.Client;
using Streaik.Vercel.Models;
using System.Runtime.InteropServices;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private sealed class RealtimeRun(Conversation conversation, CatalogItem model, StreaikApi gateway, CancellationTokenSource lifetime,
        AgentChatRoute? route, string? agentKey, bool native)
    {
        public Conversation Conversation { get; } = conversation;
        public CatalogItem Model { get; } = model;
        public StreaikApi Gateway { get; } = gateway;
        public CancellationTokenSource Lifetime { get; } = lifetime;
        public AgentChatRoute? Route { get; } = route;
        public string? AgentKey { get; } = agentKey;
        public bool Native { get; } = native;
        public IRealtimeChatSession? Session;
        public CancellationTokenSource? Microphone, Camera;
        public WindowsMicrophone? TranscriptionMic;
        public CancellationTokenSource? Playback;
        public bool InterruptiblePlayback;
        public Queue<string> Utterances { get; } = new();
        public bool Listening, Dispatching;
        public UIMessage? Input, Output;
        public TextBlock? InputText;
        public ReplyView? Reply;
        public bool Waiting, Stopping;
        public List<string> OmnioRows { get; } = [];
        public Dictionary<string, ReplyView> OmnioReplies { get; } = new(StringComparer.Ordinal);
        public string? Caption;
    }

    private RealtimeRun? _realtimeChat;
    private Button _realtimeMicButton = null!, _realtimeCameraButton = null!, _realtimeTextButton = null!;
    private Button _suisseInterruptButton = null!, _suisseCommitButton = null!;
    private Image _realtimeCameraPreview = null!;
    private FluentIcon _composerActionIcon = null!;
    private ProgressRing _voiceStartupSpinner = null!;

    private void BuildVoiceStartupIndicator()
    {
        _composerActionIcon = (FluentIcon)_send.Content;
        _voiceStartupSpinner = new() { Width = 16, Height = 16, Visibility = Visibility.Collapsed, IsHitTestVisible = false };
        _voiceStartupSpinner.SetBinding(Control.ForegroundProperty, new Binding { Source = _send, Path = new PropertyPath("Foreground") });
        AutomationProperties.SetAccessibilityView(_voiceStartupSpinner, AccessibilityView.Raw);
        var content = new Grid();
        _send.Content = content;
        content.Children.Add(_composerActionIcon);
        content.Children.Add(_voiceStartupSpinner);
    }

    private void SetVoiceStartupIndicator(bool starting)
    {
        _voiceStartupSpinner.IsActive = starting;
        _voiceStartupSpinner.Visibility = starting ? Visibility.Visible : Visibility.Collapsed;
        _composerActionIcon.Visibility = starting ? Visibility.Collapsed : Visibility.Visible;
    }

    private void BuildRealtimeControls(StackPanel toolbar)
    {
        _realtimeCameraPreview = new Image { Width = 160, Height = 120, Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Right, Visibility = Visibility.Collapsed };
        AutomationProperties.SetName(_realtimeCameraPreview, "Live camera preview");
        // The toolbar is built after the prompt; insert the preview above it.
        _dock.Children.Insert(_dock.Children.IndexOf(_prompt), _realtimeCameraPreview);
        _realtimeMicButton = IconButton("Mute microphone", Icon.Mic, async (_, _) =>
        {
            if (_realtimeChat?.TranscriptionMic is { } mic)
            {
                mic.IsMuted = !mic.IsMuted;
                if (_realtimeChat.Session is PhonicChat phonic) phonic.SetMuted(mic.IsMuted);
                RefreshRealtimeChat();
            }
            else await ToggleRealtimeDeviceAsync(camera: false);
        });
        _realtimeCameraButton = IconButton("Enable camera", Icon.Video, async (_, _) => await ToggleRealtimeDeviceAsync(camera: true));
        _suisseInterruptButton = IconButton("Interrupt", Icon.Stop, async (_, _) => await SuisseVoiceActionAsync(session => session.InterruptAsync()));
        _suisseCommitButton = IconButton("Submit turn", Icon.Send, async (_, _) => await SuisseVoiceActionAsync(session => session.CommitAsync()));
        _realtimeTextButton = IconButton(L.Ref("SendMessage"), Icon.Send, async (_, _) => await SendRealtimePromptAsync());
        toolbar.Children.Add(_realtimeMicButton);
        toolbar.Children.Add(_realtimeCameraButton);
        toolbar.Children.Add(_suisseInterruptButton);
        toolbar.Children.Add(_suisseCommitButton);
        toolbar.Children.Add(_realtimeTextButton);
    }

    private CatalogItem? RealtimeChatChoice() => !_agentMode && ModelChatRoute.Target == ChatTarget.Gateway
        && ModelChoices() is [var model] && model.SupportsChat() ? model : null;

    private bool HasComposerDraft => !string.IsNullOrWhiteSpace(_prompt.Text) || _chatAttachments.Count != 0;

    private ChatTranscriber? VoiceChatChoice() => _edition.Gateway is null || RealtimeChatChoice() is not null ? null
        : ChatTranscriber.Choose(_models, _agentMode ? SelectedAgentDefinition : ResolveAppAgent(AppAgentRole.Chat)?.Definition,
            _agentMode ? null : ResolveAppAgent(AppAgentRole.Transcription)?.Definition, _transcriptionSettings.LiveOptions);

    private bool CanSubmitSpokenChat() => CanEditChatAttachments && !ChatMcpPending && CanChatOn(ActiveChatRoute?.Target)
        && (SelectedChatItem(ActiveChatRoute) is not null || _agentMode && AgentChoices().Length > 1) && !ComposerDictating(_prompt);

    private bool CurrentRealtime(RealtimeRun run) => !_closed && _page == "chat" && _realtimeChat == run
        && ReferenceEquals(_conversation, run.Conversation) && ReferenceEquals(_edition.Gateway, run.Gateway)
        && (run.Native ? RealtimeChatChoice()?.Id == run.Model.Id
            : ActiveChatRoute == run.Route && _selectedAgentKey == run.AgentKey && VoiceChatChoice()?.Model.Id == run.Model.Id)
        && !run.Lifetime.IsCancellationRequested;

    private void RefreshRealtimeChat()
    {
        if (_realtimeMicButton is null || _send is null) return;
        if (_realtimeChat is { } active && !CurrentRealtime(active)) StopRealtimeChat(refresh: false);
        var model = RealtimeChatChoice();
        var run = _realtimeChat;
        var ready = run?.Session is not null || run?.Listening == true;
        var voiceAction = run is not null || model is not null || DraftSchedule is null && !HasComposerDraft && _turn is null && VoiceChatChoice() is not null;
        SetVoiceStartupIndicator(run is not null && !ready);
        SetAction(_send, L.Text(voiceAction ? run is null ? "StartVoiceSession" : ready ? "StopVoiceSession" : "CancelVoiceConnection"
            : DraftSchedule is null ? "SendMessage" : "ChatSchedule"), voiceAction ? run is null ? Icon.Pulse : Icon.Stop
                : DraftSchedule is null ? Icon.Send : Icon.Timer, _composerActionIcon);
        if (voiceAction)
        {
            _send.IsEnabled = run is not null || _edition.Gateway is not null && CanSubmitSpokenChat();
            _send.Visibility = Visibility.Visible;
            _stop.Visibility = Visibility.Collapsed;
        }
        if (model is not null || run is not null) _chatDictate.Visibility = Visibility.Collapsed;
        if (model is not null)
        {
            _reasoning.Visibility = model.SupportsGeminiLiveInteraction() ? Visibility.Visible : Visibility.Collapsed;
            _reasoning.IsEnabled = run is null && CanEditChatAttachments;
        }
        if (run is { Native: false }) _prompt.IsReadOnly = true;
        _realtimeMicButton.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
        _realtimeCameraButton.Visibility = run?.Session?.SupportsVideo == true ? Visibility.Visible : Visibility.Collapsed;
        _suisseInterruptButton.Visibility = run is { Session: SuisseSpeechChat, Stopping: false } ? Visibility.Visible : Visibility.Collapsed;
        _suisseCommitButton.Visibility = run is { Session: SuisseSpeechChat { ManualTurns: true }, Stopping: false } ? Visibility.Visible : Visibility.Collapsed;
        var muted = run?.TranscriptionMic?.IsMuted ?? run?.Microphone is null;
        SetAction(_realtimeMicButton, muted ? "Unmute microphone" : "Mute microphone", muted ? Icon.MicOff : Icon.Mic);
        var camera = run?.Camera is not null;
        SetAction(_realtimeCameraButton, camera ? "Disable camera" : "Enable camera", Icon.Video);
        _realtimeCameraButton.Style = (Style)Application.Current.Resources[camera ? "AccentButtonStyle" : "SubtleButtonStyle"];
        _realtimeTextButton.Visibility = run?.Session?.SupportsText == true && !string.IsNullOrWhiteSpace(_prompt.Text) ? Visibility.Visible : Visibility.Collapsed;
        _realtimeTextButton.IsEnabled = run is { Session.SupportsText: true, Waiting: false, Stopping: false } && _prompt.Text.Trim().Length is > 0 and <= 16_000 && _chatAttachments.Count == 0;

        static void SetAction(Button button, string label, Icon icon, FluentIcon? glyph = null)
        {
            (glyph ?? (FluentIcon)button.Content).Icon = icon;
            AutomationProperties.SetName(button, label);
            ToolTipService.SetToolTip(button, label);
        }
    }

    private async Task InvokeComposerActionAsync()
    {
        if (_realtimeChat is { Session: SuisseSpeechChat } suisseRun)
        {
            if (suisseRun.Stopping) return;
            suisseRun.Stopping = true;
            suisseRun.Microphone?.Cancel();
            RefreshChatControls();
            await SuisseVoiceActionAsync(session => session.StopAsync());
            return;
        }
        if (_realtimeChat is { Session: AgentVoiceChat agent } voiceRun)
        {
            if (voiceRun.Stopping) return;
            voiceRun.Stopping = true;
            voiceRun.Microphone?.Cancel();
            RefreshChatControls();
            await agent.StopAsync();
            if (_realtimeChat == voiceRun) StopRealtimeChat();
            return;
        }
        if (_realtimeChat is { Session: OmnioChat omnio } run)
        {
            if (!run.Stopping) { run.Stopping = true; omnio.Stop(); RefreshChatControls(); }
            return;
        }
        if (_realtimeChat is { Session: GeminiLiveInteraction gemini } live)
        {
            if (!live.Stopping)
            {
                live.Stopping = true;
                live.Microphone?.Cancel(); live.Camera?.Cancel();
                gemini.Stop(); RefreshChatControls();
            }
            return;
        }
        if (_realtimeChat is not null) { StopRealtimeChat(); return; }
        if (RealtimeChatChoice() is not null || !HasComposerDraft && VoiceChatChoice() is not null) await RunRealtimeChatAsync();
        else await SendAsync();
    }

    private async Task RunRealtimeChatAsync()
    {
        var native = RealtimeChatChoice();
        var transcriber = native is null ? VoiceChatChoice() : null;
        if ((native ?? transcriber?.Model) is not { } model || _edition.Gateway is not { } gateway || !CanSubmitSpokenChat()) return;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var run = _realtimeChat = new(_conversation, model, gateway, lifetime, ActiveChatRoute, _selectedAgentKey, native is not null);
        SetStatus("");
        RefreshChatControls();
        try
        {
            if (transcriber is not null) { await RunVoiceChatAsync(run, transcriber); return; }
            if (model.SupportsOmnio()) { await RunOmnioChatAsync(run); return; }
            if (model.SupportsFishRealtime() || model.SupportsAmphion()) { await RunFishRealtimeChatAsync(run); return; }
            if (model.SupportsGeminiLiveInteraction()) { await RunGeminiLiveInteractionAsync(run); return; }
            if (model.SupportsOpenAIRealtime()) { await RunOpenAIRealtimeChatAsync(run); return; }
            if (model.SupportsOrbitali() || model.SupportsTelenow() || model.SupportsDb60() || model.SupportsLison()) { await RunPhoneAudioChatAsync(run); return; }
            if (model.SupportsPhonic() || model.SupportsSuisseSpeech()) { await RunToolVoiceChatAsync(run); return; }
            if (model.SupportsAgentVoice()) { await RunAgentVoiceChatAsync(run); return; }
            await using IRealtimeChatSession session = await gateway.ConnectRealtimeChatAsync(model, lifetime.Token);
            if (!CurrentRealtime(run)) return;
            run.Session = session;
            RefreshChatControls();
            var updates = new Progress<RealtimeChatUpdate>(update => OnRealtimeUpdate(run, update));
            _ = ToggleRealtimeDeviceAsync(camera: false);
            await session.ReceiveTurnsAsync(updates);
            if (CurrentRealtime(run)) SetStatus("The voice session ended.");
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is ClientFailure or IOException or HttpRequestException or UnauthorizedAccessException or COMException)
        { if (CurrentRealtime(run)) SetStatus(error is ClientFailure ? error.Message : "Could not start or continue the voice session."); }
        finally { if (_realtimeChat == run) StopRealtimeChat(); }
    }

    private async Task RunOpenAIRealtimeChatAsync(RealtimeRun run)
    {
        using var sessionLifetime = CancellationTokenSource.CreateLinkedTokenSource(run.Lifetime.Token);
        var token = sessionLifetime.Token;
        var context = CaptureContext(ChatTarget.Gateway);
        var instructions = string.Join("\n\n", new[] { context?.SystemText(), context?.UserText() }.Where(value => !string.IsNullOrWhiteSpace(value)));
        await using var session = await run.Gateway.ConnectOpenAIRealtimeAsync(run.Model, run.Conversation.Messages.ToArray(), instructions, token);
        using var speaker = await WindowsOmnioSpeaker.StartAsync(session.Audio, token);
        if (!CurrentRealtime(run)) return;
        run.Session = session;
        RefreshChatControls();
        var updates = new Progress<RealtimeChatUpdate>(update =>
        {
            if (!CurrentRealtime(run)) return;
            OnRealtimeMessageUpdate(run, update);
            if (update.TurnComplete) { run.Waiting = false; RefreshChatControls(); }
        });
        var capture = ToggleRealtimeDeviceAsync(camera: false);
        var receiving = session.ReceiveTurnsAsync(updates);
        try
        {
            if (await Task.WhenAny(receiving, speaker.Failed) == speaker.Failed)
            {
                sessionLifetime.Cancel();
                try { await receiving; } catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                throw new ClientFailure("The OpenAI Realtime audio output stopped unexpectedly.");
            }
            await receiving;
        }
        finally
        {
            // Cancel capture even if the existing microphone control was toggled during playback.
            run.Microphone?.Cancel();
            await capture;
        }
    }

    private void StopRealtimeChat(bool refresh = true)
    {
        if (_realtimeChat is not { } run) return;
        _realtimeChat = null;
        run.Lifetime.Cancel();
        SetVoiceStartupIndicator(false);
        _realtimeCameraPreview.Source = null;
        _realtimeCameraPreview.Visibility = Visibility.Collapsed;
        if (!_closed && _conversation == run.Conversation)
        {
            CompleteRealtimeTurn(run);
            if (refresh) RefreshChatControls();
        }
    }

    private async Task SendRealtimePromptAsync()
    {
        if (_realtimeChat is not { Session: { SupportsText: true } session } run || !CurrentRealtime(run) || !_realtimeTextButton.IsEnabled) return;
        var text = _prompt.Text.Trim();
        run.Waiting = true;
        RefreshChatControls();
        try
        {
            if (!await session.SendPromptAsync(text)) { run.Waiting = false; RefreshChatControls(); return; }
            if (!CurrentRealtime(run)) return;
            if (_prompt.Text.Trim() == text) _prompt.Text = "";
            if (session is OmnioChat or SuisseSpeechChat || session is AgentVoiceChat && !run.Model.Id.StartsWith("opperai/", StringComparison.Ordinal))
            {
                // These providers publish the authoritative input transcript.
                run.Waiting = false;
                RefreshChatControls();
                return;
            }
            if (session is AgentVoiceChat or PhonicChat) { run.Waiting = false; RefreshChatControls(); }
            var message = PortableConversations.Message(Role.user, [new TextUIPart { Text = text }], timestamp: DateTimeOffset.UtcNow);
            run.Conversation.Messages.Add(message);
            AppendUserTurn(message); PlaceComposer(); FollowTranscript();
            SaveRealtimeConversation(run);
        }
        catch (OperationCanceledException) when (run.Lifetime.IsCancellationRequested) { }
        catch (ClientFailure error) { if (CurrentRealtime(run)) { SetStatus(error.Message); StopRealtimeChat(); } }
    }

    private void OnRealtimeUpdate(RealtimeRun run, RealtimeChatUpdate update)
    {
        if (!CurrentRealtime(run)) return;
        if (update.Input is { } input)
        {
            if (run.Input is null && !string.IsNullOrWhiteSpace(input))
            {
                run.Input = PortableConversations.Message(Role.user, [new TextUIPart { Text = input }], timestamp: DateTimeOffset.UtcNow);
                run.Conversation.Messages.Add(run.Input);
                run.InputText = AppendUserTurn(run.Input);
                PlaceComposer();
            }
            else if (run.Input is not null)
            {
                Extend(run.Input, input);
                if (run.InputText is not null) run.InputText.Text = PortableConversations.Text(run.Input);
            }
            FollowTranscript();
        }
        if (update.Text is { } delta)
        {
            if (run.Output is null)
            {
                run.Output = PortableConversations.Message(Role.assistant, [new TextUIPart { Text = "" }],
                    timestamp: DateTimeOffset.UtcNow);
                run.Output.Metadata!["model"] = run.Model.Id;
                var provider = ReplyIdentity.ProviderId(ChatTarget.Gateway, run.Model);
                if (provider is not null) run.Output.Metadata["provider"] = provider;
                run.Reply = AppendReply(ChatTarget.Gateway, run.Model.Id, provider);
                PlaceComposer();
            }
            Extend(run.Output, delta);
            UpdateReply(run.Reply!, new[] { run.Output }, live: true);
            FollowTranscript();
        }
        if (update.TurnComplete)
        {
            if (update.Message is { } billing && PortableConversations.HasRealtimeUsage(billing))
            {
                if (run.Output is { } output)
                {
                    foreach (var (key, value) in billing.Metadata!)
                        if (key != "timestamp") output.Metadata![key] = value;
                }
                else
                {
                    billing.Metadata!["model"] = run.Model.Id;
                    run.Conversation.Messages.Add(billing);
                    if (run.Input is null) SaveRealtimeConversation(run);
                }
            }
            CompleteRealtimeTurn(run);
            RefreshChatControls();
        }
        else if (update.Message is { } measured && PortableConversations.HasRealtimeUsage(measured))
            OnRealtimeMessageUpdate(run, update);

        static void Extend(UIMessage message, string delta)
        {
            if (message.Parts[0] is TextUIPart text && text.Text.Length < 32_000)
                message.Parts[0] = new TextUIPart { Text = text.Text + delta[..Math.Min(delta.Length, 32_000 - text.Text.Length)] };
        }
    }

    private void CompleteRealtimeTurn(RealtimeRun run)
    {
        var changed = run.Input is not null || run.Output is not null;
        run.Input = null;
        run.InputText = null;
        if (run.Output is { } output)
        {
            run.Conversation.Messages.Add(output);
            UpdateReply(run.Reply!, new[] { output }, live: false);
            run.Output = null; run.Reply = null;
        }
        run.Waiting = false;
        if (changed) SaveRealtimeConversation(run);
    }

    private async void SaveRealtimeConversation(RealtimeRun run)
    {
        if (_conversationLibrary is not { } library || !ReferenceEquals(_edition.Gateway, run.Gateway)) return;
        run.Conversation.RememberChatCandidates([run.Model.Id], []);
        run.Conversation.Updated = DateTimeOffset.UtcNow;
        _savingRealtime++;
        try
        {
            await library.SaveAsync(run.Conversation, _lifetime.Token);
            if (!_closed && ReferenceEquals(library, _conversationLibrary)) RefreshHistory();
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { if (!_closed && ReferenceEquals(library, _conversationLibrary)) SetStatus(error is ContentStorageFailure ? error.Message : L.Text("WindowsCouldNotSaveThisConversation")); }
        finally { _savingRealtime--; if (!_closed) _refreshSettingsConnectionActions?.Invoke(); }
    }

    private async Task ToggleRealtimeDeviceAsync(bool camera)
    {
        if (_realtimeChat is not { Session: { } session, Stopping: false } run || !CurrentRealtime(run) || camera && !session.SupportsVideo) return;
        if ((camera ? run.Camera : run.Microphone) is { } previous) { previous.Cancel(); return; }
        using var device = CancellationTokenSource.CreateLinkedTokenSource(run.Lifetime.Token);
        if (camera) run.Camera = device; else run.Microphone = device;
        RefreshRealtimeChat();
        try
        {
            if (camera)
            {
                var preview = new SoftwareBitmapSource();
                _realtimeCameraPreview.Source = preview;
                _realtimeCameraPreview.Visibility = Visibility.Visible;
                await LiveCameraPreview.CaptureAsync(preview, LiveCameraPreview.JpegFrames(session.SendJpegAsync), device.Token);
            }
            else
            {
                var microphone = new WindowsMicrophone();
                if (session is OmnioChat or PhonicChat) { run.TranscriptionMic = microphone; RefreshRealtimeChat(); }
                await session.CaptureMicrophoneAsync(microphone, device.Token);
            }
        }
        catch (OperationCanceledException) when (device.IsCancellationRequested) { }
        catch (Exception error) when (error is ClientFailure or IOException or UnauthorizedAccessException or InvalidOperationException or COMException or ArgumentException)
        { if (CurrentRealtime(run)) SetStatus(camera ? "Camera access is unavailable." : "Microphone access is unavailable."); }
        finally
        {
            if (camera) run.Camera = null; else run.Microphone = null;
            if (!camera && session is (OmnioChat or PhonicChat)) run.TranscriptionMic = null;
            if (CurrentRealtime(run))
            {
                if (camera) { _realtimeCameraPreview.Source = null; _realtimeCameraPreview.Visibility = Visibility.Collapsed; }
                RefreshRealtimeChat();
            }
        }
    }
}

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Streaik.Client;
using Streaik.Vercel.Models;
using System.Runtime.InteropServices;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private sealed class RealtimeRun(Conversation conversation, CatalogItem model, StreaikApi gateway, CancellationTokenSource lifetime)
    {
        public Conversation Conversation { get; } = conversation;
        public CatalogItem Model { get; } = model;
        public StreaikApi Gateway { get; } = gateway;
        public CancellationTokenSource Lifetime { get; } = lifetime;
        public GeminiLiveChat? Session;
        public CancellationTokenSource? Microphone, Camera;
        public UIMessage? Input, Output;
        public ReplyView? Reply;
        public bool Waiting;
    }

    private RealtimeRun? _realtimeChat;
    private Button _realtimeChatButton = null!;
    private ToggleButton _realtimeMicButton = null!, _realtimeCameraButton = null!;
    private Image _realtimeCameraPreview = null!;

    private void BuildRealtimeControls(StackPanel toolbar)
    {
        _realtimeCameraPreview = new Image { Width = 160, Height = 120, Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Left, Visibility = Visibility.Collapsed };
        AutomationProperties.SetName(_realtimeCameraPreview, "Live camera preview");
        // The toolbar is built after the prompt; insert the preview above it.
        _dock.Children.Insert(_dock.Children.IndexOf(_prompt), _realtimeCameraPreview);
        _realtimeChatButton = new Button { Content = "Realtime", Visibility = Visibility.Collapsed };
        _realtimeChatButton.Click += async (_, _) => { if (_realtimeChat is null) await RunRealtimeChatAsync(); else StopRealtimeChat(); };
        _realtimeMicButton = new ToggleButton { Content = "Microphone", Visibility = Visibility.Collapsed };
        _realtimeMicButton.Click += async (_, _) => await ToggleRealtimeDeviceAsync(camera: false);
        _realtimeCameraButton = new ToggleButton { Content = "Camera", Visibility = Visibility.Collapsed };
        _realtimeCameraButton.Click += async (_, _) => await ToggleRealtimeDeviceAsync(camera: true);
        toolbar.Children.Add(_realtimeMicButton);
        toolbar.Children.Add(_realtimeCameraButton);
        toolbar.Children.Add(_realtimeChatButton);
    }

    private CatalogItem? RealtimeChatChoice() => !_agentMode && ModelChatRoute.Target == ChatTarget.Gateway
        && ModelChoices() is [var model] && model.SupportsChat() ? model : null;

    private bool CurrentRealtime(RealtimeRun run) => !_closed && _page == "chat" && _realtimeChat == run
        && ReferenceEquals(_conversation, run.Conversation) && ReferenceEquals(_edition.Gateway, run.Gateway)
        && RealtimeChatChoice()?.Id == run.Model.Id && !run.Lifetime.IsCancellationRequested;

    private void RefreshRealtimeChat()
    {
        if (_realtimeChatButton is null) return;
        if (_realtimeChat is { } active && !CurrentRealtime(active)) StopRealtimeChat(refresh: false);
        var model = RealtimeChatChoice();
        var run = _realtimeChat;
        var ready = run?.Session is not null;
        _realtimeChatButton.Visibility = model is null ? Visibility.Collapsed : Visibility.Visible;
        _realtimeChatButton.IsEnabled = run is not null || CanChangeConnection && _edition.Gateway is not null && !ComposerDictating(_prompt);
        _realtimeChatButton.Content = run is null ? "Realtime" : ready ? "End realtime" : "Cancel realtime";
        _realtimeMicButton.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
        _realtimeCameraButton.Visibility = ready && model?.SupportsCamera() == true ? Visibility.Visible : Visibility.Collapsed;
        _realtimeMicButton.IsChecked = run?.Microphone is not null;
        _realtimeCameraButton.IsChecked = run?.Camera is not null;
        _chatDictate.Visibility = model is not null ? Visibility.Collapsed : _chatDictate.Visibility;
        if (model is not null) _send.IsEnabled = ready && run?.Waiting == false && _prompt.Text.Trim().Length is > 0 and <= 16_000 && _chatAttachments.Count == 0;
    }

    private async Task RunRealtimeChatAsync()
    {
        if (RealtimeChatChoice() is not { } model || _edition.Gateway is not { } gateway || !CanChangeConnection) return;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var run = _realtimeChat = new(_conversation, model, gateway, lifetime);
        SetStatus("Connecting to Gemini Live…");
        RefreshChatControls();
        try
        {
            await using var session = await gateway.ConnectRealtimeChatAsync(model, lifetime.Token);
            if (!CurrentRealtime(run)) return;
            run.Session = session;
            SetStatus(""); RefreshChatControls();
            var updates = new Progress<RealtimeChatUpdate>(update => OnRealtimeUpdate(run, update));
            await session.ReceiveTurnsAsync(updates);
            if (CurrentRealtime(run)) SetStatus("The Gemini Live session ended.");
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is ClientFailure or IOException or HttpRequestException)
        { if (CurrentRealtime(run)) SetStatus(error is ClientFailure ? error.Message : "Could not connect to Gemini Live."); }
        finally { if (_realtimeChat == run) StopRealtimeChat(); }
    }

    private void StopRealtimeChat(bool refresh = true)
    {
        if (_realtimeChat is not { } run) return;
        _realtimeChat = null;
        run.Lifetime.Cancel();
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
        if (_realtimeChat is not { Session: { } session } run || !CurrentRealtime(run) || !_send.IsEnabled) return;
        var text = _prompt.Text.Trim();
        run.Waiting = true;
        RefreshChatControls();
        try
        {
            if (!await session.SendPromptAsync(text)) { run.Waiting = false; RefreshChatControls(); return; }
            if (!CurrentRealtime(run)) return;
            if (_prompt.Text.Trim() == text) _prompt.Text = "";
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
            run.Input ??= PortableConversations.Message(Role.user, [new TextUIPart { Text = "" }], timestamp: DateTimeOffset.UtcNow);
            Extend(run.Input, input);
        }
        if (update.Text is { } delta)
        {
            CommitRealtimeInput(run);
            if (run.Output is null)
            {
                run.Output = PortableConversations.Message(Role.assistant, [new TextUIPart { Text = "" }],
                    timestamp: DateTimeOffset.UtcNow);
                run.Output.Metadata!["model"] = run.Model.Id;
                run.Output.Metadata["provider"] = "google";
                run.Reply = AppendReply(ChatTarget.Gateway, run.Model.Id, "google");
                PlaceComposer();
            }
            Extend(run.Output, delta);
            UpdateReply(run.Reply!, run.Output, live: true, foldTrailing: false);
            FollowTranscript();
        }
        if (update.TurnComplete) { CompleteRealtimeTurn(run); RefreshChatControls(); }

        static void Extend(UIMessage message, string delta)
        {
            if (message.Parts[0] is TextUIPart text && text.Text.Length < 32_000)
                message.Parts[0] = new TextUIPart { Text = text.Text + delta[..Math.Min(delta.Length, 32_000 - text.Text.Length)] };
        }
    }

    private void CommitRealtimeInput(RealtimeRun run)
    {
        if (run.Input is not { } input) return;
        run.Input = null;
        run.Conversation.Messages.Add(input);
        AppendUserTurn(input);
    }

    private void CompleteRealtimeTurn(RealtimeRun run)
    {
        var changed = run.Input is not null || run.Output is not null;
        CommitRealtimeInput(run);
        if (run.Output is { } output)
        {
            run.Conversation.Messages.Add(output);
            UpdateReply(run.Reply!, output, live: false, foldTrailing: true);
            run.Output = null; run.Reply = null;
        }
        run.Waiting = false;
        if (changed) SaveRealtimeConversation(run);
    }

    private void SaveRealtimeConversation(RealtimeRun run)
    {
        if (_edition.Profile is not { } profile || !ReferenceEquals(_edition.Gateway, run.Gateway)) return;
        run.Conversation.RememberChatCandidates([run.Model.Id], []);
        run.Conversation.Updated = DateTimeOffset.UtcNow;
        try { _state.Save(profile, run.Conversation); RefreshHistory(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { SetStatus(L.Text("WindowsCouldNotSaveThisConversation")); }
    }

    private async Task ToggleRealtimeDeviceAsync(bool camera)
    {
        if (_realtimeChat is not { Session: { } session } run || !CurrentRealtime(run) || camera && !run.Model.SupportsCamera()) return;
        if ((camera ? run.Camera : run.Microphone) is { } previous) { previous.Cancel(); return; }
        using var device = CancellationTokenSource.CreateLinkedTokenSource(run.Lifetime.Token);
        if (camera) run.Camera = device; else run.Microphone = device;
        RefreshRealtimeChat();
        bool sent = false;
        try
        {
            if (camera)
            {
                var preview = new SoftwareBitmapSource();
                _realtimeCameraPreview.Source = preview;
                _realtimeCameraPreview.Visibility = Visibility.Visible;
                await LiveCameraPreview.CaptureAsync(preview, LiveCameraPreview.GeminiJpeg(session.SendJpegAsync), device.Token);
            }
            else
            {
                await using var microphone = await new WindowsMicrophone().StartAsync(16_000, device.Token);
                await foreach (var pcm in microphone.ReadAsync(device.Token))
                { await session.SendPcmAsync(pcm, device.Token); sent = true; }
            }
        }
        catch (OperationCanceledException) when (device.IsCancellationRequested) { }
        catch (Exception error) when (error is ClientFailure or IOException or UnauthorizedAccessException or InvalidOperationException or COMException or ArgumentException)
        { if (CurrentRealtime(run)) SetStatus(camera ? "Camera access is unavailable." : "Microphone access is unavailable."); }
        finally
        {
            if (camera) run.Camera = null; else run.Microphone = null;
            if (CurrentRealtime(run))
            {
                if (camera) { _realtimeCameraPreview.Source = null; _realtimeCameraPreview.Visibility = Visibility.Collapsed; }
                else if (sent) try { await session.EndAudioAsync(); } catch (Exception error) when (error is ClientFailure or OperationCanceledException or ObjectDisposedException) { }
                if (CurrentRealtime(run)) RefreshRealtimeChat();
            }
        }
    }
}

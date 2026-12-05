using System.Diagnostics;
using System.Text;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Streaik.Client;
using Windows.System;
using Windows.UI.Core;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private Grid _chat = null!;
    private Grid _chatBody = null!;
    private StackPanel _dock = null!;
    private TextBlock _welcome = null!;
    private ScrollViewer _transcript = null!;
    private StackPanel _turns = null!;
    private TextBox _prompt = null!;
    private Button _model = null!;
    private Button _send = null!;
    private Button _stop = null!;
    private InfoBar _notice = null!;
    private bool _composingPrompt;

    private StreaikApi? ChatApi => _conversation.Target == ChatTarget.Agents ? _edition.Agents : _edition.Gateway;
    private IEnumerable<CatalogItem> ChatOptions => _conversation.Target == ChatTarget.Agents ? _agents : _models.Where(ChatOptionsForGateway);

    private void BuildChat()
    {
        _chat = new Grid();
        _chat.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _chat.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        _chat.RowDefinitions.Add(new() { Height = GridLength.Auto });

        _model = new DropDownButton { Margin = new(12, 8, 12, 8) };
        AutomationProperties.SetName(_model, "Select model or agent");
        _model.Flyout = CatalogPicker("Search models or agents", () => ChatOptions, entry =>
        {
            _conversation.Model = entry.Id;
            RefreshChatControls();
        });
        _chat.Children.Add(_model);

        _chatBody = new Grid { Padding = new(20, 0, 20, 8) };
        _chatBody.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        _chatBody.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Grid.SetRow(_chatBody, 1);
        _chat.Children.Add(_chatBody);

        _turns = new StackPanel { MaxWidth = 900, Spacing = 16, Padding = new(0, 12, 0, 16) };
        _transcript = new ScrollViewer { Content = _turns, HorizontalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        AutomationProperties.SetName(_transcript, "Chat messages");
        _chatBody.Children.Add(_transcript);

        _dock = new StackPanel { MaxWidth = 900, Spacing = 8, Margin = new(0, 4, 0, 8) };
        _welcome = BodyText("Welcome aboard, what’s on your mind?");
        _welcome.Style = (Style)Application.Current.Resources["TitleTextBlockStyle"];
        _welcome.TextAlignment = TextAlignment.Center;
        _welcome.Margin = new(0, 0, 0, 16);
        AutomationProperties.SetHeadingLevel(_welcome, AutomationHeadingLevel.Level1);
        _dock.Children.Add(_welcome);
        _notice = new InfoBar { IsClosable = false, Severity = InfoBarSeverity.Informational };
        _dock.Children.Add(_notice);
        _prompt = new TextBox { PlaceholderText = "Ask anything", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 70, MaxHeight = 170 };
        AutomationProperties.SetName(_prompt, "Ask anything");
        AutomationProperties.SetHelpText(_prompt, "Enter sends the message. Shift+Enter starts a new line.");
        _prompt.TextChanged += (_, _) => RefreshChatControls();
        _prompt.TextCompositionStarted += (_, _) => _composingPrompt = true;
        _prompt.TextCompositionEnded += (_, _) => _composingPrompt = false;
        _prompt.LostFocus += (_, _) => _composingPrompt = false;
        _prompt.PreviewKeyDown += PromptKeyDown;
        _dock.Children.Add(_prompt);

        var toolbar = new Grid();
        var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        var attach = IconButton("Attachments are not available yet", Icon.Add);
        attach.IsEnabled = false;
        left.Children.Add(attach);
        left.Children.Add(IconButton("Chat settings", Icon.Settings, async (_, _) => await ShowChatSettingsAsync()));
        toolbar.Children.Add(left);
        var right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 4 };
        var info = IconButton("Chat information", Icon.Info);
#if STREAIK_CLOUD
        info.Flyout = new Flyout { Content = BodyText("Text chat through the cloud Gateway. Choose a protocol from Account → Route.") };
#else
        info.Flyout = new Flyout { Content = BodyText("Text chat. Choose the Gateway or Agents protocol from Account → Route.") };
#endif
        right.Children.Add(info);
        _send = IconButton("Send message", Icon.Send, async (_, _) => await SendAsync());
        _send.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        right.Children.Add(_send);
        _stop = IconButton("Stop reply", Icon.Stop, (_, _) => _turn?.Cancel());
        right.Children.Add(_stop);
        toolbar.Children.Add(right);
        _dock.Children.Add(toolbar);
        _chatBody.Children.Add(_dock);

        var disclaimer = new TextBlock { Text = $"{App.DisplayName} can make mistakes. Check important information.", TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center, Margin = new(16, 0, 16, 8) };
        disclaimer.Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"];
        Grid.SetRow(disclaimer, 2);
        _chat.Children.Add(disclaimer);
        RenderTurns();
    }

    private void RefreshChatControls()
    {
        if (_model is null || _send is null || _closed) return;
        var selected = SelectedChatItem();
        _model.Content = selected?.Name ?? (_conversation.Target == ChatTarget.Agents ? "Select agent" : "Select model");
        _model.IsEnabled = CanChangeConnection && ChatApi is not null && ChatOptions.Any();
        ToolTipService.SetToolTip(_model, $"{_conversation.Target} · /{Protocol(_conversation.Target).Path()}");
        _send.IsEnabled = CanChangeConnection && ChatApi is not null && selected is not null && !string.IsNullOrWhiteSpace(_prompt.Text);
        _send.Visibility = _turn is null ? Visibility.Visible : Visibility.Collapsed;
        _stop.Visibility = _turn is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private CatalogItem? SelectedChatItem() => _conversation.Model is { } model
        ? ChatOptions.FirstOrDefault(m => m.Id == model) : ChatOptions.FirstOrDefault();

    private void SetStatus(string message)
    {
        _status = message;
        if (_notice is not null)
        {
            _notice.Message = message;
            _notice.IsOpen = message.Length > 0;
        }
    }

    private void ResetConversation()
    {
        _conversation = new() { Target = _preferences.Target };
        _prompt.Text = "";
        RenderTurns();
        RefreshChatControls();
    }

    private void RenderTurns()
    {
        _turns.Children.Clear();
        foreach (var turn in _conversation.Messages) AppendTurn(turn.Role, turn.Content);
        PlaceComposer();
        FollowTranscript();
    }

    private TextBlock AppendTurn(string role, string content)
    {
        var text = BodyText(content);
        text.IsTextSelectionEnabled = true;
        var panel = new StackPanel { Spacing = 4, Padding = new(12), Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["ControlFillColorSecondaryBrush"] };
        var header = BodyText(role == "user" ? "You" : "Assistant");
        header.Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"];
        panel.Children.Add(header);
        panel.Children.Add(text);
        _turns.Children.Add(panel);
        return text;
    }

    private void PlaceComposer()
    {
        var empty = _conversation.Messages.Count == 0;
        _welcome.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        _transcript.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        _dock.VerticalAlignment = empty ? VerticalAlignment.Center : VerticalAlignment.Bottom;
        Grid.SetRow(_dock, empty ? 0 : 1);
    }

    private void FollowTranscript()
    {
        _chat.DispatcherQueue.TryEnqueue(() =>
        {
            if (!_closed) _transcript.ChangeView(null, _transcript.ScrollableHeight, null, disableAnimation: true);
        });
    }

    private async void PromptKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_composingPrompt || e.Key != VirtualKey.Enter
            || InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down)) return;
        e.Handled = true;
        if (_send.IsEnabled) await SendAsync();
    }

    private async Task SendAsync()
    {
        if (_connecting || _turn is not null || ChatApi is not { } api || SelectedChatItem() is not { } selected || _edition.Profile is not { } profile) return;
        var input = _prompt.Text.Trim();
        if (input.Length == 0) return;

        var conversation = _conversation;
        var token = _turn = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var text = new StringBuilder();
        conversation.Model = selected.Id;
        conversation.Messages.Add(new("user", input));
        _prompt.Text = "";
        AppendTurn("user", input);
        var output = AppendTurn("assistant", "Waiting for reply…");
        PlaceComposer();
        FollowTranscript();
        SetStatus("");
        RefreshChatControls();
        var delay = TimeSpan.FromMilliseconds(_preferences.ChatDelayMilliseconds);
        var updateClock = new Stopwatch();
        var renderedLength = 0;
        var timer = delay > TimeSpan.Zero ? _chat.DispatcherQueue.CreateTimer() : null;
        if (timer is not null)
        {
            timer.IsRepeating = false;
            timer.Tick += (_, _) => RenderPendingText();
        }
        try
        {
            await foreach (var delta in api.StreamChatAsync(Protocol(conversation.Target), selected, conversation, token.Token))
            {
                text.Append(delta);
                var remaining = delay - updateClock.Elapsed;
                if (!updateClock.IsRunning || remaining <= TimeSpan.Zero)
                {
                    timer?.Stop();
                    RenderPendingText();
                }
                else if (timer is { IsRunning: false })
                {
                    // Flush even if no more chunks arrive before the interval ends.
                    timer.Interval = remaining;
                    timer.Start();
                }
            }
            if (text.Length == 0) SetStatus("The service finished without a text reply. Rich content and tool calls are not displayed in this version.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested && !_closed) { SetStatus("Reply stopped."); }
        catch (Exception e) when (!_closed) { SetStatus(Problem(e)); }
        catch (Exception) when (_closed) { }
        finally
        {
            timer?.Stop();
            if (text.Length > 0) conversation.Messages.Add(new("assistant", text.ToString()));
            conversation.Updated = DateTimeOffset.UtcNow;
            try { _state.Save(profile, conversation); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { if (!_closed) SetStatus("Windows could not save this conversation."); }
            token.Dispose();
            _turn = null;
            if (!_closed)
            {
                if (text.Length == 0) _turns.Children.RemoveAt(_turns.Children.Count - 1);
                else RenderPendingText();
                RefreshHistory();
                RefreshChatControls();
                _refreshSettingsConnectionActions?.Invoke();
            }
        }

        void RenderPendingText()
        {
            if (_closed || renderedLength == text.Length) return;
            var following = _transcript.ScrollableHeight - _transcript.VerticalOffset < 100;
            output.Text = text.ToString();
            renderedLength = text.Length;
            updateClock.Restart();
            if (following) FollowTranscript();
        }
    }

    private Flyout CatalogPicker(string label, Func<IEnumerable<CatalogItem>> entries, Action<CatalogItem> select)
    {
        var filter = new TextBox { PlaceholderText = label };
        AutomationProperties.SetName(filter, label);
        var list = new ListView { IsItemClickEnabled = true, SelectionMode = ListViewSelectionMode.None, MaxHeight = 360 };
        var panel = new StackPanel { Width = 280, Spacing = 8 };
        var summary = BodyText("");
        panel.Children.Add(filter);
        panel.Children.Add(list);
        panel.Children.Add(summary);
        var flyout = new Flyout { Content = panel, Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedLeft };
        list.DisplayMemberPath = nameof(CatalogItem.Name);
        list.ItemClick += (_, args) =>
        {
            if (args.ClickedItem is CatalogItem entry) select(entry);
            flyout.Hide();
        };
        filter.TextChanged += (_, _) => Update();
        flyout.Opened += (_, _) => { filter.Text = ""; Update(); filter.Focus(FocusState.Programmatic); };
        return flyout;

        void Update()
        {
            var term = filter.Text.Trim();
            var results = entries().Where(c => c.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
                || c.Id.Contains(term, StringComparison.OrdinalIgnoreCase)).Take(51).ToArray();
            list.ItemsSource = results.Take(50).ToArray();
            summary.Text = results.Length switch { 0 => "No matching entries", 51 => "Showing the first 50. Search to narrow the list.", _ => "" };
        }
    }
}

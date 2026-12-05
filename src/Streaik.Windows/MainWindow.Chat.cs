using System.Text;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Streaik.Client;
using Streaik.Vercel.Models;
using Windows.ApplicationModel.DataTransfer;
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
    private sealed record ReplyView(FrameworkElement Root, ContentControl Body, TextBlock LiveText, Button Copy);
    private sealed record Turn(string Content, string? ModelId, string? ProviderId, bool IsPartial, string? OtherParts = null)
    {
        public static Turn From(UIMessage message, bool partial = false) => new(PortableConversations.Text(message),
            PortableConversations.MetadataString(message, "model"), PortableConversations.MetadataString(message, "provider"),
            partial || PortableConversations.WasInterrupted(message), PartSummary(message));
    }

    private static string? PartSummary(UIMessage message)
    {
        var parts = message.Parts.Where(p => p.Type is not ("text" or "step-start")).ToArray();
        if (parts.Length == 0) return null;
        var types = parts.Select(p => p.Type == "file" ? "file" : p.Type.StartsWith("tool-", StringComparison.Ordinal) || p.Type == "dynamic-tool"
            ? "tool activity" : p.Type.StartsWith("source-", StringComparison.Ordinal) ? "source" : p.Type == "reasoning" ? "reasoning" : "other data").Distinct();
        return $"Included in export: {string.Join(", ", types)}.";
    }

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
            _chatAgentSelection = null;
            _conversation.Model = entry.Id;
            RefreshChatControls();
        });
        _chat.Children.Add(_model);

        _chatBody = new Grid { Padding = new(20, 0, 20, 8) };
        _chatBody.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        _chatBody.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var chatViewport = CenterColumn(_chatBody, 940);
        Grid.SetRow(chatViewport, 1);
        _chat.Children.Add(chatViewport);

        _turns = new StackPanel { Spacing = 20, Padding = new(0, 12, 0, 16) };
        _transcript = new ScrollViewer { Content = _turns, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        AutomationProperties.SetName(_transcript, "Chat messages");
        _chatBody.Children.Add(_transcript);

        _dock = new StackPanel { Spacing = 8, Margin = new(0, 4, 0, 8) };
        _welcome = BodyText("Welcome");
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
        left.Children.Add(IconButton("Paste into prompt", Icon.ClipboardPaste, async (_, _) => await PastePromptAsync()));
        left.Children.Add(IconButton("Chat settings", Icon.Settings, async (_, _) => await ShowChatSettingsAsync()));
        toolbar.Children.Add(left);
        var right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 4 };
        right.Children.Add(IconButton("Context", Icon.Info, async (_, _) => await ShowContextAsync()));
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
        ? ChatOptions.FirstOrDefault(m => m.Id == model) : AssignedChatModel() ?? ChatOptions.FirstOrDefault();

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
        ResetWelcome();
        _chatAgentSelection = null;
        _conversation = new() { Target = _preferences.Target };
        _prompt.Text = "";
        RenderTurns();
        RefreshChatControls();
        QueueWelcome();
    }

    private void RenderTurns()
    {
        _turns.Children.Clear();
        foreach (var turn in _conversation.Messages)
        {
            if (turn.Role == Role.user) AppendUserTurn(PortableConversations.Text(turn), PartSummary(turn));
            else if (turn.Role == Role.assistant)
            {
                var reply = Turn.From(turn);
                SettleReply(AppendReply(reply, _conversation.Target), reply);
            }
        }
        PlaceComposer();
        FollowTranscript();
    }

    private void AppendUserTurn(string content, string? other = null)
    {
        var row = new Grid();
        row.ColumnDefinitions.Add(new() { Width = new(15, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = new(85, GridUnitType.Star) });
        var bubble = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Right };
        Grid.SetColumn(bubble, 1);
        var label = BodyText("You");
        label.Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"];
        label.HorizontalAlignment = HorizontalAlignment.Right;
        bubble.Children.Add(label);
        var text = BodyText(content);
        text.IsTextSelectionEnabled = true;
        bubble.Children.Add(new Border { Style = (Style)Application.Current.Resources["UserChatBubbleStyle"], Child = text });
        if (other is not null) bubble.Children.Add(BodyText(other));
        row.Children.Add(bubble);
        _turns.Children.Add(row);
    }

    private ReplyView AppendReply(Turn turn, ChatTarget target)
    {
        var panel = new StackPanel { Spacing = 6 };
        var header = new Grid();
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        var label = BodyText(ReplyIdentity.DisplayModelId(target, turn.ModelId, turn.ProviderId, false) ?? "Assistant");
        label.Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"];
        label.VerticalAlignment = VerticalAlignment.Center;
        if (turn.ModelId is { } fullId && !string.IsNullOrWhiteSpace(fullId))
        {
            ToolTipService.SetToolTip(label, fullId);
            AutomationProperties.SetName(label, fullId);
            if (turn.ProviderId is { } providerId && ProviderDirectory.Find(providerId) is { } provider)
            {
                header.Children.Add(new ProviderLogo(provider, visible =>
                {
                    label.Text = ReplyIdentity.DisplayModelId(target, fullId, providerId, visible)!;
                }));
            }
        }
        Grid.SetColumn(label, 1);
        header.Children.Add(label);
        panel.Children.Add(header);

        var text = BodyText(turn.Content);
        text.IsTextSelectionEnabled = true;
        var body = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = text };
        panel.Children.Add(body);
        var copy = IconButton("Copy reply", Icon.Copy);
        copy.Width = 36;
        copy.Height = 32;
        copy.HorizontalAlignment = HorizontalAlignment.Left;
        copy.Visibility = Visibility.Collapsed;
        panel.Children.Add(copy);
        _turns.Children.Add(panel);
        return new(panel, body, text, copy);
    }

    private void SettleReply(ReplyView view, Turn turn)
    {
        view.LiveText.Text = turn.Content;
        if (!turn.IsPartial && ReplyMarkdown.Render(turn.Content) is { } formatted) view.Body.Content = formatted;
        if (turn.OtherParts is { } other && view.Root is StackPanel panel) panel.Children.Insert(2, BodyText(other));
        if (turn.Content.Length == 0) return;
        view.Copy.Click += (_, _) =>
        {
            try
            {
                var data = new DataPackage();
                data.SetText(turn.Content);
                Clipboard.SetContent(data);
                ToolTipService.SetToolTip(view.Copy, "Copied reply");
                AutomationProperties.SetItemStatus(view.Copy, "Copied");
            }
            catch (Exception error) when (error is System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
            { SetStatus("Windows could not copy the reply."); }
        };
        view.Copy.Visibility = Visibility.Visible;
    }

    private async Task PastePromptAsync()
    {
        var conversation = _conversation;
        var draft = _prompt.Text;
        var start = _prompt.SelectionStart;
        var length = _prompt.SelectionLength;
        try
        {
            var data = Clipboard.GetContent();
            if (!data.Contains(StandardDataFormats.Text)) return;
            var text = await data.GetTextAsync();
            if (_closed || _page != "chat" || _conversation != conversation || _prompt.Text != draft || text.Length == 0) return;
            _prompt.Focus(FocusState.Programmatic);
            _prompt.Select(start, length);
            _prompt.SelectedText = text;
            _prompt.Select(_prompt.SelectionStart + _prompt.SelectionLength, 0);
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
        { if (!_closed) SetStatus("Windows could not paste from the clipboard."); }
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
        _welcomeRequest?.Cancel();
        var context = _activeRequestContext = CaptureContext(conversation.Target);
        var token = _turn = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var text = new StringBuilder();
        var firstTurn = conversation.Messages.Count == 0;
        var assembler = new ReplyAccumulator(selected, conversation.Target, DateTimeOffset.UtcNow);
        var instructions = ActiveChatInstructions(selected);
        var reply = new Turn("", selected.Id, ReplyIdentity.ProviderId(conversation.Target, selected), false);
        var completed = false;
        conversation.Model = selected.Id;
        conversation.Messages.Add(PortableConversations.TextMessage(Role.user, input, timestamp: DateTimeOffset.UtcNow));
        _prompt.Text = "";
        AppendUserTurn(input);
        var output = AppendReply(reply with { Content = "Waiting for reply…" }, conversation.Target);
        PlaceComposer();
        FollowTranscript();
        SetStatus("");
        RefreshChatControls();
        var toolChoice = conversation.Target == ChatTarget.Gateway ? _preferences.ToolChoice : ChatToolChoice.Automatic;
        var tools = LocalPlugins.Enabled(_preferences.LocalPlugins);
        var localContext = new LocalToolContext(_models, _state, profile, conversation.Id, ConfirmLocalDeleteAsync);
        var userMessageCount = conversation.Messages.Count;
        var renderQueued = false;
        try
        {
            await foreach (var delta in api.StreamChatAsync(Protocol(conversation.Target), selected, conversation, token.Token, context,
                assembler, instructions, toolChoice, tools, localContext))
            {
                text.Append(delta);
                // Coalesce deltas already available in this dispatch without adding a timed delay.
                if (!renderQueued) renderQueued = _chat.DispatcherQueue.TryEnqueue(RenderPendingText);
            }
            completed = true;
            if (text.Length == 0) SetStatus("The service finished without a text reply. Non-text parts can be exchanged with the web app.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested && !_closed) { SetStatus("Reply stopped."); }
        catch (Exception e) when (!_closed) { SetStatus(Problem(e)); }
        catch (Exception) when (_closed) { }
        finally
        {
            var message = assembler.Snapshot(completed);
            reply = Turn.From(message, !completed);
            if (message.Parts.Count > 0) conversation.Messages.Add(message);
            conversation.Updated = DateTimeOffset.UtcNow;
            var saved = false;
            try { _state.Save(profile, conversation); saved = true; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { if (!_closed) SetStatus("Windows could not save this conversation."); }
            token.Dispose();
            _turn = null;
            _activeRequestContext = null;
            if (!_closed)
            {
                var following = IsFollowingTranscript();
                if (conversation.Messages.Count > userMessageCount + (message.Parts.Count > 0 ? 1 : 0)) RenderTurns();
                else if (message.Parts.Count == 0) _turns.Children.Remove(output.Root);
                else SettleReply(output, reply);
                if (following) FollowTranscript();
                RefreshHistory();
                RefreshChatControls();
                _refreshSettingsConnectionActions?.Invoke();
                if (saved && firstTurn && conversation.Target == ChatTarget.Gateway) QueueConversationName(profile, conversation);
            }
        }

        void RenderPendingText()
        {
            renderQueued = false;
            if (_closed || _turn != token) return;
            var following = IsFollowingTranscript();
            output.LiveText.Text = text.ToString();
            if (following) FollowTranscript();
        }
    }

    private async Task<bool> ConfirmLocalDeleteAsync(Conversation conversation, CancellationToken token)
    {
        if (!CanShowSettings) return false;
        var confirmed = false;
        var body = SettingsPanel("Chat History tool");
        body.Children.Add(BodyText($"The assistant requested deletion of “{conversation.Title}” from your local history. This cannot be undone."));
        var dialog = new ContentDialog { XamlRoot = Shell.XamlRoot, Title = "Delete conversation?", Content = body,
            PrimaryButtonText = "Delete", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close, RequestedTheme = Shell.RequestedTheme };
        dialog.PrimaryButtonClick += (_, _) => confirmed = true;
        _settingsDialog = dialog;
        using var stop = token.Register(() => DispatcherQueue.TryEnqueue(() => { if (ReferenceEquals(_settingsDialog, dialog)) dialog.Hide(); }));
        try { await dialog.ShowAsync(); }
        finally { _settingsDialog = null; }
        return confirmed && !token.IsCancellationRequested && !_closed;
    }

    private bool IsFollowingTranscript() => _transcript.ScrollableHeight - _transcript.VerticalOffset < 100;

    private Flyout CatalogPicker(string label, Func<IEnumerable<CatalogItem>> entries, Action<CatalogItem> select, Button? footer = null)
    {
        var filter = new TextBox { PlaceholderText = label };
        AutomationProperties.SetName(filter, label);
        var list = new ListView { IsItemClickEnabled = true, SelectionMode = ListViewSelectionMode.None, MaxHeight = 360 };
        var panel = new StackPanel { Width = 280, Spacing = 8 };
        var summary = BodyText("");
        panel.Children.Add(filter);
        panel.Children.Add(list);
        panel.Children.Add(summary);
        if (footer is not null) panel.Children.Add(footer);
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

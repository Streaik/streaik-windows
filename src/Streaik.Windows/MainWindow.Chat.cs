using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Streaik.Client;
using Streaik.Vercel.Models;
using Windows.System;
using Windows.UI.Core;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private const double ChatScrollGutter = 16;
    private Grid _chat = null!;
    private Grid _chatBody = null!;
    private StackPanel _dock = null!;
    private TextBlock _welcome = null!;
    private ScrollViewer _transcript = null!;
    private StackPanel _turns = null!;
    private TextBox _prompt = null!;
    private Button _model = null!;
    private TextBlock _modelCaption = null!;
    private Button _clearModel = null!;
    private bool _modelSelectionCleared;
    private readonly List<string> _modelCandidates = [];
    private string? _selectedModelId
    {
        get => _modelCandidates.FirstOrDefault();
        set
        {
            _modelSelectionCleared = false;
            _modelCandidates.Clear();
            if (value is not null) _modelCandidates.Add(value);
        }
    }
    private Button _send = null!;
    private Button _stop = null!;
    private InfoBar _notice = null!;
    private TextBlock _contextSize = null!;
    private readonly List<ReplyView> _replyViews = [];
    private bool _composingPrompt;

    private static string? PartSummary(UIMessage message)
    {
        var parts = message.Parts.Where(p => p.Type is not ("text" or "step-start") && (message.Role != Role.assistant
            || (p.Type is not ("reasoning" or "dynamic-tool") && !p.Type.StartsWith("tool-", StringComparison.Ordinal)))).ToArray();
        if (parts.Length == 0) return null;
        var types = parts.Select(p => p.Type == "file" ? "file" : p.Type.StartsWith("tool-", StringComparison.Ordinal) || p.Type == "dynamic-tool"
            ? "tool activity" : p.Type.StartsWith("source-", StringComparison.Ordinal) ? "source" : p.Type == "reasoning" ? "reasoning" : "other data").Distinct();
        return $"Included in export: {string.Join(", ", types)}.";
    }

    private StreaikApi? ChatApi(ChatTarget? target) => target switch
    {
        ChatTarget.Gateway => _edition.Gateway, ChatTarget.Agents => _edition.Agents, _ => null
    };
    private IEnumerable<CatalogItem> ChatModels => _models.Where(ChatOptionsForGateway);

    private void BuildChat()
    {
        _chat = new Grid();
        _chat.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _chat.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        _chat.RowDefinitions.Add(new() { Height = GridLength.Auto });

        _modelCaption = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis };
        _model = new DropDownButton { MaxWidth = 310, Content = _modelCaption };
        AutomationProperties.SetName(_model, "Select model");
        _model.Flyout = ChatPicker("Search models", () => ChatModels, () => SelectorFor(AppAgentRole.SelectModel) is not null,
            () => _modelCandidates.ToArray(), (removed, added, multiple) =>
        {
            if (!CanChangeConnection) return;
            _chatAgentSelection = null;
            ChangeCandidates(_modelCandidates, _modelCandidates.ToArray(), removed, added, multiple);
            _modelSelectionCleared = _modelCandidates.Count == 0;
            RefreshChatControls();
        }, groupModels: true);
        _clearModel = IconButton("Clear model selection", Icon.Dismiss, (_, _) =>
        {
            if (!CanChangeConnection || _agentMode) return;
            if (_model.Flyout.IsOpen) _model.Flyout.Hide();
            _modelCandidates.Clear();
            _modelSelectionCleared = true;
            _chatAgentSelection = null;
            _model.Focus(FocusState.Programmatic);
            RefreshChatControls();
        });
        _clearModel.VerticalAlignment = VerticalAlignment.Center;
        _chat.Children.Add(BuildChatPickerBar());

        // Move the overlay scrollbar into the right padding without moving the message/composer edge.
        _chatBody = new Grid { Padding = new(20, 0, 20 - ChatScrollGutter, 8) };
        _chatBody.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        _chatBody.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var chatViewport = CenterColumn(_chatBody, 940);
        Grid.SetRow(chatViewport, 1);
        _chat.Children.Add(chatViewport);

        _turns = new StackPanel { Spacing = 20, Padding = new(0, 12, ChatScrollGutter, 16) };
        _transcript = new ScrollViewer { Content = _turns, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        AutomationProperties.SetName(_transcript, "Chat messages");
        _chatBody.Children.Add(_transcript);

        _dock = new StackPanel { Spacing = 8, Margin = new(0, 4, ChatScrollGutter, 8) };
        _welcome = BodyText("Welcome");
        _welcome.Style = (Style)Application.Current.Resources["TitleTextBlockStyle"];
        _welcome.TextAlignment = TextAlignment.Center;
        _welcome.Margin = new(0, 0, 0, 16);
        AutomationProperties.SetHeadingLevel(_welcome, AutomationHeadingLevel.Level1);
        _dock.Children.Add(_welcome);
        _notice = new InfoBar { IsClosable = false, Severity = InfoBarSeverity.Informational };
        _dock.Children.Add(_notice);
        _dock.Children.Add(BuildChatProgress());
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
        right.Children.Add(IconButton("Context", Icon.Info, async (_, _) => await ShowContextAsync()));
        _send = IconButton("Send message", Icon.Send, async (_, _) => await SendAsync());
        _send.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        right.Children.Add(_send);
        _stop = IconButton("Stop reply", Icon.Stop, (_, _) => _turn?.Cancel());
        right.Children.Add(_stop);
        toolbar.Children.Add(right);
        _dock.Children.Add(toolbar);
        _contextSize = Caption("");
        _contextSize.Visibility = Visibility.Collapsed;
        _dock.Children.Add(_contextSize);
        _chatBody.Children.Add(_dock);

        var disclaimer = new TextBlock { Text = $"{App.DisplayName} can make mistakes. Check important information.", TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center, Margin = new(16, 0, 16, 8) };
        disclaimer.Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"];
        Grid.SetRow(disclaimer, 2);
        _chat.Children.Add(disclaimer);
        InitializeMessageTimeRefresh();
        RenderTurns();
    }

    private void RefreshChatControls()
    {
        if (_model is null || _send is null || _closed) return;
        var route = ActiveChatRoute;
        var selected = SelectedChatItem(route);
        var selectedModels = _agentMode ? [] : ModelChoices();
        var caption = selectedModels.Length == 0 ? "Select model" : string.Join(", ", selectedModels.Select(ModelPickerPresentation.Label));
        _modelCaption.Text = caption;
        _model.IsEnabled = CanChangeConnection && _edition.Gateway is not null && ChatModels.Any();
        _clearModel.Visibility = !_agentMode && (selectedModels.Length != 0 || _modelCandidates.Count != 0) ? Visibility.Visible : Visibility.Collapsed;
        _clearModel.IsEnabled = CanChangeConnection;
        AutomationProperties.SetHelpText(_model, caption);
        ToolTipService.SetToolTip(_model, $"{caption}\nGateway · /{_preferences.GatewayProtocol.Path()}");
        RefreshAgentChatControls(route, selected);
        _send.IsEnabled = CanChangeConnection && ChatApi(route?.Target) is not null && (selected is not null || _agentMode && AgentChoices().Length > 1)
            && !string.IsNullOrWhiteSpace(_prompt.Text);
        _send.Visibility = _turn is null ? Visibility.Visible : Visibility.Collapsed;
        _stop.Visibility = _turn is null ? Visibility.Collapsed : Visibility.Visible;
        RefreshContextSize();
    }

    private CatalogItem[] ModelChoices()
    {
        if (_modelSelectionCleared && !_agentMode) return [];
        if (_modelCandidates.Count != 0) return PickedItems(ChatModels, _modelCandidates, SelectorFor(AppAgentRole.SelectModel) is not null);
        return (AssignedChatModel() ?? ChatModels.FirstOrDefault()) is { } fallback ? [fallback] : [];
    }

    private CatalogItem? SelectedModelChatItem() => ModelChoices().FirstOrDefault();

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
        _selectedModelId = null;
        _conversation = new();
        _prompt.Text = "";
        RenderTurns();
        RefreshChatControls();
        QueueWelcome();
    }

    private void RenderTurns()
    {
        _turns.Children.Clear();
        _replyViews.Clear();
        _messageTimes.Clear();
        var messages = _conversation.Messages;
        for (var i = 0; i < messages.Count; i++)
        {
            var turn = messages[i];
            if (turn.Role == Role.user) AppendUserTurn(turn);
            else if (turn.Role == Role.assistant)
            {
                var reply = AppendReply(_conversation.TargetFor(turn), PortableConversations.MetadataString(turn, "model"),
                    PortableConversations.MetadataString(turn, "provider"));
                UpdateReply(reply, turn, live: false, foldTrailing: i + 1 == messages.Count || messages[i + 1].Role != Role.assistant);
            }
        }
        PlaceComposer();
        FollowTranscript();
    }

    private void AppendUserTurn(UIMessage message)
    {
        var row = new Grid();
        row.ColumnDefinitions.Add(new() { Width = new(15, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = new(85, GridUnitType.Star) });
        var bubble = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Right };
        Grid.SetColumn(bubble, 1);
        if (ChatMessageTime.Read(message) is { } timestamp)
        {
            var label = TimestampLabel();
            label.HorizontalAlignment = HorizontalAlignment.Right;
            SetMessageTime(label, timestamp);
            bubble.Children.Add(label);
        }
        var text = BodyText(PortableConversations.Text(message));
        text.IsTextSelectionEnabled = true;
        bubble.Children.Add(new Border { Style = (Style)Application.Current.Resources["UserChatBubbleStyle"], Child = text });
        if (PartSummary(message) is { } other) bubble.Children.Add(BodyText(other));
        row.Children.Add(bubble);
        _turns.Children.Add(row);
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
        if (!CanChangeConnection || !_send.IsEnabled || ActiveChatRoute is not { } route || _edition.Profile is not { } profile) return;
        var input = _prompt.Text.Trim();
        if (input.Length == 0) return;

        var conversation = _conversation;
        var modelChoices = ModelChoices();
        var agentChoices = _agentMode ? AgentChoices() : [];
        var modelIds = modelChoices.Select(item => item.Id).ToArray();
        var agentKeys = agentChoices.Select(item => item.Id).ToArray();
        _welcomeRequest?.Cancel();
        var token = _turn = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var firstTurn = conversation.Messages.Count == 0;
        var sentAt = DateTimeOffset.UtcNow;
        var decisions = new List<UIMessagePart>();
        var choicesMade = new List<string>();
        ChatRun? run = null;
        CatalogItem? answer = null;
        ReplyAccumulator? assembler = null;
        ReplyView? output = null;
        var completed = false;
        var messageSent = PortableConversations.TextMessage(Role.user, input, timestamp: sentAt);
        conversation.Messages.Add(messageSent);
        _prompt.Text = "";
        AppendUserTurn(messageSent);
        PlaceComposer();
        FollowTranscript();
        SetStatus("");
        Progress("Assistant is responding…", null);
        RefreshChatControls();
        _refreshSettingsConnectionActions?.Invoke();
        var tools = LocalPlugins.Enabled(_preferences.LocalPlugins);
        var displayedMessages = conversation.Messages.Count;
        var renderQueued = false;
        try
        {
            run = await ResolveChatRunAsync(route, modelChoices, agentChoices, profile, conversation, decisions,
                _preferences.ToolChoice != ChatToolChoice.None && tools.Count > 0, Progress, token.Token);
            if (ChatApi(run.Route.Target) is not { } api) throw new ClientFailure("The selected chat route is unavailable.");
            var context = _activeRequestContext = CaptureContext(run.Route.Target);
            answer = run.Hosted is null ? run.Model : null;
            assembler = new(answer, run.Route.Target, sentAt);
            for (var i = decisions.Count - 1; i >= 0; i--) assembler.PrependDecision(decisions[i]);
            if (answer is not null) RememberAnswer(answer);
            output = AppendReply(run.Route.Target, answer?.Id, answer is null ? null : ReplyIdentity.ProviderId(run.Route.Target, answer));
            SetMessageTime(output.Timestamp, sentAt);
            UpdateReply(output, assembler.Snapshot(completed: false), live: true, foldTrailing: false);
            if (run.Hosted is null) Progress("Assistant is responding…", null);
            var toolChoice = run.Route.Target == ChatTarget.Gateway ? _preferences.ToolChoice : ChatToolChoice.Automatic;
            var localContext = new LocalToolContext(_models, _state, profile, conversation.Id, ConfirmLocalDeleteAsync);
            await foreach (var _ in api.StreamChatAsync(run.Route.Protocol, run.Model, conversation, token.Token, context,
                assembler, run.Instructions, toolChoice, tools, localContext, _preferences.ToolOutput with { }, QueueRender,
                run.InlineAgent, run.ProviderSettings, run.Hosted, OnModelSelected)) { }
            completed = true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested && !_closed) { SetStatus("Reply stopped."); }
        catch (Exception e) when (!_closed) { SetStatus(Problem(e)); }
        catch (Exception) when (_closed) { }
        finally
        {
            if (assembler is null && decisions.Count != 0)
            {
                assembler = new(null, conversation.Target, sentAt);
                for (var i = decisions.Count - 1; i >= 0; i--) assembler.PrependDecision(decisions[i]);
            }
            if (run?.Hosted is { } selection && answer is null && !token.IsCancellationRequested)
                assembler?.PrependDecision(ChatDecisions.Activity(DecisionKind.Model, selection.Request, null));
            var message = assembler?.Snapshot(completed);
            var following = !_closed && IsFollowingTranscript();
            if (!_closed && output is not null) ShowFinishedRounds();
            if (answer is null && firstTurn) conversation.RememberChatCandidates(modelIds, agentKeys);
            if (message is { Parts.Count: > 0 }) conversation.Messages.Add(message);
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
                SetChatProgress(null);
                _refreshImagePage?.Invoke();
                if (message is not { Parts.Count: > 0 })
                {
                    if (output is not null)
                    {
                        _turns.Children.Remove(output.Root);
                        _replyViews.Remove(output);
                        _messageTimes.Remove(output.Timestamp);
                    }
                    var last = _replyViews.LastOrDefault();
                    if (last?.Message is { } previous && conversation.Messages.LastOrDefault() == previous)
                        UpdateReply(last, previous, live: false, foldTrailing: true);
                    else if (completed) SetStatus("The service finished without a reply.");
                }
                else UpdateReply(output ?? AppendReply(conversation.Target, null, null), message, live: false, foldTrailing: true);
                if (following) FollowTranscript();
                RefreshHistory();
                RefreshChatControls();
                _refreshSettingsConnectionActions?.Invoke();
                if (saved && firstTurn && answer is not null && conversation.Target == ChatTarget.Gateway) QueueConversationName(profile, conversation);
            }
        }

        void Progress(string phase, string? choice)
        {
            if (choice is not null) choicesMade.Add(choice);
            SetChatProgress(choicesMade.Count == 0 ? phase : $"{phase}  {string.Join(" · ", choicesMade)}");
        }

        void RememberAnswer(CatalogItem model)
        {
            if (!_agentMode && _modelCandidates.Count == 0) _selectedModelId = model.Id;
            conversation.SetChatSelection(run!.Route, run.AgentKey, model.Id, modelIds, agentKeys, run.OriginalProtocol, _requestedAgentRoute is null);
        }

        void OnModelSelected(CatalogItem selected)
        {
            answer = selected;
            RememberAnswer(selected);
            assembler!.PrependDecision(ChatDecisions.Activity(DecisionKind.Model, run!.Hosted!.Request, selected.Id));
            if (_closed || output is null) return;
            output.Model = selected.Id;
            output.Provider = ReplyIdentity.ProviderId(run.Route.Target, selected);
            output.ProviderLogo = null;
            UpdateReplyHeader(output);
            Progress("Assistant is responding…", $"Model: {selected.Name}");
        }

        void QueueRender()
        {
            // Coalesce frames already available in this dispatch, including reasoning and tool-only frames.
            if (!renderQueued) renderQueued = _chat.DispatcherQueue.TryEnqueue(RenderPendingReply);
        }

        void RenderPendingReply()
        {
            renderQueued = false;
            if (_closed || _turn != token || output is null || assembler is null) return;
            var following = IsFollowingTranscript();
            ShowFinishedRounds();
            UpdateReply(output!, assembler.Snapshot(completed: false), live: true, foldTrailing: false);
            if (following) FollowTranscript();
        }

        void ShowFinishedRounds()
        {
            while (displayedMessages < conversation.Messages.Count)
            {
                UpdateReply(output!, conversation.Messages[displayedMessages++], live: false, foldTrailing: false);
                output = AppendReply(conversation.Target, answer?.Id, answer is null ? null : ReplyIdentity.ProviderId(conversation.Target, answer));
            }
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

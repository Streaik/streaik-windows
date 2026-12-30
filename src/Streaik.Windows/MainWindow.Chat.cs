using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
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
    private Grid _welcomeHeader = null!;
    private TextBlock _welcome = null!;
    private Border _welcomeSkeleton = null!;
    private ScrollViewer _transcript = null!;
    private StackPanel _turns = null!;
    private TextBox _prompt = null!;
    private Button _model = null!;
    private TextBlock _modelCaption = null!;
    private Button _clearModel = null!;
    // Null inherits defaults; an empty array is an intentional clear.
    private string[]? _modelCandidates;
    private string? _selectedModelId
    {
        get => _modelCandidates?.FirstOrDefault();
        set => _modelCandidates = value is null ? null : [value];
    }
    private ComboBox _reasoning = null!;
    private Button _chatDictate = null!;
    private Button _send = null!;
    private Button _stop = null!;
    private InfoBar _notice = null!;
    private readonly List<ReplyView> _replyViews = [];
    private bool _composingPrompt;

    private static string? PartSummary(UIMessage message)
    {
        var parts = message.Parts.Where(p => p.Type is not ("text" or "step-start" or "file") && (message.Role != Role.assistant
            || (p.Type is not ("reasoning" or "dynamic-tool") && !p.Type.StartsWith("tool-", StringComparison.Ordinal)))).ToArray();
        if (parts.Length == 0) return null;
        var types = parts.Select(p => p.Type.StartsWith("tool-", StringComparison.Ordinal) || p.Type == "dynamic-tool"
            ? "tool activity" : p.Type.StartsWith("source-", StringComparison.Ordinal) ? "source" : p.Type == "reasoning" ? "reasoning" : "other data").Distinct();
        return $"Included in export: {string.Join(", ", types)}.";
    }

    private StreaikApi? ChatApi(ChatTarget? target) => target switch
    {
        ChatTarget.Gateway => _edition.Gateway, ChatTarget.Agents => _edition.Agents, _ => null
    };
    private IEnumerable<CatalogItem> GatewayChatModels => _models.Where(model => ChatOptionsForGateway(model)
        || model.SupportsOmnio() || model.SupportsGeminiLiveInteraction() || model.SupportsOpenAIRealtime() || model.SupportsAgentVoice() || model.SupportsTelenow() || model.SupportsDb60() || model.SupportsSuisseSpeech() || model.SupportsLison());
    private IEnumerable<CatalogItem> UnfilteredChatModels => ModelChatRoute.Target == ChatTarget.Direct ? _directModels : GatewayChatModels;
    private IEnumerable<CatalogItem> ChatModels => VisiblePickerModels(UnfilteredChatModels);
    private bool CanChooseMultipleModels => ModelChatRoute.Target == ChatTarget.Gateway && SelectorFor(AppAgentRole.SelectModel) is not null;

    private void BuildChat()
    {
        _chat = new Grid();
        _chat.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _chat.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        _chat.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _chatBackdrop = new Border { IsHitTestVisible = false, Opacity = _preferences.ChatBackgroundOpacity / 100d };
        Grid.SetRow(_chatBackdrop, 1);
        _chat.Children.Add(_chatBackdrop);

        _modelCaption = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis };
        _model = new DropDownButton { MaxWidth = 310, Content = _modelCaption };
        _model.Localize(AutomationProperties.NameProperty, "SelectModel");
        _model.Flyout = ChatPicker(L.Text("SearchModels"), () => ChatModels, () => CanChooseMultipleModels,
            () => ModelChoices().Select(item => item.Id).ToArray(), (removed, added, multiple) =>
        {
            if (!CanEditChat) return;
            var previous = ModelChoices();
            var realtime = added.FirstOrDefault(id => ChatModels.Any(model => model.Id == id && model.SupportsChat()));
            _modelCandidates = realtime is not null ? [realtime]
                : ModelSelection.ApplyChange(previous.Where(item => added.Length == 0 || !item.SupportsChat()).Select(item => item.Id), removed, added, multiple);
            _chatAgentSelection = null;
            UpdateDirectProtocolForModel();
            RefreshChatControls();
        }, providerType: ModelProviderType.Language);
        _clearModel = IconButton(L.Ref("ClearModelSelection"), Icon.Dismiss, (_, _) =>
        {
            if (!CanEditChat || _agentMode) return;
            if (_model.Flyout.IsOpen) _model.Flyout.Hide();
            _modelCandidates = [];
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
        _transcript.Localize(AutomationProperties.NameProperty, "ChatMessages");
        _chatBody.Children.Add(_transcript);

        _dock = new StackPanel { Spacing = 8, Margin = new(0, 4, ChatScrollGutter, 8) };
        _welcomeHeader = new Grid { MinHeight = 38, Padding = new(0, 0, 0, 22) };
        _welcome = BodyText("");
        _welcome.Style = (Style)Application.Current.Resources["TitleTextBlockStyle"];
        _welcome.TextAlignment = TextAlignment.Center;
        _welcome.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetHeadingLevel(_welcome, AutomationHeadingLevel.Level1);
        _welcomeHeader.Children.Add(_welcome);
        _welcomeSkeleton = new Border { MaxWidth = 280, Height = 28, CornerRadius = new(6), Opacity = .35,
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false,
            Background = (Brush)Application.Current.Resources["ControlStrongFillColorDefaultBrush"] };
        AutomationProperties.SetAccessibilityView(_welcomeSkeleton, AccessibilityView.Raw);
        _welcomeHeader.Children.Add(_welcomeSkeleton);
        RefreshWelcomeHeader();
        _dock.Children.Add(_welcomeHeader);
        _notice = new InfoBar { IsClosable = false, Severity = InfoBarSeverity.Informational };
        _dock.Children.Add(_notice);
        _dock.Children.Add(BuildChatProgress());
        _dock.Children.Add(BuildComposerMetadata());
        _dock.Children.Add(BuildChatAttachmentStrip());
        _attachmentDraftNotice = new InfoBar { IsClosable = false, Severity = InfoBarSeverity.Warning };
        _dock.Children.Add(_attachmentDraftNotice);
        _prompt = new TextBox {  AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 70, MaxHeight = 170 }.Localize(TextBox.PlaceholderTextProperty, "AskAnything");
        _prompt.Localize(AutomationProperties.NameProperty, "AskAnything");
        _prompt.Localize(AutomationProperties.HelpTextProperty, "EnterSendsTheMessageShiftEnterStartsANewLine");
        _prompt.TextChanged += (_, _) => RefreshChatControls();
        _prompt.TextCompositionStarted += (_, _) => _composingPrompt = true;
        _prompt.TextCompositionEnded += (_, _) => _composingPrompt = false;
        _prompt.LostFocus += (_, _) => _composingPrompt = false;
        _prompt.PreviewKeyDown += PromptKeyDown;
        EnableComposerFilePaste(_prompt, LoadChatAttachmentsAsync);
        _dock.Children.Add(_prompt);

        var toolbar = new Grid();
        toolbar.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        toolbar.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        left.Children.Add(BuildChatAttachmentMenu());
        left.Children.Add(IconButton(L.Ref("ChatSettings"), Icon.Settings, async (_, _) => await ShowChatSettingsAsync()));
        toolbar.Children.Add(left);
        var right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 4 };
        right.Children.Add(BuildReasoningPicker());
        right.Children.Add(IconButton(L.Ref("Context"), Icon.Info, async (_, _) => await ShowContextAsync()));
        _chatDictate = BuildComposerDictation("chat", _prompt, () => !_agentMode && CanEditChatAttachments, _ => { }, SetStatus);
        right.Children.Add(_chatDictate);
        BuildRealtimeControls(right);
        _send = IconButton(L.Text("SendMessage"), Icon.Send, async (_, _) => await InvokeComposerActionAsync());
        _send.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        BuildVoiceStartupIndicator();
        right.Children.Add(_send);
        _stop = IconButton(L.Ref("StopReply"), Icon.Stop, async (_, _) => await StopChatReplyAsync());
        right.Children.Add(_stop);
        Grid.SetColumn(right, 1);
        toolbar.Children.Add(right);
        _dock.Children.Add(toolbar);
        EnableChatFileDrop(_dock);
        _chatBody.Children.Add(_dock);

        var footer = new Grid { Margin = new(16, 0, 16, 8), ColumnSpacing = 8 };
        footer.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var disclaimer = new TextBlock { TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center }
            .Localize(TextBlock.TextProperty, "CanMakeMistakesCheckImportantInformation", App.DisplayName);
        disclaimer.Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"];
        footer.Children.Add(disclaimer);
        if (App.BuildStamp is { Length: > 0 } stamp)
        {
            var version = new TextBlock { Text = stamp, VerticalAlignment = VerticalAlignment.Bottom,
                Style = (Style)Application.Current.Resources["ChatTimestampStyle"] };
            Grid.SetColumn(version, 1);
            footer.Children.Add(version);
        }
        Grid.SetRow(footer, 2);
        _chat.Children.Add(footer);
        InitializeMessageTimeRefresh();
        RenderTurns();
        _ = RestoreChatBackgroundAsync();
    }

    private ComboBox BuildReasoningPicker()
    {
        var picker = ChatEffortPicker();
        picker.Name = "ComposerReasoning";
        picker.MinWidth = 104;
        picker.VerticalAlignment = VerticalAlignment.Center;
        picker.Visibility = Visibility.Collapsed;
        picker.Localize(AutomationProperties.NameProperty, "ReasoningLevel");
        picker.Localize(ToolTipService.ToolTipProperty, "ReasoningLevel");
        return _reasoning = picker;
    }

    private ComboBox ChatEffortPicker()
    {
        var picker = new ComboBox();
        foreach (var level in Enum.GetValues<ChatReasoningLevel>())
            picker.Items.Add(new ComboBoxItem { Tag = level }.Localize(ContentControl.ContentProperty,
                level == ChatReasoningLevel.Default ? "Default" : $"Reasoning{level}"));
        SyncChatEffort(picker);
        picker.SelectionChanged += (_, _) =>
        {
            if (!CanEditChatAttachments || picker.SelectedItem is not ComboBoxItem { Tag: ChatReasoningLevel level }
                || _preferences.Reasoning == level) return;
            _preferences.Reasoning = level;
            SavePreferences();
            SyncChatEffort(_reasoning);
            _refreshSettingsConnectionActions?.Invoke();
        };
        return picker;
    }

    private void SyncChatEffort(ComboBox picker) => picker.SelectedItem = picker.Items.OfType<ComboBoxItem>()
        .FirstOrDefault(item => Equals(item.Tag, _preferences.Reasoning));

    private void RefreshChatControls()
    {
        if (_model is null || _send is null || _closed) return;
        var route = ActiveChatRoute;
        var selected = SelectedChatItem(route);
        var selectedModels = _agentMode ? [] : ModelChoices();
        RefreshModelFavorites(_modelFavorite, selectedModels);
        var caption = ModelPickerCaption(selectedModels, L.Text("SelectModel"), ModelProviderType.Language, ChatModels);
        _modelCaption.Text = caption;
        _model.IsEnabled = CanEditChat && CanChatOn(ModelChatRoute.Target) && ChatModels.Any();
        _clearModel.Visibility = !_agentMode && (selectedModels.Length != 0 || _modelCandidates is { Length: > 0 }) ? Visibility.Visible : Visibility.Collapsed;
        _clearModel.IsEnabled = CanEditChat;
        AutomationProperties.SetHelpText(_model, caption);
        ToolTipService.SetToolTip(_model, $"{caption}\n{ModelChatRoute.Target} · /{ModelChatRoute.Protocol.Path()}");
        RefreshAgentChatControls(route, selected);
        var attachmentDraftValid = RefreshChatAttachmentControls();
        _reasoning.Visibility = route is { } current && ChatRoutes.SupportsReasoning(current.Target) ? Visibility.Visible : Visibility.Collapsed;
        _reasoning.IsEnabled = CanEditChatAttachments;
        var dictating = ComposerDictating(_prompt);
        if (dictating || _turn is null) _prompt.IsReadOnly = dictating;
        UpdateComposerDictation(_chatDictate, _prompt, !_agentMode && CanEditChatAttachments);
        if (_agentMode) _chatDictate.Visibility = Visibility.Collapsed;
        _send.IsEnabled = !dictating && attachmentDraftValid && CanEditChatAttachments && !ChatMcpPending && CanChatOn(route?.Target) && (selected is not null || _agentMode && AgentChoices().Length > 1)
            && (!string.IsNullOrWhiteSpace(_prompt.Text) || _chatAttachments.Count != 0);
        _send.Visibility = _turn is null ? Visibility.Visible : Visibility.Collapsed;
        _stop.Visibility = _turn is null ? Visibility.Collapsed : Visibility.Visible;
        RefreshRealtimeChat();
        RefreshScheduleSummary();
        RefreshComposerMetadata(route);
        _refreshSpeechPage?.Invoke();
        if (_realtimeChat is { Native: false } voice) _ = DrainVoiceChatAsync(voice);
    }

    private CatalogItem[] ModelChoices()
    {
        var remaining = ModelSelection.WithoutHiddenVoiceChoices(UnfilteredChatModels, _modelCandidates, _preferences.ShowVoiceModels);
        if (remaining is { Length: > 0 }) _modelCandidates = remaining;
        if (remaining is not { Length: 0 } && _modelCandidates is { } ids && (ids.Length > 0 || !_agentMode))
            return ModelSelection.Pick(ChatModels, ids, CanChooseMultipleModels);
        var agent = ResolveAppAgent(AppAgentRole.Chat)?.Definition;
        var models = ModelChatRoute is { Target: ChatTarget.Direct } route && Direct is { } direct
            ? ChatModels.Where(model => direct.Supports(model, route.Protocol)) : ChatModels;
        var selected = ModelSelection.ForChat(models, agent, null, CanChooseMultipleModels);
        if (remaining is not null) _modelCandidates = selected.Select(model => model.Id).ToArray();
        return selected;
    }

    private CatalogItem? SelectedModelChatItem() => ModelChoices().FirstOrDefault();

    private void SetStatus(string message)
    {
        _statusResource = null;
        ShowStatus(message);
    }

    private LocalizedText? _statusResource;

    private void SetStatus(LocalizedText message)
    {
        _statusResource = message;
        ShowStatus(message.ToString());
    }

    private void RefreshStatusLanguage()
    {
        if (_statusResource is { } resource) ShowStatus(resource.ToString());
    }

    private void ShowStatus(string message)
    {
        _status = message;
        if (_notice is not null)
        {
            _notice.Message = message;
            _notice.IsOpen = message.Length > 0;
            UpdateChatNoticeVisibility(_notice);
        }
    }

    private void ResetConversation()
    {
        if (ComposerDictating("chat")) CancelComposerDictation();
        ResetWelcome();
        _chatAgentSelection = null;
        _selectedModelId = null;
        _restoredModelRoute = null;
        _scheduleDraft = null;
        _conversation = new();
        ClearChatAttachments();
        _prompt.Text = "";
        RenderTurns();
        RefreshChatControls();
        QueueWelcome();
    }

    private void RenderTurns()
    {
        StopRealtimeChat(refresh: false);
        _liveOutput = null;
        _displayedRounds.Clear();
        SetChatProgress(CurrentRun?.Progress);
        SetStatus(CurrentRun?.Notice ?? _runNotices.GetValueOrDefault(_conversation.Id) ?? "");
        _savedComposerUsage = default;
        _summarizedChatMessages = 0;
        _liveComposerReply = null;
        _turns.Children.Clear();
        _replyViews.Clear();
        _messageTimes.Clear();
        var messages = _conversation.Messages.Where(message => message.Parts.Count != 0 || !PortableConversations.HasRealtimeUsage(message)).ToList();
        var lastPrompt = CurrentRun?.Reply is null ? messages.Count : messages.FindLastIndex(item => item.Role == Role.user);
        ReplyView? previousRound = null;
        for (var i = 0; i < messages.Count; i++)
        {
            var turn = messages[i];
            if (turn.Role == Role.user) AppendUserTurn(turn);
            if (turn.Role == Role.assistant)
            {
                var reply = AppendReply(_conversation.TargetFor(turn), PortableConversations.MetadataString(turn, "model"),
                    PortableConversations.MetadataString(turn, "provider"), previousRound);
                UpdateReply(reply, turn, live: false, foldTrailing: i + 1 == messages.Count || messages[i + 1].Role != Role.assistant);
                if (i > lastPrompt) _displayedRounds.Add((turn, turn.Parts, reply));
                previousRound = reply;
            }
            else previousRound = null;
        }
        if (CurrentRun is { Reply: not null } active) RenderStream(active);
        PlaceComposer();
        RefreshComposerMetadata(ActiveChatRoute);
        FollowTranscript();
    }

    private TextBlock? AppendUserTurn(UIMessage message)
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
        var prompt = PortableConversations.Text(message);
        TextBlock? text = null;
        if (prompt.Length > 0)
        {
            text = BodyText(prompt);
            text.IsTextSelectionEnabled = true;
            bubble.Children.Add(new Border { Style = (Style)Application.Current.Resources["UserChatBubbleStyle"], Child = text });
        }
        foreach (var part in message.Parts)
        {
            if (ChatAttachments.DisplayName(part) is not { } name) continue;
            bubble.Children.Add(new Border { Style = (Style)Application.Current.Resources["ChatBadgeStyle"],
                HorizontalAlignment = HorizontalAlignment.Right, Child = AttachmentBadgeContent(name, Icon.Attach) });
        }
        if (PartSummary(message) is { } other) bubble.Children.Add(BodyText(other));
        if (prompt.Length > 0)
        {
            var copy = MessageCopyButton("message", () => PortableConversations.Text(message));
            copy.HorizontalAlignment = HorizontalAlignment.Right;
            bubble.Children.Add(copy);
        }
        row.Children.Add(bubble);
        _turns.Children.Add(row);
        return text;
    }

    private void PlaceComposer()
    {
        var empty = _conversation.Messages.Count == 0;
        UpdateWelcomeHeaderVisibility();
        UpdateChatNoticeVisibility(_notice);
        UpdateChatNoticeVisibility(_attachmentDraftNotice);
        _transcript.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        _dock.VerticalAlignment = empty ? VerticalAlignment.Center : VerticalAlignment.Bottom;
        Grid.SetRow(_dock, empty ? 0 : 1);
        RefreshChatProgress();
    }

    // A closed InfoBar hides its contents, but still counts as a StackPanel child unless collapsed.
    private void UpdateChatNoticeVisibility(InfoBar notice) => notice.Visibility =
        notice.IsOpen || _conversation.Messages.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    private void FollowTranscript()
    {
        var conversation = _conversation;
        _chat.DispatcherQueue.TryEnqueue(() =>
        {
            if (!_closed && conversation == _conversation) _transcript.ChangeView(null, _transcript.ScrollableHeight, null, disableAnimation: true);
        });
    }

    private async void PromptKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_composingPrompt || e.Key != VirtualKey.Enter
            || InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down)) return;
        e.Handled = true;
        if (RealtimeChatChoice() is not null) await SendRealtimePromptAsync();
        else if (_realtimeChat is null && _send.IsEnabled && HasComposerDraft) await SendAsync();
    }

    private async Task SendAsync(string? spoken = null, string? resolvedPrompt = null, ScheduledTurn? scheduled = null)
    {
        if (scheduled is null && (!CanEditChat || (spoken is null && resolvedPrompt is null ? !_send.IsEnabled : !CanSubmitSpokenChat()))
            || _changingHistory || (scheduled?.Route ?? ActiveChatRoute) is not { } route || _edition.Profile is not { } profile
            || _conversationLibrary is not { } library) return;
        var voiceRun = spoken is null ? null : _realtimeChat;
        string? replyToSpeak = null;
        var input = scheduled is null ? spoken ?? resolvedPrompt?.Trim() ?? _prompt.Text.Trim() : "";
        var attachments = scheduled is null && spoken is null ? _chatAttachments.ToArray() : [];
        if (scheduled is null && input.Length == 0 && attachments.Length == 0) return;
        var savedFileRead = ChatMcpOptions.FileReadPreference(_preferences.ConvertAttachmentsToText);
        var uploadsEnabled = _preferences.ChatFileUploadsEnabled;
        var maxFileMb = _preferences.ChatMaxFileSizeMb;
        var reasoning = _preferences.Reasoning;

        async Task<List<UIMessagePart>> Prepare(CancellationToken ct) => attachments.Length == 0 ? [new TextUIPart { Text = input }] : await Task.Run(
            () => ChatAttachments.PrepareAsync(input, attachments, false, ct, uploadsEnabled, maxFileMb), ct);
        if (scheduled is null && spoken is null && DraftSchedule is { } draft)
        {
            await ScheduleDraftAsync(draft, library, route, Prepare);
            return;
        }
        var conversation = scheduled?.Chat ?? _conversation;
        var modelChoices = scheduled?.Models ?? ModelChoices();
        var agentChoices = scheduled?.Agents ?? (_agentMode ? AgentChoices() : []);
        var modelIds = modelChoices.Select(item => item.Id).ToArray();
        var agentKeys = agentChoices.Select(item => item.Id).ToArray();
        if (scheduled is null) CancelPendingWelcome();
        var agentMode = scheduled is null ? _agentMode : agentChoices.Length > 0;
        var selection = new TurnSelection(agentMode, scheduled is null ? _selectedAgentKey : agentKeys.FirstOrDefault(),
            scheduled is null ? SelectedAgentDefinition : FindLocalAgent(agentKeys.FirstOrDefault())?.Definition,
            scheduled is null ? _requestedAgentRoute : route,
            SelectedChatMcp(conversation.Id).ToArray(), ChatMcpOptions, EnabledChatLocalTools(),
            scheduled is null && !agentMode && modelChoices.FirstOrDefault() is { } first ? ActiveChatInstructions(first) : null);
        var choice = _preferences.ToolChoice;
        var policy = _preferences.ToolPolicy;
        var toolOutput = _preferences.ToolOutput with { };
        if (_runs.Start(conversation, _lifetime.Token) is not { } execution) return;
        _runNotices.Remove(conversation.Id);
        var token = execution.Cancellation;
        execution.Attach(Selected() && _page == "chat" && _settingsDialog is null);
        execution.InputChanged += RefreshRunHistory;
        var firstTurn = conversation.Messages.Count == 0;
        var sentAt = DateTimeOffset.UtcNow;
        var decisions = new List<UIMessagePart>();
        ChatRun? run = null;
        CatalogItem? answer = null;
        ReplyAccumulator? assembler = null;
        var completed = false;
        var runningLocalTool = false;
        var committed = false;
        if (Selected()) { _prompt.IsReadOnly = true; SetStatus(""); }
        RefreshChatControls();
        _refreshSettingsConnectionActions?.Invoke();
        var tools = LocalPlugins.ForRoute(LocalPlugins.Enabled(_preferences.LocalPlugins), route.Target, route.Protocol);
        var renderQueued = false;
        try
        {
            RefreshRunHistory();
            if (attachments.Length != 0) Progress("Preparing attachments…");
            var reuse = scheduled is not null && conversation.ScheduleLast is null && conversation.Messages.LastOrDefault() == scheduled.Opening;
            if (scheduled is not null)
            {
                try { await library.UpdateScheduleAsync(conversation, scheduled.At, token.Token); }
                catch
                {
                    // RefreshHistory can complete synchronously for Local storage.
                    // Don't immediately retry a stale claim from the selected chat.
                    _scheduleRetry[conversation.Id] = DateTimeOffset.UtcNow.AddMinutes(1);
                    throw;
                }
                _scheduleRetry.Remove(conversation.Id);
                token.Token.ThrowIfCancellationRequested();
                if (agentMode && route.Target == ChatTarget.Direct && selection.Agent is null)
                    selection = selection with { Agent = await ReadChatAgentAsync(agentKeys[0], token.Token) };
            }
            List<UIMessagePart> parts = scheduled is null ? await Prepare(token.Token) : [.. scheduled.Opening.Parts];
            var messageSent = reuse ? scheduled!.Opening : PortableConversations.Message(Role.user, parts, timestamp: sentAt);
            var history = reuse ? conversation.Messages : conversation.Messages.Append(messageSent);
            var skills = choice == ChatToolChoice.None || selection.AgentMode ? null : await CaptureChatSkillsAsync(route, profile, token.Token,
                selection: selection, progress: Progress, notice: Notice);
            run = await ResolveChatRunAsync(selection, route, modelChoices, agentChoices, profile, history, decisions,
                choice != ChatToolChoice.None && (tools.Count > 0 || skills is not null || CaptureChatMcp(route, selection: selection)?.HasTools == true), Progress, token.Token);
            if (!CanChatOn(run.Route.Target)) throw new ClientFailure("The selected chat route is unavailable.");
            var plugins = choice != ChatToolChoice.None ? await CaptureChatPluginsAsync(run, profile, token.Token, conversation.Id, selection, Progress, Notice) : default;
            if (choice != ChatToolChoice.None && (selection.AgentMode || plugins.Skills is { Count: > 0 }))
            {
                skills = await CaptureChatSkillsAsync(run.Route, profile, token.Token, plugins.Skills, run.Definition, selection, Progress, Notice);
            }
            var sciSpace = run.Route.Target == ChatTarget.Gateway && run.Model.Id == "scispace/agent" && run.Hosted is null;
            var fileRead = selection.AgentMode ? ChatMcpSettings.AgentFileRead(run.Definition) : savedFileRead;
            var readFiles = fileRead.Enabled && history.Any(message => message.Role == Role.user && message.Parts.Any(part => part.Type == "file"));
            var serverFileRead = readFiles && (run.Route.Target == ChatTarget.Agents || fileRead.Execution == "server");
            if (serverFileRead && run.Route.Target == ChatTarget.Direct) throw new ClientFailure(L.Text("FileReadRequiresGateway"));
            var preparedFiles = readFiles && !serverFileRead ? await Task.Run(() => ChatAttachments.ReadFilesAsync(history, token.Token), token.Token) : null;
            ChatAttachments.ValidateForRoute(sciSpace || serverFileRead ? ChatProtocol.Responses : run.Route.Protocol,
                sciSpace ? new[] { preparedFiles?.Last() ?? messageSent } : preparedFiles ?? history);
            token.Token.ThrowIfCancellationRequested();
            if (!reuse) conversation.Messages.Add(messageSent);
            committed = true;
            if (Selected() && spoken is null && scheduled is null)
            {
                ClearChatAttachments();
                if (resolvedPrompt is null) _prompt.Text = "";
                _prompt.IsReadOnly = false;
            }
            if (Selected() && !reuse)
            {
                AppendUserTurn(messageSent);
                PlaceComposer();
                FollowTranscript();
            }
            var mcp = execution.Mcp = CaptureChatMcp(run.Route, run.Clock, skills, pluginServers: plugins.Servers,
                hostedPlugins: plugins.Hosted is { Count: > 0 }, definition: run.Definition, elicit: ElicitProviderAsync, selection: selection);
            // Gateway and direct turns obtain local tools from the same projection as Configuration.
            if (run.Route.Target is ChatTarget.Gateway or ChatTarget.Direct) tools = Array.Empty<LocalTool>();
            if (run.Route.Target == ChatTarget.Agents && run.Clock is { Enabled: true, Hosted: false })
                tools = (LocalTool[])[.. tools, LocalPlugins.CurrentDateTime];
            var context = CaptureContext(run.Route.Target);
            execution.Context = mcp is null ? context : mcp.Apply(context);
            answer = execution.Answer = run.Hosted is null ? run.Model : null;
            assembler = execution.Reply = new(answer, run.Route.Target, sentAt);
            conversation.Target = run.Route.Target;
            if (sciSpace && ChatApi(run.Route.Target) is { } researchApi)
            {
                var protocol = run.Route.Protocol;
                var model = run.Model;
                var reply = assembler;
                execution.StopProvider = ct => researchApi.StopSciSpaceAsync(protocol, model, reply, ct);
            }
            for (var i = decisions.Count - 1; i >= 0; i--) assembler.PrependDecision(decisions[i]);
            if (answer is not null) RememberAnswer(answer);
            conversation.Updated = sentAt;
            if (Selected()) RenderStream(execution);
            if (run.Hosted is null) Progress(Responding);
            RefreshRunHistory();
            try { await library.SaveAsync(conversation, _lifetime.Token); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Notice(Problem(e)); }
            token.Token.ThrowIfCancellationRequested();
            var toolChoice = ChatRoutes.SupportsToolChoice(run.Route.Target) ? choice : ChatToolChoice.Automatic;
            var localContext = new LocalToolContext(_models, _state, profile, conversation.Id, library)
                { AllowHistoryDeletion = true, IsConversationRunning = id => _runs.Find(id) is not null, ReadVideo = WindowsVideoRead.ReadAsync };
            if (run.Route is { Target: ChatTarget.Gateway, Protocol: ChatProtocol.ApiChat } && toolChoice != ChatToolChoice.None
                && mcp?.Tools.Any(tool => tool.RequiresGatewayApproval) == true)
            {
                var native = new Tools.WindowsToolHost(DispatcherQueue, WinRT.Interop.WindowNative.GetWindowHandle(this),
                    () => !_closed && !token.IsCancellationRequested && _runs.Find(conversation.Id) == execution && _edition.Profile == profile);
                localContext = localContext with { RunWindowsTool = native.CallAsync };
            }
            if (run.Route.Target == ChatTarget.Direct)
            {
                await foreach (var _ in Direct!.StreamChatAsync(run.Route.Protocol, run.Model, conversation, token.Token, context,
                    assembler, run.Instructions, toolChoice, run.ProviderSettings, QueueRender, reasoning: reasoning, approveTool: ReviewToolAsync,
                    modelContext: mcp, toolContext: localContext, toolOutput: toolOutput, onLocalToolActivity: OnLocalToolActivity,
                    skills: skills, toolPolicy: policy, preparedFiles: preparedFiles)) { }
            }
            else
            {
                await foreach (var _ in ChatApi(run.Route.Target)!.StreamChatAsync(run.Route.Protocol, run.Model, conversation, token.Token, context,
                    assembler, run.Instructions, toolChoice, tools, localContext, toolOutput, QueueRender,
                    run.InlineAgent, run.ProviderSettings, run.Hosted, OnModelSelected, OnLocalToolActivity, reasoning: reasoning, approveTool: ReviewToolAsync,
                    skills: skills, modelContext: mcp, toolPolicy: policy, hostedPlugins: plugins.Hosted,
                    preparedFiles: preparedFiles, serverFileRead: serverFileRead,
                    elicitProvider: ElicitProviderAsync, onRetryWait: status =>
                    {
                        if (!_closed && !token.IsCancellationRequested) Progress(status switch
                        {
                            System.Net.HttpStatusCode.TooManyRequests => L.Text("ChatRateLimitRetry"),
                            System.Net.HttpStatusCode.ServiceUnavailable => L.Text("ChatServiceBusyRetry"),
                            _ => Responding
                        });
                    })) { }
            }
            completed = true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested && !_closed) { Notice(L.Text("ReplyStopped")); }
        catch (ChatAttachmentLimitFailure failure) when (!_closed) { Notice(AttachmentLimitText(failure).ToString()); }
        catch (Exception e) when (!_closed) { Notice(Problem(e)); }
        catch (Exception) when (_closed) { }
        finally
        {
            if (committed && run?.Hosted is { } hosted && answer is null && !token.IsCancellationRequested)
                assembler?.PrependDecision(ChatDecisions.Activity(DecisionKind.Model, hosted.Request, null));
            var message = committed ? assembler?.Snapshot(completed) : null;
            if (completed && !token.IsCancellationRequested && voiceRun is not null && message is not null)
                replyToSpeak = PortableConversations.Text(message);
            if (Selected() && execution.Reply is not null) RenderStream(execution);
            execution.Reply = null;
            var saved = false;
            if (committed)
            {
                if (answer is null && firstTurn) conversation.RememberChatCandidates(modelIds, agentKeys);
                if (message is { Parts.Count: > 0 }) conversation.Messages.Add(message);
                conversation.Updated = DateTimeOffset.UtcNow;
                try { await library.SaveAsync(conversation, _lifetime.Token); saved = true; }
                catch (OperationCanceledException) when (_closed) { }
                catch (Exception e)
                { Notice(e is ContentStorageFailure ? e.Message : L.Text("WindowsCouldNotSaveThisConversation")); }
            }
            var selected = Selected();
            if (!selected && execution.Notice is { Length: > 0 } notice) _runNotices[conversation.Id] = notice;
            _runs.Finish(execution);
            if (selected)
            {
                var following = IsFollowingTranscript();
                var output = _liveOutput;
                _liveOutput = null;
                _displayedRounds.Clear();
                _liveComposerReply = null;
                _prompt.IsReadOnly = false;
                SetChatProgress(null);
                if (committed && message is not { Parts.Count: > 0 })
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
                    else if (completed) SetStatus(L.Text("TheServiceFinishedWithoutAReply"));
                }
                else if (output is not null && message is { Parts.Count: > 0 }) UpdateReply(output, message, live: false, foldTrailing: true);
                if (following) FollowTranscript();
            }
            if (!_closed)
            {
                _refreshImagePage?.Invoke();
                // Clear the indicator immediately, even when a cloud refresh takes time.
                if (committed && saved) _storedHistory = [conversation, .. (_storedHistory ?? []).Where(item => item.Id != conversation.Id)];
                RefreshRunHistory();
                RefreshHistory();
                if (committed) _refreshFilesPage?.Invoke(saved);
                RefreshChatControls();
                _refreshSettingsConnectionActions?.Invoke();
                if (saved && firstTurn && answer is not null && conversation.Target != ChatTarget.Agents) QueueConversationName(profile, conversation);
            }
        }

        if (voiceRun is not null && CurrentRealtime(voiceRun) && !string.IsNullOrWhiteSpace(replyToSpeak))
            await PlayVoiceReplyAsync(voiceRun, run?.Definition ?? (_agentMode ? SelectedAgentDefinition : ResolveAppAgent(AppAgentRole.Chat)?.Definition), replyToSpeak);

        void RememberAnswer(CatalogItem model)
        {
            // The routing winner belongs to the reply, not to the composer selection.
            if (Selected() && !selection.AgentMode) _modelCandidates ??= modelIds;
            conversation.SetChatSelection(run!.Route, run.AgentKey, model.Id, modelIds, agentKeys, run.OriginalProtocol, selection.RequestedRoute is null);
        }

        bool Selected() => !_closed && execution == CurrentRun;

        void Notice(string text)
        {
            execution.Notice = text;
            if (Selected()) SetStatus(text);
        }

        void Progress(string text)
        {
            execution.Progress = text;
            if (Selected()) SetChatProgress(text);
        }

        void OnModelSelected(CatalogItem selected)
        {
            answer = execution.Answer = selected;
            RememberAnswer(selected);
            assembler!.PrependDecision(ChatDecisions.Activity(DecisionKind.Model, run!.Hosted!.Request, selected.Id));
            Progress(Responding);
            if (!Selected() || _liveOutput is not { } output) return;
            output.Model = selected.Id;
            output.Provider = ReplyIdentity.ProviderId(run.Route.Target, selected);
            output.ProviderLogo = null;
            UpdateReplyHeader(output);
        }

        void OnLocalToolActivity(bool active)
        {
            runningLocalTool = active;
            Progress(active ? RunningTool : Responding);
        }

        async Task<bool> ReviewToolAsync(ChatToolApproval request, CancellationToken ct)
        {
            Progress("Waiting for tool approval…");
            try { return await execution.RequestInputAsync(token => ShowToolApprovalAsync(request, token), ct); }
            finally { Progress(Responding); }
        }

        async Task<ProviderInputAnswer> ElicitProviderAsync(ProviderInputForm request, CancellationToken ct)
        {
            Progress("Waiting for provider input…");
            try { return await execution.RequestInputAsync(token => ShowProviderInputAsync(request, token), ct); }
            finally { Progress(Responding); }
        }

        void QueueRender()
        {
            // Coalesce frames already available in this dispatch, including reasoning and tool-only frames.
            if (!renderQueued) renderQueued = _chat.DispatcherQueue.TryEnqueue(RenderPendingReply);
        }

        void RenderPendingReply()
        {
            renderQueued = false;
            if (_closed || execution.Reply is null) return;
            if (!execution.WaitingForInput && (run?.Hosted is null || answer is not null))
                Progress(runningLocalTool || execution.Reply.IsCallingTool ? RunningTool : Responding);
            if (Selected()) RenderStream(execution);
        }
    }

    // Only the attached transcript owns WinUI controls. Rebind directly from
    // the accumulator and the completed native tool rounds, never by replay.
    private readonly Dictionary<string, string> _runNotices = new();
    private ReplyView? _liveOutput;
    private int _displayedMessages;
    private readonly List<(UIMessage Message, List<UIMessagePart> Parts, ReplyView View)> _displayedRounds = [];

    private void RenderStream(ConversationRun execution)
    {
        if (execution != CurrentRun || execution.Reply is not { } assembler) return;
        var following = IsFollowingTranscript();
        var conversation = execution.Conversation;
        var answer = execution.Answer;
        var provider = answer is null ? null : ReplyIdentity.ProviderId(conversation.Target, answer);
        if (_liveOutput is null)
        {
            _mcpContextReply = (conversation, execution.Context, assembler);
            _displayedMessages = conversation.Messages.Count;
            _liveOutput = AppendReply(conversation.Target, answer?.Id, provider, _displayedRounds.LastOrDefault().View);
            SetMessageTime(_liveOutput.Timestamp, conversation.Updated);
        }
        for (var i = 0; i < _displayedRounds.Count; i++)
        {
            var (round, parts, view) = _displayedRounds[i];
            if (ReferenceEquals(parts, round.Parts)) continue;
            _displayedRounds[i] = (round, round.Parts, view);
            UpdateReply(view, round, live: false, foldTrailing: false);
            _savedComposerUsage = default;
            _summarizedChatMessages = 0;
        }
        while (_displayedMessages < conversation.Messages.Count)
        {
            var round = conversation.Messages[_displayedMessages++];
            UpdateReply(_liveOutput, round, live: false, foldTrailing: false);
            _displayedRounds.Add((round, round.Parts, _liveOutput));
            _liveOutput = AppendReply(conversation.Target, answer?.Id, provider, _liveOutput);
        }
        _liveComposerReply = assembler.Snapshot(completed: false);
        UpdateReply(_liveOutput, _liveComposerReply, live: true, foldTrailing: false);
        RefreshComposerUsage();
        if (following) FollowTranscript();
    }

    private async Task StopChatReplyAsync()
    {
        if (CurrentRun is not { } run || run.Stopping) return;
        if (run.WaitingForInput || run.StopProvider is not { } stop) { run.Cancellation.Cancel(); return; }
        run.Stopping = true;
        var current = _turn;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            var result = await stop(deadline.Token);
            if (!_closed && ReferenceEquals(current, _turn)) SetStatus(result switch
            {
                true => L.Text("ReplyStopped"),
                false => "SciSpace did not confirm cancellation.",
                null => "Wait for SciSpace to start the task before stopping it."
            });
        }
        catch (Exception) when (_closed) { }
        catch (Exception) { if (ReferenceEquals(current, _turn)) SetStatus("SciSpace may still be running."); }
        finally { run.Stopping = false; }
    }

    private bool IsFollowingTranscript() => _transcript.ScrollableHeight - _transcript.VerticalOffset < 100;
}

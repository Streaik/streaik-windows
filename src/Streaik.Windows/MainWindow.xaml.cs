using System.Text.Json;
using FluentIcons.WinUI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow : Window
{
    private sealed record Destination(string Id, string LabelKey, Icon Icon);
    private static readonly Destination[] MainPages =
    [new("images", "Images", Icon.Image), new("videos", "Videos", Icon.Video),
        new("transcriptions", "Transcriptions", Icon.Mic), new("speech", "Speech", Icon.Speaker2),
        new("agents", "Agents", Icon.Bot),
        new("skills", "Skills", SkillsIcon), new("mcp", "ModelContext", ModelContextIcon)];
    private static readonly Destination[] MorePages =
    [new("models", "Models", Icon.Box), new("providers", "Providers", Icon.Building), new("files", "Files", Icon.Folder), new("plugins", "Plugins", Icon.PlugConnected), new("usage", "Usage", Icon.Pulse)];

    private readonly LocalState _state;
    private readonly Preferences _preferences;
    private readonly Edition _edition;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ConversationRuns _runs = new();
    private ConversationRun? CurrentRun => _runs.Find(_conversation.Id);
    private CancellationTokenSource? _turn => CurrentRun?.Cancellation;
    private bool _connecting;
    private bool _closed;
    private string _page = "chat";
    private string _status = "";
    private IReadOnlyList<CatalogItem> _models = [];
    private IReadOnlyList<CatalogItem> _agents = [];
    private bool _agentCatalogReady;
    private Conversation _conversation = new();

    public MainWindow()
    {
        var profileDirectory = App.ExecutableName == "Streaik.Windows" ? Edition.Id : Path.Combine(Edition.Id, App.ExecutableName);
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Streaik", "Windows", profileDirectory);
        _state = new(directory);
        _chatBackgroundPath = Path.Combine(directory, "chat-background");
        _mcpLibrary = new(directory);
        var unreadableSettings = false;
        try { _preferences = _state.ReadPreferences(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { _preferences = new(); unreadableSettings = true; }
        L.Use(_preferences.Language);
        InitializeComponent();
        Shell.Language = L.Language;
        MainNavigation.Localize(AutomationProperties.NameProperty, "MainNavigation");
        Account.Localize(AutomationProperties.NameProperty, "AccountMenu");
        HistorySearchButton.Localize(AutomationProperties.NameProperty, "SearchChats").Localize(ToolTipService.ToolTipProperty, "SearchChats");
        HistorySearch.Localize(AutomationProperties.NameProperty, "SearchChats").Localize(TextBox.PlaceholderTextProperty, "SearchChats");
        Title = HistoryTitle.Text = App.DisplayName;
        if (unreadableSettings) SetStatus(L.Ref("ReadLocalSettingsFailed"));
        _preferences.PinnedPages ??= [];
        if (!Enum.IsDefined(_preferences.GatewayProtocol)) _preferences.GatewayProtocol = ChatProtocol.ApiChat;
        if (_preferences.DirectProtocol is not (ChatProtocol.Responses or ChatProtocol.Messages or ChatProtocol.ChatCompletions)) _preferences.DirectProtocol = null;
        if (!Enum.IsDefined(_preferences.AgentProtocol)) _preferences.AgentProtocol = ChatProtocol.ApiChat;
        _edition = new(directory, _preferences);
        LoadImagePreferences();
        ResetSpeechForProfile();
        ResetTranscriptionsForProfile();
        LoadAgentCatalog();
        LoadAgentChoices();
        ApplyTheme();
        RenderRail();
        BuildChat();
        ShowPage("chat");
        Layout.IsPaneOpen = _preferences.ShowHistory;
        Shell.SizeChanged += (_, args) => Layout.DisplayMode = args.NewSize.Width < 790 ? SplitViewDisplayMode.Overlay : SplitViewDisplayMode.Inline;
        Shell.Loaded += OnLoaded;
        Closed += (_, _) =>
        {
            _closed = true;
            _scheduleTimer?.Stop();
            _stopModelSpeechPreview?.Invoke();
            LeaveSpeechPage();
            LeaveTranscriptionsPage();
            _messageTimeTimer.Stop();
            _lifetime.Cancel();
            _contentLifetime?.Dispose();
            _contentMedia?.Dispose();
            _leaveMcpPage?.Invoke();
            _leaveFilesPage?.Invoke();
            _leaveUsagePage?.Invoke();
            _mcpHttp.Dispose();
            _videoSession?.Lifetime.Dispose();
            _edition.Dispose();
        };
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Shell.Loaded -= OnLoaded;
        await ConnectAsync();
    }

    private async Task ConnectAsync(Func<CancellationToken, Task>? action = null)
    {
        if (_closed || !CanChangeConnection || _changingHistory || _savingRealtime != 0) return;
        _stopModelSpeechPreview?.Invoke();
        CancelComposerDictation();
        _connecting = true;
        _cancelAgentImport?.Invoke();
        _refreshMcpPage?.Invoke();
        _refreshSkillsConnection?.Invoke();
        _refreshPluginsPage?.Invoke();
        _refreshImagePage?.Invoke();
        _refreshVideoPage?.Invoke();
        _refreshSpeechPage?.Invoke();
        _refreshTranscriptionPage?.Invoke();
        CancelAppAgentRequests();
        _agentCatalogReady = false;
        ClearChatAgentDetails();
        RefreshChatControls();
        var previousProfile = _edition.Profile;
        var previousContent = AvailableContent;
        SetStatus(L.Ref("Connecting"));
        _refreshSettingsConnectionActions?.Invoke();
        _models = _agents = _directModels = [];
        _refreshProviderAvailability?.Invoke();
        _refreshProviderDetails?.Invoke();
        // Discovery doesn't depend on starting or successfully connecting to Gateway/Agents.
        var directTask = LoadDirectAsync();
        try
        {
            string? runtimeError = null;
            try { await (action is null ? _edition.StartAsync(_lifetime.Token) : action(_lifetime.Token)); }
            catch (Exception error) when (action is null && !_closed) { runtimeError = Problem(error); }
            if (_closed) return;
            await Task.WhenAll(LoadCatalogAsync(_edition.Gateway, items => _models = items), LoadCatalogAsync(_edition.AgentDirectory, items =>
            {
                _agents = items;
                _agentCatalogReady = true;
            }));
#if STREAIK_BYOK
            var directError = await directTask;
            if (!_edition.KeyProviders.Any()) SetStatus(L.Ref("AddAProviderKeyInSettingsAPIKeysToStartChatting"));
            else if (ActiveChatRoute?.Target == ChatTarget.Direct && _directModels.Count == 0)
            {
                if (directError is not null) SetStatus(directError);
                else SetStatus(L.Ref("NoDirectModelsFoundForTheConfiguredProviderKeys"));
            }
            else if (runtimeError is not null) SetStatus(runtimeError);
            else if (_edition.Gateway is not null && _models.Count == 0) SetStatus(L.Ref("TheGatewayReturnedNoModelsCheckYourProviderKeys"));
            else if (_edition.OffersGateway && _edition.SelectedRoute(ChatTarget.Gateway) == InferenceRoute.None && Direct is null)
                SetStatus(L.Ref("ChooseAGatewaySourceFromTheRouteMenu"));
            else SetStatus("");
#else
            if (runtimeError is not null) SetStatus(runtimeError);
            else if (_edition.Profile is null) SetStatus(L.Ref("SignInWithMicrosoftToStartChatting"));
            else if (_models.Count == 0) SetStatus(L.Ref("TheRemoteGatewayReturnedNoModels"));
            else SetStatus("");
#endif
        }
        catch (Exception error) when (!_closed) { SetStatus(Problem(error)); }
        catch (Exception) when (_closed) { }
        finally
        {
            await directTask;
            _initialConnectionPending = false;
            _connecting = false;
            if (!_closed)
            {
                if (previousProfile != _edition.Profile || !ReferenceEquals(previousContent, AvailableContent)
                    || (_conversationLibrary is null && _edition.Profile is not null))
                {
                    ResetContentSession();
                    _mcpSelections.Clear();
                    LoadChatProviderSettings(null);
                    LoadAgentChoices();
                    SetHistoryTransferStatus("");
                    RestoreChatMode(new());
                    ResetConversation();
                    ResetImagesForProfile();
                    ResetSpeechForProfile();
                    ResetTranscriptionsForProfile();
                }
                SyncVideoSession();
                LoadChatAgentDetails();
                RenderAccount();
                RefreshHistory();
                if (_page == "mcp") _refreshMcpPage?.Invoke();
                if (_page == "chat") RefreshChatControls();
                else if (_page == "skills") _refreshSkillsConnection?.Invoke();
                else if (_page == "plugins") _refreshPluginsPage?.Invoke();
                else if (_page == "providers") _refreshProviderAvailability?.Invoke();
                else ShowPage(_page);
                _refreshProviderDetails?.Invoke();
                QueueWelcome();
                _refreshSettingsConnectionActions?.Invoke();
            }
        }

        async Task LoadCatalogAsync(StreaikApi? api, Action<IReadOnlyList<CatalogItem>> update)
        {
            if (api is not null) update(await api.CatalogAsync(_lifetime.Token));
        }

        async Task<string?> LoadDirectAsync()
        {
#if STREAIK_BYOK
            try { if (Direct is { } direct) _directModels = await direct.CatalogAsync(_edition.KeyProviders, _lifetime.Token); }
            catch (Exception error) when (error is ClientFailure or HttpRequestException or IOException or UnauthorizedAccessException or JsonException or OperationCanceledException)
            { return Problem(error); }
#else
            await Task.CompletedTask;
#endif
            return null;
        }
    }

    private void RenderRail()
    {
        Rail.Children.Clear();
        Rail.Children.Add(IconButton(L.Ref("ToggleChatHistory"), Icon.PanelLeft, (_, _) =>
        {
            var open = !Layout.IsPaneOpen;
            Layout.IsPaneOpen = open;
            _preferences.ShowHistory = open;
            SavePreferences();
        }));
        Rail.Children.Add(IconButton(L.Ref("NewChat"), Icon.Compose, (_, _) =>
        {
            if (_connecting || _changingHistory) return;
            ResetConversation();
            ShowPage("chat");
            _prompt.Focus(FocusState.Programmatic);
        }));
        foreach (var page in MainPages) Rail.Children.Add(PageButton(page));

        var more = IconButton(L.Ref("MorePages"), Icon.MoreHorizontal);
        var menu = new MenuFlyout();
        foreach (var page in MorePages)
        {
            var group = new MenuFlyoutSubItem { Icon = FluentIconOf(page.Icon) }.Localize(MenuFlyoutSubItem.TextProperty, page.LabelKey);
            group.Items.Add(MenuItem(L.Ref("Open"), () => ShowPage(page.Id)));
            var isPinned = _preferences.PinnedPages.Contains(page.Id);
            group.Items.Add(MenuItem(L.Ref(isPinned ? "Unpin" : "Pin"), () =>
            {
                if (!_preferences.PinnedPages.Add(page.Id)) _preferences.PinnedPages.Remove(page.Id);
                SavePreferences();
                RenderRail();
            }));
            menu.Items.Add(group);
        }
        more.Flyout = menu;
        Rail.Children.Add(more);
        foreach (var page in MorePages.Where(p => _preferences.PinnedPages.Contains(p.Id))) Rail.Children.Add(PageButton(page));
        RenderAccount();
    }

    private Button PageButton(Destination page)
    {
        var button = IconButton(L.Ref(page.LabelKey), page.Icon, (_, _) => ShowPage(page.Id));
        if (page.Id == _page)
        {
            button.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
            button.Localize(AutomationProperties.ItemStatusProperty, "CurrentPage");
        }
        return button;
    }

    private void RenderAccount()
    {
        Account.Content = FluentIconOf(Icon.Person);
        ToolTipService.SetToolTip(Account, _edition.AccountLabel);
        var menu = new MenuFlyout();
        menu.Opening += (_, _) =>
        {
            menu.Items.Clear();
            var settings = new MenuFlyoutItem {  Icon = FluentIconOf(Icon.Settings) }.Localize(MenuFlyoutItem.TextProperty, "Settings");
            settings.Click += async (_, _) => await ShowUserSettingsAsync();
            menu.Items.Add(settings);
            if (ProviderMenu() is { } providers) menu.Items.Add(providers);
            else if (_page is "models" or "transcriptions" or "speech")
                menu.Items.Add(MenuItem(L.Ref("Providers"), () => ShowPage("providers")));
            if (RouteMenu() is { } routes) menu.Items.Add(routes);
#if !STREAIK_BYOK
            var sign = new MenuFlyoutItem { Text = _edition.Profile is null ? L.Text("SignInWithMicrosoft") : L.Text("LogOut"), IsEnabled = CanChangeConnection };
            sign.Click += async (_, _) => await ConnectAsync(_edition.Profile is null ? _edition.SignInAsync : _ => _edition.SignOutAsync());
            menu.Items.Add(sign);
#endif
        };
        Account.Flyout = menu;
    }

    private MenuFlyoutSubItem? RouteMenu()
    {
        var menu = new MenuFlyoutSubItem {  IsEnabled = _turn is null && !_connecting }.Localize(MenuFlyoutSubItem.TextProperty, "Route");
        if (_page == "chat")
        {
            menu.IsEnabled = CanChangeConnection;
            if (_edition.OffersGateway) AddServiceGroup(ChatTarget.Gateway);
            if (_agentMode && _edition.OffersAgents) AddServiceGroup(ChatTarget.Agents);
            if (Direct is not null) AddRouteGroup(ChatTarget.Direct, _agentMode
                ? DirectRoutesForAgent(SelectedAgentDefinition, useCatalogTypes: LocalChatAgent is not null) : DirectRoutesForModels());
            if (_edition.Gateway is not null && (ActiveChatRoute?.Target == ChatTarget.Gateway || _agentMode && ActiveChatRoute?.Target != ChatTarget.Direct))
                AddDecisions();
        }
        else if (_page is "images" or "speech" or "transcriptions")
        {
            if (!_edition.OffersGateway) return null;
            menu.IsEnabled = CanChangeConnection;
#if STREAIK_BUNDLED
            var group = new MenuFlyoutSubItem().Localize(MenuFlyoutSubItem.TextProperty, "Gateway");
            foreach (var source in ServiceRoutes(ChatTarget.Gateway).Where(_edition.Routes.Has))
            {
                var branch = new MenuFlyoutSubItem { Text = SourceLabel(source), IsEnabled = _edition.RouteApi(source) is not null };
                AddMediaRoutes(branch, source);
                group.Items.Add(branch);
            }
            menu.Items.Add(group);
#else
            AddMediaRoutes(menu, _edition.SelectedRoute(ChatTarget.Gateway));
#endif
            if (_page != "transcriptions" && _edition.Gateway is not null) AddDecisions();
        }
        else return null;
        return menu.Items.Count > 0 ? menu : null;

        void AddMediaRoutes(MenuFlyoutSubItem parent, InferenceRoute source)
        {
            if (_page == "speech")
                foreach (var route in new[] { SpeechRoute.Automatic, SpeechRoute.ApiSpeech, SpeechRoute.ApiStream, SpeechRoute.AudioSpeech, SpeechRoute.WebSocket })
                    AddMediaRoute(SpeechRouteLabel(route), "Speech route", route == _speechSettings.Route, () => SelectSpeechRoute(route));
            else if (_page == "transcriptions")
                foreach (var route in Enum.GetValues<TranscriptionRoute>())
                    AddMediaRoute("/" + route.Path(), "Transcription route", route == _transcriptionSettings.Route, () => SelectTranscriptionRoute(route));
            else
                foreach (var route in Enum.GetValues<ImageRoute>())
                    AddMediaRoute("/" + route.Path(), "Image route", route == _imagePreferences.Route, () => SelectImageRoute(route));

            void AddMediaRoute(string label, string group, bool selected, Action select)
            {
                var item = new RadioMenuFlyoutItem { Text = label, GroupName = group,
                    IsChecked = source == _edition.SelectedRoute(ChatTarget.Gateway) && selected,
                    IsEnabled = _edition.RouteApi(source) is not null };
                item.Click += async (_, _) =>
                {
                    if (!CanChangeConnection || _edition.RouteApi(source) is null) return;
                    if (SelectSource(ChatTarget.Gateway, source)) await ConnectAsync(_ => Task.CompletedTask);
                    select();
                };
                parent.Items.Add(item);
            }
        }

        void AddServiceGroup(ChatTarget target)
        {
#if STREAIK_BUNDLED
            var group = new MenuFlyoutSubItem { Text = target.ToString() };
            foreach (var source in ServiceRoutes(target).Where(_edition.Routes.Has))
                AddRouteGroup(target, source: source, parent: group);
            group.IsEnabled = group.Items.OfType<MenuFlyoutSubItem>().Any(item => item.IsEnabled);
            menu.Items.Add(group);
#else
            AddRouteGroup(target, source: _edition.SelectedRoute(target));
#endif
        }

        void AddDecisions()
        {
            var decisions = new MenuFlyoutSubItem().Localize(MenuFlyoutSubItem.TextProperty, "Decisions");
            foreach (var endpoint in new[] { DecisionEndpoint.Off, DecisionEndpoint.V1, DecisionEndpoint.Api })
            {
                var item = new RadioMenuFlyoutItem { Text = endpoint == DecisionEndpoint.Off ? L.Text("Off") : endpoint.Path(),
                    GroupName = "Decisions endpoint", IsChecked = _preferences.DecisionEndpoint == endpoint };
                item.Click += (_, _) =>
                {
                    if (!CanChangeConnection) return;
                    _preferences.DecisionEndpoint = endpoint;
                    SavePreferences();
                    RefreshChatControls();
                    _refreshImagePage?.Invoke();
                    _refreshVideoPage?.Invoke();
                    _refreshSpeechPage?.Invoke();
                };
                decisions.Items.Add(item);
            }
            menu.Items.Add(decisions);
        }

        void AddRouteGroup(ChatTarget target, ChatProtocol[]? available = null, InferenceRoute source = InferenceRoute.None, MenuFlyoutSubItem? parent = null)
        {
            var routes = available ?? Enum.GetValues<ChatProtocol>();
            var current = target == ChatTarget.Direct || source == _edition.SelectedRoute(target);
            var usable = target == ChatTarget.Direct ? Direct is not null : _edition.RouteApi(source) is not null;
            if (target == ChatTarget.Agents && current) usable &= CanUseHostedRoute;
            var group = new MenuFlyoutSubItem { Text = parent is null ? target.ToString() : SourceLabel(source), IsEnabled = usable && routes.Length > 0 };
            foreach (var route in routes)
            {
                var item = new RadioMenuFlyoutItem
                {
                    Text = "/" + route.Path(), GroupName = "Chat route",
                    IsChecked = current && ActiveChatRoute == new AgentChatRoute(target, route)
                };
                item.Click += async (_, _) =>
                {
                    if (!CanChangeConnection) return;
                    if (!current && _edition.RouteApi(source) is null) return;
                    if (!current && SelectSource(target, source) && target == ChatTarget.Gateway)
                    {
                        if (_agentMode) _requestedAgentRoute = new(target, route);
                        await ConnectAsync(_ => Task.CompletedTask);
                    }
                    SelectRoute(target, route);
                };
                group.Items.Add(item);
            }
            (parent ?? menu).Items.Add(group);
        }
    }

    private static InferenceRoute[] ServiceRoutes(ChatTarget target) => target == ChatTarget.Agents
        ? [InferenceRoute.LocalAgents, InferenceRoute.CloudAgents] : [InferenceRoute.LocalGateway, InferenceRoute.CloudGateway];

    private static string SourceLabel(InferenceRoute route) => route is InferenceRoute.LocalGateway or InferenceRoute.LocalAgents ? "Local" : "Cloud";

    private bool SelectSource(ChatTarget target, InferenceRoute source)
    {
        if (source == InferenceRoute.None || source == _edition.SelectedRoute(target) || !_edition.Routes.Has(source)) return false;
        if (target == ChatTarget.Agents) _preferences.PreferCloudAgents = source == InferenceRoute.CloudAgents;
        else _preferences.PreferCloudGateway = source == InferenceRoute.CloudGateway;
        SavePreferences();
        ResetWelcome();
        return true;
    }

    private bool CanNavigateChat => !_connecting && !_generating && _speechRun is null && _transcriptionRun is null && !_pickingTranscriptionFiles;
    private bool CanEditChat => CanNavigateChat && _turn is null;
    private bool CanChangeConnection => CanNavigateChat && !_runs.Active.Any();

    private void SelectRoute(ChatTarget target, ChatProtocol route)
    {
        if (!CanChangeConnection || !CanChatOn(target) || target == ChatTarget.Agents && !CanUseHostedRoute) return;
        if (target == ChatTarget.Direct && !(_agentMode
            ? DirectRoutesForAgent(SelectedAgentDefinition, useCatalogTypes: LocalChatAgent is not null) : DirectRoutesForModels()).Contains(route)) return;
        if (_agentMode) _requestedAgentRoute = new(target, route);
        else
        {
            _restoredModelRoute = new(target, route);
            _preferences.DirectProtocol = target == ChatTarget.Direct ? route : null;
            if (target == ChatTarget.Gateway) _preferences.GatewayProtocol = route;
            SavePreferences();
            ResetWelcome();
            QueueWelcome();
        }
        RefreshChatControls();
    }

    private void ShowPage(string page)
    {
        _stopModelSpeechPreview?.Invoke();
        if (page != "chat") StopRealtimeChat(refresh: false);
        CancelComposerDictation();
        if (_page == "speech") LeaveSpeechPage();
        if (_page == "transcriptions") LeaveTranscriptionsPage();
        if (page != _page)
        {
            if (_page == "images") _imageRun?.Cancel();
            _page = page;
            RenderRail();
        }
        _refreshImagePage = _refreshImageReferences = null;
        _refreshVideoPage = _refreshVideoReferences = null;
        _cancelAgentImport?.Invoke();
        _cancelAgentImport = null;
        _leaveSkillsPage?.Invoke();
        _leaveSkillsPage = _refreshSkillsConnection = null;
        _leavePluginsPage?.Invoke();
        _leavePluginsPage = _refreshPluginsPage = null;
        _leaveMcpPage?.Invoke();
        _leaveMcpPage = _refreshMcpPage = null;
        _leaveFilesPage?.Invoke();
        _leaveFilesPage = null;
        _leaveUsagePage?.Invoke();
        _leaveUsagePage = null;
        _refreshFilesPage = null;
        _refreshProviderAvailability = null;
        PageHost.Children.Clear();
        PageHost.Children.Add(page == "chat" ? _chat : BuildPage(page));
        foreach (var run in _runs.Active) run.Attach(page == "chat" && run == CurrentRun && _settingsDialog is null);
        if (page == "chat") { RefreshChatControls(); QueueWelcome(); }
    }

    private void ToggleSearch(object sender, RoutedEventArgs e)
    {
        var visible = HistorySearch.Visibility == Visibility.Visible;
        HistorySearch.Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
        if (visible) { HistorySearch.Text = ""; HistorySearchButton.Focus(FocusState.Programmatic); }
        else HistorySearch.Focus(FocusState.Programmatic);
    }

    private void HistorySearchChanged(object sender, TextChangedEventArgs e)
    {
        if (_edition is null) return;
        if (_centralContent is not null) RefreshRunHistory();
        else RefreshHistory();
    }

    private void HistoryClosed(SplitView sender, object args)
    {
        if (_preferences?.ShowHistory != true) return;
        _preferences.ShowHistory = false;
        SavePreferences();
    }

    private async void RefreshHistory()
    {
        _historyRequest?.Cancel();
        if (_storedHistory is null) HistoryItems.Children.Clear();
        if (_conversationLibrary is not { } library)
        {
            HistoryItems.Children.Clear();
            HistoryItems.Children.Add(BodyText(L.Ref("SignInToSeeYourChatHistory")));
            return;
        }
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _historyRequest = request;
        try
        {
            var entries = await library.ListAsync(request.Token);
            if (!Current()) return;
            _storedHistory = entries;
            RenderHistory(library, entries);
            CheckSchedules();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested || !Current()) { }
        catch (Exception error) { if (Current()) HistoryItems.Children.Add(BodyText(error is ContentStorageFailure ? error.Message : Problem(error))); }
        finally { if (ReferenceEquals(_historyRequest, request)) _historyRequest = null; }

        bool Current() => !_closed && !request.IsCancellationRequested && ReferenceEquals(library, _conversationLibrary);
    }

    private void RefreshRunHistory()
    {
        if (!_closed && _conversationLibrary is { } library) RenderHistory(library, _storedHistory ?? []);
    }

    private void RenderHistory(ConversationLibrary library, IReadOnlyList<Conversation> history)
    {
        HistoryItems.Children.Clear();
        var entries = _runs.Active.Select(run => run.Conversation).Concat(history).DistinctBy(entry => entry.Id)
            .Where(entry => ConversationLibrary.Matches(entry, HistorySearch.Text))
            .OrderByDescending(entry => entry.Pinned).ThenByDescending(entry => entry.Updated).ToArray();
        if (entries.Length == 0) HistoryItems.Children.Add(BodyText(L.Ref("NoConversationsFound")));
        foreach (var group in entries.GroupBy(c => c.Pinned))
        {
            HistoryItems.Children.Add(new TextBlock { Margin = new(4, 8, 0, 0) }.Localize(TextBlock.TextProperty, group.Key ? "Pinned" : "Recent"));
            foreach (var entry in group)
            {
                var text = new TextBlock { Text = entry.Title, TextTrimming = TextTrimming.CharacterEllipsis };
                var row = new Button { HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
                    Style = (Style)Application.Current.Resources["SubtleButtonStyle"] };
                var running = _runs.Find(entry.Id);
                if (running is not null || ConversationSchedule.Parse(entry.Schedule) is not null)
                {
                    var content = new Grid { ColumnSpacing = 6 };
                    content.ColumnDefinitions.Add(new());
                    content.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                    row.Content = content;
                    row.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                    content.Children.Add(text);
                    FrameworkElement indicator = running is null ? FluentIconOf(Icon.Timer)
                        : running.WaitingForInput ? FluentIconOf(Icon.Important)
                        : new ProgressRing { Width = 14, Height = 14, IsActive = true };
                    if (running is null) AutomationProperties.SetHelpText(row, L.Text("ChatScheduled"));
                    Grid.SetColumn(indicator, 1);
                    content.Children.Add(indicator);
                }
                else row.Content = text;
                ToolTipService.SetToolTip(row, entry.Title);
                row.Click += (_, _) =>
                {
                    if (!CanNavigateChat || _changingHistory || !ReferenceEquals(library, _conversationLibrary)) return;
                    CancelComposerDictation();
                    ResetWelcome();
                    _scheduleDraft = null;
                    _conversation = _runs.Find(entry.Id)?.Conversation ?? entry;
                    RestoreChatMode(_conversation);
                    ClearChatAttachments();
                    _prompt.Text = "";
                    RenderTurns();
                    ShowPage("chat");
                };
                var actions = new MenuFlyout();
                actions.Items.Add(MenuItem(entry.Pinned ? L.Text("Unpin") : L.Text("Pin"), () => ChangeHistory(library, entry, false)));
                var export = new MenuFlyoutItem().Localize(MenuFlyoutItem.TextProperty, "ExportConversation");
                export.Click += async (_, _) => await ExportConversationAsync(library, entry.Id);
                actions.Items.Add(export);
                actions.Items.Add(MenuItem(L.Ref("Deletef6fdb"), () => ChangeHistory(library, entry, true)));
                row.ContextFlyout = actions;
                HistoryItems.Children.Add(row);
            }
        }
    }

    private async void ChangeHistory(ConversationLibrary library, Conversation entry, bool delete)
    {
        if (!CanNavigateChat || _runs.Find(entry.Id) is not null || _changingHistory || library.IsCentral && (_realtimeChat is not null || _savingRealtime != 0)
            || !ReferenceEquals(library, _conversationLibrary)) return;
        _changingHistory = true;
        try
        {
            if (delete)
            {
                var dialog = new ContentDialog { XamlRoot = Shell.XamlRoot,  Content = entry.Title,
                      DefaultButton = ContentDialogButton.Close }.Localize(ContentDialog.CloseButtonTextProperty, "Cancel").Localize(ContentDialog.PrimaryButtonTextProperty, "Deletef6fdb").Localize(ContentDialog.TitleProperty, "DeleteConversation");
                if (await dialog.ShowAsync() != ContentDialogResult.Primary || !CanNavigateChat || _runs.Find(entry.Id) is not null || !ReferenceEquals(library, _conversationLibrary)) return;
                if (_nameRequests.Remove(entry.Id, out var naming)) naming.Cancel();
                await library.DeleteAsync(entry, _lifetime.Token);
                if (_closed || !ReferenceEquals(library, _conversationLibrary)) return;
                _mcpSelections.Remove(entry.Id);
                _runNotices.Remove(entry.Id);
                if (_conversation.Id == entry.Id) ResetConversation();
            }
            else
            {
                if (_conversation.Id == entry.Id && library.IsCentral)
                {
                    if (!library.SameRevision(entry, _conversation)) throw new ContentStorageFailure("This Central record has changed. Reopen it before trying again.");
                    entry = _conversation;
                }
                else if (!library.IsCentral)
                {
                    if (await library.FindAsync(entry.Id, _lifetime.Token) is not { } latest) return;
                    entry = latest;
                }
                entry.Pinned = !entry.Pinned;
                try { await library.SaveAsync(entry, _lifetime.Token); }
                catch { entry.Pinned = !entry.Pinned; throw; }
                if (_closed || !ReferenceEquals(library, _conversationLibrary)) return;
                if (_conversation.Id == entry.Id) _conversation.Pinned = entry.Pinned;
            }
            RefreshHistory();
        }
        catch (Exception e) { if (!_closed && ReferenceEquals(library, _conversationLibrary)) SetStatus(e is ContentStorageFailure ? e.Message : Problem(e)); }
        finally { _changingHistory = false; if (!_closed) _refreshSettingsConnectionActions?.Invoke(); }
    }

    private void SavePreferences()
    {
        try { _state.Save(_preferences); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { SetStatus(L.Text("SaveLocalSettingsFailed")); }
    }

    private void ApplyTheme()
    {
        Shell.RequestedTheme = _preferences.Theme switch
        {
            "Light" => ElementTheme.Light, "Dark" => ElementTheme.Dark, _ => ElementTheme.Default
        };
        if (_settingsDialog is { } dialog) dialog.RequestedTheme = Shell.RequestedTheme;
    }

    private static string Problem(Exception e) => e switch
    {
        ClientFailure failure => failure.Message,
        ContentStorageFailure failure => failure.Message,
        OperationCanceledException => "The service did not respond in time, or the operation was cancelled.",
        HttpRequestException => "Could not reach the service. Check the connection or retry from Settings.",
        System.Text.Json.JsonException => "The service returned an unexpected response.",
        _ => "The operation did not complete. Check the configuration and try again."
    };

    internal static FluentIcon FluentIconOf(Icon icon) => new() { Icon = icon, FontSize = 18 };

    internal static Button IconButton(string label, Icon icon, RoutedEventHandler? onClick = null)
    {
        var button = new Button { Content = FluentIconOf(icon), Width = 42, Height = 36, Padding = new(0), Style = (Style)Application.Current.Resources["SubtleButtonStyle"] };
        AutomationProperties.SetName(button, label);
        ToolTipService.SetToolTip(button, label);
        if (onClick is not null) button.Click += onClick;
        return button;
    }

    private static MenuFlyoutItem MenuItem(string label, Action click)
    {
        var item = new MenuFlyoutItem { Text = label };
        item.Click += (_, _) => click();
        return item;
    }

    private static TextBlock BodyText(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };
    private static TextBlock BodyText(LocalizedText text) => BodyText("").Localize(TextBlock.TextProperty, text);

    internal static Button IconButton(LocalizedText label, Icon icon, RoutedEventHandler? onClick = null) => IconButton("", icon, onClick)
        .Localize(AutomationProperties.NameProperty, label).Localize(ToolTipService.ToolTipProperty, label);

    private static MenuFlyoutItem MenuItem(LocalizedText label, Action click) => MenuItem("", click).Localize(MenuFlyoutItem.TextProperty, label);
}

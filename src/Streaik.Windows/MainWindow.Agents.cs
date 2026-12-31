using System.Text.Json;
using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using Windows.Storage;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private AppAgentCatalog _appAgentCatalog = AppAgentCatalog.Empty;
    private AppAgentCatalog _effectiveAppAgents = AppAgentCatalog.Empty;
    private AppAgentLibrary _guestAgentLibrary = AppAgentLibrary.Empty;
    private string? _agentLibraryIssue;
    private Dictionary<string, AppAgentChoice> _appAgentChoices = [];
    private string? _agentConfigIssue;
    private CancellationTokenSource? _welcomeRequest;
    private Conversation? _welcomeAttempt;
    private string? _welcomeResult;
    private bool _initialConnectionPending = true;
    private readonly Dictionary<string, CancellationTokenSource> _nameRequests = new(StringComparer.Ordinal);
    private (Conversation Chat, string Model, string Instructions)? _chatAgentSelection;
    private Action? _cancelAgentImport;

    private void LoadAgentCatalog()
    {
        try { _appAgentCatalog = App.LoadAppAgents(); }
        catch (JsonException) { _agentConfigIssue = "This app's agent configuration could not be loaded."; }
    }

    private void LoadAgentChoices()
    {
        _appAgentChoices = [];
        _agentLibraryIssue = null;
        _effectiveAppAgents = _appAgentCatalog;
        try
        {
            var library = _edition.Profile is { } id ? _state.ReadAgentLibrary(id) : _guestAgentLibrary;
            _effectiveAppAgents = library.Apply(_appAgentCatalog);
        }
        catch (Exception ex) when (ex is ClientFailure or IOException or UnauthorizedAccessException)
        { _agentLibraryIssue = L.Text("LocalAgentLibraryUnavailable"); }
        if (_edition.Profile is not { } profile) return;
        try { _appAgentChoices = _state.ReadAgentChoices(profile); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { SetStatus(L.Text("WindowsCouldNotReadTheAgentSettings")); }
    }

    private AppAgentEntry? ResolveAppAgent(string role) => _effectiveAppAgents.Resolve(role, _appAgentChoices);

    private AppAgentEntry? FindLocalAgent(string? key) => _effectiveAppAgents.Defaults.FirstOrDefault(entry => entry.Key == key);

    private CatalogItem? FindAgentModel(AppAgentEntry? agent, string role) => AppAgentCatalog.PickModel(agent,
        role == AppAgentRole.Image ? _models.Where(m => m.Type == "image") : _models.Where(ChatOptionsForGateway));

    private string? ActiveChatInstructions(CatalogItem selected)
    {
        if (_chatAgentSelection is { } active && active.Chat == _conversation && active.Model == selected.Id) return active.Instructions;
        if (_selectedModelId is not null || ResolveAppAgent(AppAgentRole.Chat) is not { } entry
            || (ModelChatRoute.Target == ChatTarget.Direct ? DirectAppAgentModel(entry, ModelChatRoute.Protocol)
                : FindAgentModel(entry, AppAgentRole.Chat))?.Id != selected.Id) return null;
        _chatAgentSelection = (_conversation, selected.Id, entry.Definition.Instructions);
        return entry.Definition.Instructions;
    }

    private void ResetWelcome()
    {
        _welcomeAttempt = null;
        _welcomeResult = null;
        if (_welcomeRequest is null) RefreshWelcomeHeader();
        else CancelPendingWelcome();
    }

    private void CancelPendingWelcome()
    {
        if (_welcomeRequest is not { } request) return;
        _welcomeRequest = null;
        request.Cancel();
        RefreshWelcomeHeader();
    }

    private void RefreshWelcomeHeader()
    {
        if (_welcomeHeader is null) return;
        var loading = _welcomeRequest is not null;
        // The catalog must be ready before we know whether the configured agent can run.
        var resolving = (_initialConnectionPending || _connecting) && !_agentMode && ResolveAppAgent(AppAgentRole.Welcome) is not null;
        var showHeading = !loading && !resolving;
        _welcome.Text = showHeading ? _welcomeResult ?? L.Text("Welcome") : "";
        _welcome.Visibility = showHeading ? Visibility.Visible : Visibility.Collapsed;
        _welcomeSkeleton.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        UpdateWelcomeHeaderVisibility();
    }

    private void UpdateWelcomeHeaderVisibility() => _welcomeHeader.Visibility =
        _conversation.Messages.Count == 0 && (_welcome.Visibility == Visibility.Visible || _welcomeSkeleton.Visibility == Visibility.Visible)
            ? Visibility.Visible : Visibility.Collapsed;

    private void CancelAppAgentRequests()
    {
        ResetWelcome();
        foreach (var request in _nameRequests.Values) request.Cancel();
        _nameRequests.Clear();
    }

    private void QueueWelcome()
    {
        var conversation = _conversation;
        if (_closed || _initialConnectionPending || _connecting || _page != "chat" || _welcomeHeader is null || _welcomeAttempt == conversation) return;
        if (conversation.Messages.Count != 0 || _turn is not null || _agentMode || _edition.Profile is not { } profile
            || PrepareAppAgentText(AppAgentRole.Welcome, ModelChatRoute, "Welcome the user to the app.") is not { } run)
        {
            RefreshWelcomeHeader();
            return;
        }
        _welcomeAttempt = conversation;
        var request = _welcomeRequest = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        RefreshWelcomeHeader();
        _ = RunAsync();

        async Task RunAsync()
        {
            try
            {
                var result = await run(request.Token);
                if (!request.IsCancellationRequested && !_closed && _welcomeRequest == request
                    && _edition.Profile == profile && _conversation == conversation && !_agentMode && conversation.Messages.Count == 0)
                    _welcomeResult = result;
            }
            finally
            {
                if (_welcomeRequest == request)
                {
                    _welcomeRequest = null;
                    if (!_closed) RefreshWelcomeHeader();
                }
                request.Dispose();
            }
        }
    }

    private void QueueConversationName(string profile, Conversation conversation)
    {
        var id = conversation.Id;
        var input = conversation.OpeningText;
        var route = new AgentChatRoute(conversation.Target, conversation.DirectProtocol ?? ChatProtocol.ApiChat);
        if (_closed || _edition.Profile != profile || conversation.Name is not null || input.Length == 0
            || PrepareAppAgentText(AppAgentRole.ConversationName, route, input) is not { } run) return;
        var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var library = _conversationLibrary;
        _nameRequests.Add(id, request);
        _ = RunAsync();

        async Task RunAsync()
        {
            try
            {
                var name = await run(request.Token);
                if (name is null || request.IsCancellationRequested || _closed || _edition.Profile != profile
                    || library is null || !ReferenceEquals(library, _conversationLibrary)
                    || await library.FindAsync(id, request.Token) is not { Name: null } latest) return;
                if (request.IsCancellationRequested || _closed || !ReferenceEquals(library, _conversationLibrary) || _runs.Find(id) is not null) return;
                if (library.IsCentral && _conversation.Id == id && _conversation.Name is null)
                {
                    if (_turn is not null || _changingHistory || !library.SameRevision(latest, _conversation)) return;
                    latest = _conversation;
                }
                latest.Name = name;
                try { await library.SaveAsync(latest, request.Token); }
                catch { latest.Name = null; throw; }
                if (_closed || !ReferenceEquals(library, _conversationLibrary)) return;
                if (_conversation.Id == id && _conversation.Name is null) _conversation.Name = name;
                RefreshHistory();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* The built-in title remains available. */ }
            finally
            {
                if (_nameRequests.GetValueOrDefault(id) == request) _nameRequests.Remove(id);
                request.Dispose();
            }
        }
    }

    private CatalogItem? DirectAppAgentModel(AppAgentEntry entry, ChatProtocol protocol) => Direct is { } direct
        ? AppAgentCatalog.PickModel(entry, _directModels.Where(model => direct.Supports(model, protocol))) : null;

    private Func<CancellationToken, Task<string?>>? PrepareAppAgentText(string role, AgentChatRoute route, string input)
    {
        if (ResolveAppAgent(role) is not { } entry || CaptureContext(route.Target) is not { } context) return null;
        if (route.Target == ChatTarget.Direct)
            return Direct is { } direct && DirectAppAgentModel(entry, route.Protocol) is { } model
                ? token => AppAgentText.RunDirectAsync(role, entry, direct, route.Protocol, model, context, input, token) : null;
        return route.Target == ChatTarget.Gateway && _edition.Gateway is { } api && FindAgentModel(entry, role) is { } gatewayModel
            ? token => AppAgentText.RunAsync(role, entry, api, gatewayModel, context, input, token) : null;
    }

    private FrameworkElement BuildAgentsPage(TextBlock heading)
    {
        var page = new Grid { Padding = new(20, 16, 20, 12), RowSpacing = 12 };
        page.RowDefinitions.Add(new() { Height = GridLength.Auto });
        page.RowDefinitions.Add(new() { Height = GridLength.Auto });
        page.RowDefinitions.Add(new() { Height = GridLength.Auto });
        page.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        var search = new TextBox().Localize(TextBox.PlaceholderTextProperty, "AgentSearchPlaceholder");
        search.Localize(AutomationProperties.NameProperty, "SearchAgents");
        var owners = new OverviewMultiFilter("Owner", "AllOwners");
        var tags = new OverviewMultiFilter("Tags", "AllTags");
        var download = CatalogDownload("agents.zip", () => _effectiveAppAgents.Defaults, CatalogExport.AgentsAsync);
        var filters = OverviewFilters(search, download, owners.Field, tags.Field);
        var header = new Grid { ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        heading.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(heading);
        var add = IconButton(L.Ref("AddAgent"), Icon.Add);
        add.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        var menu = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };
        var create = new MenuFlyoutItem { Icon = FluentIconOf(Icon.Add) }.Localize(MenuFlyoutItem.TextProperty, "New");
        var import = new MenuFlyoutItem { Icon = new SymbolIcon(Symbol.OpenFile) }.Localize(MenuFlyoutItem.TextProperty, "Import");
        menu.Items.Add(create);
        menu.Items.Add(import);
        add.Flyout = menu;
        Grid.SetColumn(add, 1);
        header.Children.Add(add);
        var panel = new StackPanel { Spacing = 12 };
        var importStatus = BodyText("");
        AutomationProperties.SetLiveSetting(importStatus, AutomationLiveSetting.Polite);
        SetStatusText(importStatus, null);
        panel.Children.Add(importStatus);
        var libraryStatus = BodyText(_agentLibraryIssue ?? "");
        AutomationProperties.SetLiveSetting(libraryStatus, AutomationLiveSetting.Polite);
        panel.Children.Add(libraryStatus);
        var configStatus = BodyText(_agentConfigIssue ?? "");
        panel.Children.Add(configStatus);
        var centralStatus = BodyText("");
        AutomationProperties.SetLiveSetting(centralStatus, AutomationLiveSetting.Polite);
        panel.Children.Add(centralStatus);
        var empty = BodyText("");
        AutomationProperties.SetLiveSetting(empty, AutomationLiveSetting.Polite);
        panel.Children.Add(empty);
        var grid = new Grid { RowSpacing = 12, ColumnSpacing = 12 };
        panel.Children.Add(grid);
        var modelCatalog = _models.Concat(_directModels).ToLookup(model => model.Id, StringComparer.Ordinal);
        var scroll = new ScrollViewer { Content = panel, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var tabs = FilterTabs(L.Ref("AgentSources"), new[] { ("all", "All"), ("favorites", "Favorites"), ("local", "Local"), ("central", "Central") });
        Place(page, header, 0);
        Place(page, filters, 1);
        Place(page, tabs, 2);
        Place(page, scroll, 3);
        var surface = CenterColumn(page, 1120);
        var profile = _edition.Profile;
        CancellationTokenSource? importing = null;
        var columns = 1;
        _cancelAgentImport = () => importing?.Cancel();
        WireAgentFileDrop(surface, () => CanMutate() && CanShowSettings, ImportAsync);
        panel.SizeChanged += (_, e) =>
        {
            var next = Math.Clamp((int)(e.NewSize.Width - 28) / 284, 1, 3);
            if (next != columns) { columns = next; Arrange(); }
        };
        create.Click += async (_, _) =>
        {
            if (CanMutate() && await ShowAgentDialogAsync(edit: true) && IsActive()) ShowLocalResults();
        };
        import.Click += async (_, _) => await ImportAsync(PickAgentFilesAsync);
        tabs.SelectionChanged += (_, _) => Update(resetScroll: true);
        search.TextChanged += (_, _) => Update(resetScroll: true);
        owners.Changed += () => Update(resetScroll: true);
        tags.Changed += () => Update(resetScroll: true);
        Update(resetScroll: false);
        return surface;

        bool IsActive() => !_closed && profile == _edition.Profile && PageHost.Children.Contains(surface);
        bool CanEditAgents() => CanChangeConnection && _agentLibraryIssue is null && importing is null;
        bool CanMutate() => IsActive() && CanEditAgents();

        void ShowLocalResults()
        {
            if (SelectedFilter(tabs) == "central") tabs.SelectedItem = tabs.MenuItems.OfType<NavigationViewItem>().First(item => item.Tag is "local");
            search.Text = "";
            Update(resetScroll: true);
        }

        async Task ImportAsync(Func<Task<IReadOnlyList<IStorageItem>>> select)
        {
            if (!CanMutate() || !CanShowSettings) return;
            using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            var token = request.Token;
            importing = request;
            add.IsEnabled = false;
            SetStatusText(importStatus, null);
            try
            {
                var items = await select();
                token.ThrowIfCancellationRequested();
                if (items.Count == 0) return;
                var definitions = await ReadAgentFilesAsync(items, token);
                token.ThrowIfCancellationRequested();
                if (!IsActive() || !CanChangeConnection) return;
                ChangeAgentLibrary(profile, library => library.Import(definitions));
                ShowLocalResults();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (IsAgentFileFailure(error) || error is ClientFailure or JsonException)
            {
                if (IsActive() && !token.IsCancellationRequested)
                    SetStatusText(importStatus, error is ClientFailure failure ? failure.Message : L.Text("AgentImportFailed"));
            }
            finally
            {
                importing = null;
                if (IsActive()) add.IsEnabled = CanEditAgents();
            }
        }

        void Update(bool resetScroll)
        {
            add.IsEnabled = CanEditAgents();
            download.IsEnabled = _effectiveAppAgents.Defaults.Length > 0;
            var source = SelectedFilter(tabs);
            var favoritesOnly = source == "favorites";
            var favorites = Favorites.Agents;
            var showLocal = source != "central";
            var hasDirectoryRoute = _edition.Routes.AgentDirectoryRoute != InferenceRoute.None;
            var showCentral = source == "central" || (source is "all" or "favorites") && hasDirectoryRoute;
            libraryStatus.Visibility = showLocal && _agentLibraryIssue is not null ? Visibility.Visible : Visibility.Collapsed;
            configStatus.Visibility = showLocal && _agentConfigIssue is not null ? Visibility.Visible : Visibility.Collapsed;
            centralStatus.Text = _connecting ? L.Text("LoadingCentralAgents") : _edition.AgentDirectory is null
#if STREAIK_BYOK
                ? L.Text("AddAProviderKeyInSettingsAPIKeysToBrowseAgents")
#else
                ? L.Text("ConnectToAnAgentBackendToBrowseCentralAgents")
#endif
                : !_agentCatalogReady ? L.Text("TheCentralAgentCatalogIsUnavailable")
                : _agents.Count == 0 ? L.Text("NoCentralAgentsFound") : "";
            if (!hasDirectoryRoute)
            {
#if !STREAIK_BYOK
                centralStatus.Text = _edition.Profile is null ? L.Text("SignInWithMicrosoftToBrowseHostedAgents")
                    : L.Text("NoAgentBackendIsConfiguredForTheCurrentConnection");
#else
                centralStatus.Text = L.Text("NoAgentBackendIsConfiguredForTheCurrentConnection");
#endif
            }
            centralStatus.Visibility = showCentral && centralStatus.Text.Length > 0 && (!favoritesOnly || _connecting || !_agentCatalogReady)
                ? Visibility.Visible : Visibility.Collapsed;
            var localEntries = _effectiveAppAgents.Defaults.Select(entry => (Entry: entry, Owner: AgentFields.Owner(entry.Definition),
                Tags: AgentFields.Tags(entry.Definition))).ToArray();
            var centralEntries = hasDirectoryRoute && _agentCatalogReady ? _agents : [];
            owners.SetOptions(localEntries.Select(agent => agent.Owner).Concat(centralEntries.Select(agent => agent.OwnedBy)));
            tags.SetOptions(localEntries.SelectMany(agent => agent.Tags).Concat(centralEntries.SelectMany(agent => agent.Tags)));
            var query = search.Text.Trim();
            bool Match(string? text) => text?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
            bool FilterMatch(string? owner, string[] labels) => (!owners.IsActive || owners.Contains(owner))
                && (!tags.IsActive || labels.Any(tags.Contains));
            void RemoveVisibleFavorite()
            {
                if (SelectedFilter(tabs) != "favorites" || !IsActive()) return;
                search.Focus(FocusState.Programmatic);
                Update(resetScroll: false);
            }
            var cards = new List<CatalogCardData>();
            if (showLocal)
            {
                foreach (var (entry, owner, labels) in localEntries)
                {
                    if ((favoritesOnly && !favorites.Contains(entry.Key)) || !FilterMatch(owner, labels)
                        || !(Match(entry.Id) || Match(entry.Definition.Name) || Match(entry.Definition.Description)
                        || entry.Definition.ConfiguredModels.Any(m => Match(m.Id)) || labels.Any(Match))) continue;
                    var ids = entry.Definition.ConfiguredModels.Select(model => (model.Id, Provider: AgentProvider(model.Id))).ToArray();
                    var brand = ids.Select(model => model.Provider).FirstOrDefault(provider => provider?.FaviconUri() is not null);
                    var models = string.Join(" · ", ids.Select(model => model.Provider is null ? model.Id : model.Id[(model.Id.IndexOf('/') + 1)..]));
                    var targets = AgentLaunchTarget.Resolve(entry.Definition, modelCatalog);
                    cards.Add(new(entry.Definition.Name, entry.Id, null, models, null, "", brand,
                        async () => await OpenAsync(entry, edit: false), IconOnlyDetails: true,
                        Edit: _agentLibraryIssue is null && CanChangeConnection ? async () => await OpenAsync(entry, edit: true) : null,
                        LaunchControl: () => BuildAgentLaunchControl(entry, targets),
                        HeaderDelete: entry.IsLocal && _agentLibraryIssue is null && CanChangeConnection ? async () => await DeleteAsync(entry) : null,
                        Favorite: FavoriteForCard(FavoriteKind.Agent, entry.Key, RemoveVisibleFavorite)));
                }
            }
            if (showCentral && centralStatus.Text.Length == 0)
            {
                foreach (var item in centralEntries.Where(a => (!favoritesOnly || favorites.Contains(RemoteAgentKey(a.Id))) && FilterMatch(a.OwnedBy, a.Tags)
                    && (Match(a.Id) || Match(a.Name) || Match(a.Description) || a.Tags.Any(Match))))
                    cards.Add(new(item.Name, item.Id, null, item.Description, null, string.Join(" · ", item.Tags), AgentProvider(item.Id),
                        async () => await ShowAgentDialogAsync(hosted: item), () => StartCatalogChat(ChatTarget.Agents, item), IconOnlyDetails: true,
                        Favorite: FavoriteForCard(FavoriteKind.Agent, RemoteAgentKey(item.Id), RemoveVisibleFavorite)));
            }
            grid.Children.Clear();
            foreach (var card in cards.OrderBy(card => card.Title, StringComparer.CurrentCultureIgnoreCase))
                grid.Children.Add(new CatalogCard { MinHeight = 160, DataContext = card });
            empty.Visibility = cards.Count == 0 && !(favoritesOnly && showCentral && _connecting) && (showLocal || centralStatus.Visibility == Visibility.Collapsed)
                ? Visibility.Visible : Visibility.Collapsed;
            empty.Text = owners.IsActive || tags.IsActive ? L.Text("NoAgentsMatchTheseFilters")
                : query.Length > 0 ? L.Text("NoAgentsMatchYourSearch") : L.Text(favoritesOnly ? "NoFavoriteAgentsYet" : "NoAgentsAvailable");
            Arrange();
            if (resetScroll) scroll.ChangeView(null, 0, null, disableAnimation: true);
        }

        async Task OpenAsync(AppAgentEntry entry, bool edit)
        {
            if (!IsActive() || importing is not null || (edit && !CanMutate())) return;
            if (await ShowAgentDialogAsync(entry, edit: edit) && IsActive()) Update(resetScroll: false);
        }

        async Task DeleteAsync(AppAgentEntry entry)
        {
            if (!CanMutate() || !CanShowSettings || FindLocalAgent(entry.Key) is not { IsLocal: true } current) return;
            if (await ConfirmDeleteLocalAgentAsync(current, profile, CanMutate) && IsActive()) Update(resetScroll: false);
        }

        void Arrange()
        {
            grid.ColumnDefinitions.Clear(); grid.RowDefinitions.Clear();
            for (var i = 0; i < columns; i++) grid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            for (var i = 0; i < grid.Children.Count; i++)
            {
                if (i % columns == 0) grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
                if (grid.Children[i] is FrameworkElement card)
                {
                    Grid.SetRow(card, i / columns);
                    Grid.SetColumn(card, i % columns);
                }
            }
        }
    }

    private FrameworkElement BuildAgentSettings(List<Action> refreshActions)
    {
        var panel = SettingsPanel(L.Ref("Agents"));
        var issue = new InfoBar { Severity = InfoBarSeverity.Warning, IsClosable = true };
        var access = BodyText("");
        panel.Children.Add(issue);
        panel.Children.Add(access);
        var rows = new StackPanel { Spacing = 8 };
        panel.Children.Add(rows);
        string? profile = null;
        AppAgentCatalog? catalog = null;
        var initialized = false;
        var updating = false;
        var selectors = new List<ComboBox>();
        refreshActions.Add(Refresh);
        return panel;

        void Refresh()
        {
            var canEdit = _edition.Profile is not null && CanChangeConnection;
            access.Text = _edition.Profile is null ? L.Text("SignInToChangeYourAssignments") : "";
            access.Visibility = _edition.Profile is null ? Visibility.Visible : Visibility.Collapsed;
            if (!initialized || profile != _edition.Profile || catalog != _effectiveAppAgents)
            {
                initialized = true;
                profile = _edition.Profile;
                catalog = _effectiveAppAgents;
                issue.IsOpen = false;
                rows.Children.Clear();
                selectors.Clear();
                foreach (var role in _appAgentCatalog.Roles) AddRole(role);
            }
            foreach (var selector in selectors) selector.IsEnabled = canEdit;
        }

        void AddRole(AppAgentRole role)
        {
            var stored = _appAgentChoices.GetValueOrDefault(role.Id);
            var selectedKey = stored is { Enabled: false } ? null : stored?.AgentKey ?? role.DefaultKey;
            var agents = _effectiveAppAgents.Defaults;
            var options = new List<AgentOption> { new(null, "None") };
            if (selectedKey is not null && !agents.Any(agent => agent.Key == selectedKey))
                options.Add(new(selectedKey, "Unavailable agent"));
            options.AddRange(agents.Select(agent => new AgentOption(agent.Key, agent.Definition.Name)));
            var previous = options.FindIndex(option => option.Key == selectedKey);
            var selector = new ComboBox { MaxWidth = 230, HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (var option in options) selector.Items.Add(new ComboBoxItem { Content = option.Label });
            selector.SelectedIndex = previous;
            AutomationProperties.SetName(selector, role.Label);
            selectors.Add(selector);
            selector.SelectionChanged += (_, _) =>
            {
                if (updating || selector.SelectedIndex < 0 || selector.SelectedIndex == previous) return;
                var option = options[selector.SelectedIndex];
                var choice = option.Key is null ? new AppAgentChoice(Enabled: false) : new(AgentKey: option.Key == role.DefaultKey ? null : option.Key);
                if ((option.Key is null || agents.Any(agent => agent.Key == option.Key)) && SaveChoice(choice))
                {
                    previous = selector.SelectedIndex;
                    issue.IsOpen = false;
                    return;
                }
                updating = true;
                selector.SelectedIndex = previous;
                updating = false;
            };
            var row = new SettingsCard { Header = role.Label, Content = selector,
                Description = role.RunsOnWindows ? "" : L.Text("ThisWorkflowIsNotAvailableOnWindowsYet") };
            row.SizeChanged += (_, e) => row.ContentAlignment = e.NewSize.Width < 350 ? ContentAlignment.Vertical : ContentAlignment.Right;
            rows.Children.Add(row);

            bool SaveChoice(AppAgentChoice choice)
            {
                if (profile is null || profile != _edition.Profile || !CanChangeConnection) return false;
                var updated = new Dictionary<string, AppAgentChoice>(_appAgentChoices, StringComparer.Ordinal);
                if (choice is { Enabled: true, AgentKey: null }) updated.Remove(role.Id); // Follow the edition default.
                else updated[role.Id] = choice;
                try { _state.SaveAgentChoices(profile, updated); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { issue.Message = L.Text("WindowsCouldNotSaveTheAgentAssignment"); issue.IsOpen = true; return false; }
                _appAgentChoices = updated;
                if (role.Id == AppAgentRole.Transcription) { CancelComposerDictation(); RefreshDictationControls(); }
                if (role.Id == AppAgentRole.Welcome) { ResetWelcome(); QueueWelcome(); }
                if (role.Id == AppAgentRole.Chat) { _chatAgentSelection = null; RefreshChatControls(); }
                if (role.Id is AppAgentRole.SelectAgent or AppAgentRole.SelectModel) RefreshChatControls();
                if (role.Id == AppAgentRole.Image && _page == "images") ShowPage("images");
                if (role.Id is AppAgentRole.Video or AppAgentRole.SelectModel) _refreshVideoPage?.Invoke();
                if (role.Id is AppAgentRole.Speech or AppAgentRole.SelectModel) _refreshSpeechPage?.Invoke();
                if (role.Id == AppAgentRole.ConversationName)
                {
                    foreach (var pending in _nameRequests.Values) pending.Cancel();
                    _nameRequests.Clear();
                }
                return true;
            }
        }
    }

    private sealed record AgentOption(string? Key, string Label);

    private static ProviderProfile? AgentProvider(string id)
    {
        var slash = id.IndexOf('/');
        return slash > 0 && slash < id.Length - 1 ? ProviderDirectory.Find(id[..slash]) : null;
    }

    private static string AgentSource(AppAgentEntry? entry) => L.Text(entry is null ? "HostedAgent" : entry.IsLocal ? "LocalAgent" : entry.IsOverride ? "AppAgentLocalOverride" : "AppAgent");

    private static TextBlock ReadOnlyText(string text)
    {
        var block = BodyText(text);
        block.IsTextSelectionEnabled = true;
        return block;
    }

}

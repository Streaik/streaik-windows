using System.Text.Json;
using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Streaik.Client;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private AppAgentCatalog _appAgentCatalog = AppAgentCatalog.Empty;
    private Dictionary<string, AppAgentChoice> _appAgentChoices = [];
    private string? _agentConfigIssue;
    private CancellationTokenSource? _welcomeRequest;
    private Conversation? _welcomeAttempt;
    private readonly Dictionary<string, CancellationTokenSource> _nameRequests = new(StringComparer.Ordinal);
    private (Conversation Chat, string Model, string Instructions)? _chatAgentSelection;

    private void LoadAgentCatalog()
    {
        try { _appAgentCatalog = App.LoadAppAgents(); }
        catch (JsonException) { _agentConfigIssue = "This app's agent configuration could not be loaded."; }
    }

    private void LoadAgentChoices()
    {
        _appAgentChoices = [];
        if (_edition.Profile is not { } profile) return;
        try { _appAgentChoices = _state.ReadAgentChoices(profile); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { SetStatus(L.Text("WindowsCouldNotReadTheAgentSettings")); }
    }

    private AppAgentEntry? ResolveAppAgent(string role) => _appAgentCatalog.Resolve(role, _appAgentChoices);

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
        _welcomeRequest?.Cancel();
        _welcomeRequest = null;
        _welcomeAttempt = null;
        if (_welcome is not null) _welcome.Text = L.Text("Welcome");
    }

    private void CancelAppAgentRequests()
    {
        ResetWelcome();
        foreach (var request in _nameRequests.Values) request.Cancel();
        _nameRequests.Clear();
    }

    private void QueueWelcome()
    {
        var conversation = _conversation;
        if (_closed || _connecting || _page != "chat" || _welcome is null || _welcomeAttempt == conversation) return;
        ResetWelcome();
        if (conversation.Messages.Count != 0 || _agentMode || _edition.Profile is not { } profile
            || PrepareAppAgentText(AppAgentRole.Welcome, ModelChatRoute, "Welcome the user to the app.") is not { } run) return;
        _welcomeAttempt = conversation;
        var request = _welcomeRequest = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _ = RunAsync();

        async Task RunAsync()
        {
            try
            {
                var result = await run(request.Token);
                if (result is not null && !request.IsCancellationRequested && !_closed && _welcomeRequest == request
                    && _edition.Profile == profile && _conversation == conversation && !_agentMode && conversation.Messages.Count == 0)
                    _welcome.Text = result;
            }
            finally { if (_welcomeRequest == request) _welcomeRequest = null; request.Dispose(); }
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
        _nameRequests.Add(id, request);
        _ = RunAsync();

        async Task RunAsync()
        {
            try
            {
                var name = await run(request.Token);
                if (name is null || request.IsCancellationRequested || _closed || _edition.Profile != profile
                    || _state.Find(profile, id) is not { Name: null } latest) return;
                latest.Name = name;
                _state.Save(profile, latest);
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
        var search = new TextBox().Localize(TextBox.PlaceholderTextProperty, "SearchAgents");
        search.Localize(AutomationProperties.NameProperty, "SearchAgents");
        var panel = new StackPanel { Spacing = 12 };
        var localSection = new StackPanel { Spacing = 12 };
        var centralSection = new StackPanel { Spacing = 12 };
        panel.Children.Add(localSection);
        panel.Children.Add(centralSection);
        var defaultAgents = new Grid { RowSpacing = 12, ColumnSpacing = 12 };
        localSection.Children.Add(Section("App agents"));
        if (_agentConfigIssue is { } issue) localSection.Children.Add(BodyText(issue));
        localSection.Children.Add(defaultAgents);
        var hosted = new Grid { RowSpacing = 12, ColumnSpacing = 12 };
        var centralStatus = BodyText("");
        AutomationProperties.SetLiveSetting(centralStatus, AutomationLiveSetting.Polite);
        centralSection.Children.Add(Section("Hosted agents"));
        centralSection.Children.Add(centralStatus);
        centralSection.Children.Add(hosted);
        var scroll = new ScrollViewer { Content = panel, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var tabs = FilterTabs(L.Ref("AgentSources"), SourceTabs);
        Place(page, heading, 0);
        Place(page, search, 1);
        Place(page, tabs, 2);
        Place(page, scroll, 3);
        var columns = 1;
        panel.SizeChanged += (_, e) =>
        {
            var next = Math.Clamp((int)(e.NewSize.Width - 28) / 284, 1, 3);
            if (next != columns) { columns = next; Arrange(defaultAgents); Arrange(hosted); }
        };
        tabs.SelectionChanged += (_, _) => Update(resetScroll: true);
        search.TextChanged += (_, _) => Update(resetScroll: true);
        Update(resetScroll: false);
        return CenterColumn(page, 1120);

        void Update(bool resetScroll)
        {
            var source = SelectedFilter(tabs);
            localSection.Visibility = source == "central" ? Visibility.Collapsed : Visibility.Visible;
            centralSection.Visibility = source == "local" ? Visibility.Collapsed : Visibility.Visible;
            centralStatus.Text = _connecting ? L.Text("LoadingCentralAgents") : _edition.AgentDirectory is null
#if STREAIK_BYOK
                ? L.Text("AddAProviderKeyInSettingsAPIKeysToBrowseAgents")
#else
                ? L.Text("ConnectToAnAgentBackendToBrowseCentralAgents")
#endif
                : !_agentCatalogReady ? L.Text("TheCentralAgentCatalogIsUnavailable")
                : _agents.Count == 0 ? L.Text("NoCentralAgentsFound") : "";
            if (_edition.Routes.AgentDirectoryRoute == InferenceRoute.None)
            {
                centralSection.Visibility = source == "central" ? Visibility.Visible : Visibility.Collapsed;
#if !STREAIK_BYOK
                centralStatus.Text = _edition.Profile is null ? L.Text("SignInWithMicrosoftToBrowseHostedAgents")
                    : L.Text("NoAgentBackendIsConfiguredForTheCurrentConnection");
#else
                centralStatus.Text = L.Text("NoAgentBackendIsConfiguredForTheCurrentConnection");
#endif
            }
            centralStatus.Visibility = centralStatus.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            var query = search.Text.Trim();
            bool Match(string? text) => text?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
            defaultAgents.Children.Clear(); hosted.Children.Clear();
            if (localSection.Visibility == Visibility.Visible)
            {
                foreach (var entry in _appAgentCatalog.Defaults.Where(a => Match(a.Id) || Match(a.Definition.Name) || Match(a.Definition.Description)
                    || a.Definition.ConfiguredModels.Any(m => Match(m.Id))))
                    defaultAgents.Children.Add(new CatalogCard { MinHeight = 192, DataContext = new CatalogCardData(entry.Definition.Name, entry.Id,
                        null, entry.Definition.Description, "App agent", ModelLabel(entry), null, async () => await ShowAppAgentDetailsAsync(entry), IconOnlyDetails: true) });
                if (defaultAgents.Children.Count == 0) defaultAgents.Children.Add(BodyText(query.Length > 0 ? L.Text("NoAppAgentsMatchYourSearch") : L.Text("NoAppAgentsFound")));
            }
            if (centralSection.Visibility == Visibility.Visible && centralStatus.Text.Length == 0)
            {
                foreach (var item in _agents.Where(a => Match(a.Id) || Match(a.Name) || Match(a.Description) || a.Tags.Any(Match)))
                    hosted.Children.Add(new CatalogCard { MinHeight = 192, DataContext = new CatalogCardData(item.Name, item.Id,
                        null, item.Description, "Hosted", string.Join(" · ", item.Tags), null, async () => await ShowHostedAgentDetailsAsync(item),
                        () => StartCatalogChat(ChatTarget.Agents, item), IconOnlyDetails: true) });
                if (hosted.Children.Count == 0) hosted.Children.Add(BodyText(L.Ref("NoHostedAgentsMatchYourSearch")));
            }
            Arrange(defaultAgents); Arrange(hosted);
            if (resetScroll) scroll.ChangeView(null, 0, null, disableAnimation: true);
        }

        void Arrange(Grid grid)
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
            if (!initialized || profile != _edition.Profile)
            {
                initialized = true;
                profile = _edition.Profile;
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
            var agents = _appAgentCatalog.Defaults;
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

    private static TextBlock Section(string text)
    {
        var heading = BodyText(text);
        heading.Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"];
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        return heading;
    }

    private static string ModelLabel(AppAgentEntry agent) => string.Join(" · ", agent.Definition.ConfiguredModels.Select(m => m.Id));

    private Task ShowAppAgentDetailsAsync(AppAgentEntry entry) => ShowAgentDetailsAsync(entry.Definition.Name, entry.Id,
        entry.Definition.Description, ModelLabel(entry), [], entry.Definition.ToJson(), hosted: null);

    private Task ShowHostedAgentDetailsAsync(CatalogItem item) => ShowAgentDetailsAsync(item.Name, item.Id,
        item.Description, "", item.Tags, definition: null, hosted: _edition.AgentDirectory);

    private async Task ShowAgentDetailsAsync(string name, string id, string? description, string models, string[] tags,
        JsonElement? definition, StreaikApi? hosted)
    {
        if (!CanShowSettings) return;
        var general = SettingsPanel(L.Ref("General"));
        var instructions = ReadOnlyText("");
        var json = ReadOnlyText("");
        json.FontFamily = new FontFamily("Cascadia Mono, Consolas");
        var status = BodyText("");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        AddField("ID", id);
        AddField("Source", definition is not null ? "App agent" : "Hosted agent");
        AddField(L.Text("Description"), description);
        AddField(L.Text("Models"), models);
        AddField(L.Text("Tags"), string.Join(" · ", tags));
        general.Children.Add(status);
        if (definition is { } local) ShowDefinition(local);
        else SetUnavailable(hosted is null ? "This agent’s definition is unavailable." : "Loading agent definition…");

        var tabs = TopSections(L.Text("AgentDetailsSections"), [("General", general), ("Instructions", instructions), ("Definition", json)]);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var dialog = ShowSettingsDialogAsync(name, tabs, 720, 460);
        var load = hosted is not null ? LoadHostedAsync(hosted, request.Token) : Task.CompletedTask;
        try { await dialog; }
        finally { request.Cancel(); await load; }

        void AddField(string label, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
                general.Children.Add(new SettingsCard { Header = label, Content = ReadOnlyText(value), ContentAlignment = ContentAlignment.Vertical });
        }

        void ShowDefinition(JsonElement data)
        {
            instructions.Text = PropertyText(data, "instructions") is { Length: > 0 } text ? text : L.Text("ThisAgentHasNoInstructions");
            json.Text = JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true });
            status.Visibility = Visibility.Collapsed;
        }

        void SetUnavailable(string message) => status.Text = instructions.Text = json.Text = message;

        async Task LoadHostedAsync(StreaikApi api, CancellationToken token)
        {
            try
            {
                var item = await api.AgentDetailsAsync(id, token);
                if (_closed || token.IsCancellationRequested || api != _edition.AgentDirectory) return;
                AddField(L.Text("Owner"), PropertyText(item, "owned_by"));
                if (item.TryGetProperty("created", out var date) && date.ValueKind == JsonValueKind.Number && date.TryGetInt64(out var seconds)
                    && seconds is >= -62135596800 and <= 253402300799)
                    AddField("Created", DateTimeOffset.FromUnixTimeSeconds(seconds).ToLocalTime().ToString("d"));
                if (!item.TryGetProperty("agent", out var agent) || agent.ValueKind != JsonValueKind.Object)
                { SetUnavailable("This agent’s definition is unavailable."); return; }
                IEnumerable<string?> ids = agent.TryGetProperty("models", out var list) && list.ValueKind == JsonValueKind.Array
                    ? list.EnumerateArray().Select(model => PropertyText(model, "id")) : [];
                var modelNames = string.Join(" · ", ids.Where(value => !string.IsNullOrWhiteSpace(value)));
                AddField(L.Text("Models"), modelNames.Length > 0 ? modelNames : agent.TryGetProperty("model", out var model) ? PropertyText(model, "id") : null);
                ShowDefinition(agent);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (error is ClientFailure or HttpRequestException or IOException or JsonException or OperationCanceledException)
            { if (!_closed && !token.IsCancellationRequested) SetUnavailable(Problem(error)); }
        }
    }

    private static TextBlock ReadOnlyText(string text)
    {
        var block = BodyText(text);
        block.IsTextSelectionEnabled = true;
        return block;
    }

    private static string? PropertyText(JsonElement value, string key) => value.ValueKind == JsonValueKind.Object
        && value.TryGetProperty(key, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;
}

using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;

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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { SetStatus("Windows could not read the agent settings."); }
    }

    private AppAgentEntry? ResolveAppAgent(string role) => _appAgentCatalog.Resolve(role, _appAgentChoices);

    private CatalogItem? FindAgentModel(AppAgentEntry? agent, string role) => AppAgentCatalog.PickModel(agent,
        role == AppAgentRole.Image ? _models.Where(m => m.Type == "image") : _models.Where(ChatOptionsForGateway));

    private CatalogItem? AssignedChatModel() => _conversation.Target == ChatTarget.Gateway
        ? FindAgentModel(ResolveAppAgent(AppAgentRole.Chat), AppAgentRole.Chat) : null;

    private string? ActiveChatInstructions(CatalogItem selected)
    {
        if (_conversation.Target != ChatTarget.Gateway) return null;
        if (_chatAgentSelection is { } active && active.Chat == _conversation && active.Model == selected.Id) return active.Instructions;
        if (_conversation.Model is not null || ResolveAppAgent(AppAgentRole.Chat) is not { } entry
            || FindAgentModel(entry, AppAgentRole.Chat)?.Id != selected.Id) return null;
        _chatAgentSelection = (_conversation, selected.Id, entry.Definition.Instructions);
        return entry.Definition.Instructions;
    }

    private void ResetWelcome()
    {
        _welcomeRequest?.Cancel();
        _welcomeRequest = null;
        _welcomeAttempt = null;
        if (_welcome is not null) _welcome.Text = "Welcome";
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
        if (conversation.Messages.Count != 0 || conversation.Target != ChatTarget.Gateway || _edition.Profile is not { } profile
            || _edition.Gateway is not { } api || ResolveAppAgent(AppAgentRole.Welcome) is not { } entry
            || FindAgentModel(entry, AppAgentRole.Welcome) is not { } model || CaptureContext(ChatTarget.Gateway) is not { } context) return;
        _welcomeAttempt = conversation;
        var request = _welcomeRequest = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _ = RunAsync();

        async Task RunAsync()
        {
            try
            {
                var result = await AppAgentText.RunAsync(AppAgentRole.Welcome, entry, api, model, context, "Welcome the user to the app.", request.Token);
                if (result is not null && !request.IsCancellationRequested && !_closed && _welcomeRequest == request
                    && _edition.Profile == profile && _conversation == conversation && conversation.Target == ChatTarget.Gateway && conversation.Messages.Count == 0)
                    _welcome.Text = result;
            }
            finally { if (_welcomeRequest == request) _welcomeRequest = null; request.Dispose(); }
        }
    }

    private void QueueConversationName(string profile, Conversation conversation)
    {
        var id = conversation.Id;
        var input = conversation.OpeningText;
        if (_closed || _edition.Profile != profile || conversation.Name is not null || input.Length == 0
            || _edition.Gateway is not { } api || ResolveAppAgent(AppAgentRole.ConversationName) is not { } entry
            || FindAgentModel(entry, AppAgentRole.ConversationName) is not { } model || CaptureContext(ChatTarget.Gateway) is not { } context) return;
        var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _nameRequests.Add(id, request);
        _ = RunAsync();

        async Task RunAsync()
        {
            try
            {
                var name = await AppAgentText.RunAsync(AppAgentRole.ConversationName, entry, api, model, context, input, request.Token);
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

    private FrameworkElement BuildAgentsPage(TextBlock heading)
    {
        var panel = new StackPanel { Padding = new(20, 16, 20, 12), Spacing = 12 };
        panel.Children.Add(heading);
        var search = new TextBox { PlaceholderText = "Search agents or roles" };
        AutomationProperties.SetName(search, "Search agents or roles");
        panel.Children.Add(search);
        panel.Children.Add(Section("App agent assignments"));
        panel.Children.Add(BodyText(_agentConfigIssue ?? "Choose which agent handles each app role. App defaults are supplied by this app’s configuration."));
        var profile = _edition.Profile;
        if (profile is null) panel.Children.Add(BodyText("Sign in to change your assignments."));
        var issue = new InfoBar { Severity = InfoBarSeverity.Warning, IsClosable = true };
        panel.Children.Add(issue);
        var roles = new Grid { RowSpacing = 12, ColumnSpacing = 12 };
        panel.Children.Add(roles);
        var defaultAgents = new Grid { RowSpacing = 12, ColumnSpacing = 12 };
        panel.Children.Add(Section("App agent catalog"));
        panel.Children.Add(defaultAgents);
        var hosted = new Grid { RowSpacing = 12, ColumnSpacing = 12 };
#if !STREAIK_CLOUD
        panel.Children.Add(Section("Hosted agents"));
        if (_agents.Count == 0) panel.Children.Add(BodyText("No hosted agents discovered from this connection."));
        panel.Children.Add(hosted);
#endif
        var scroll = new ScrollViewer { Content = panel, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var columns = 1;
        panel.SizeChanged += (_, e) =>
        {
            var next = Math.Clamp((int)(e.NewSize.Width - 28) / 284, 1, 3);
            if (next != columns) { columns = next; Arrange(roles); Arrange(defaultAgents); Arrange(hosted); }
        };
        search.TextChanged += (_, _) => Update();
        Update();
        return CenterColumn(scroll, 1120);

        void Update()
        {
            var query = search.Text.Trim();
            bool Match(string? text) => text?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
            roles.Children.Clear(); defaultAgents.Children.Clear(); hosted.Children.Clear();
            foreach (var role in _appAgentCatalog.Roles)
            {
                var entry = ResolveAppAgent(role.Id);
                if (!Match(role.Label) && !Match(role.Id) && !Match(entry?.Definition.Name)) continue;
                roles.Children.Add(new AppAgentCard(role, _appAgentCatalog.Defaults, _appAgentChoices.GetValueOrDefault(role.Id) ?? new(),
                    profile is not null && !_connecting, choice => SaveChoice(role.Id, choice),
                    agent => agent is null ? "No agent assigned" : FindAgentModel(agent, role.Id) is null ? "No compatible model connected" : null,
                    async agent => await ShowAppAgentDetailsAsync(agent)));
            }
            foreach (var entry in _appAgentCatalog.Defaults.Where(a => Match(a.Id) || Match(a.Definition.Name) || Match(a.Definition.Description)))
                defaultAgents.Children.Add(new CatalogCard { MinHeight = 192, DataContext = new CatalogCardData(entry.Definition.Name, entry.Id,
                    null, entry.Definition.Description, "App definition", ModelLabel(entry), null, async () => await ShowAppAgentDetailsAsync(entry)) });
            foreach (var item in _agents.Where(a => Match(a.Id) || Match(a.Name) || Match(a.Description)))
                hosted.Children.Add(new CatalogCard { MinHeight = 192, DataContext = new CatalogCardData(item.Name, item.Id,
                    null, item.Description, "Hosted", "", null, async () => await ShowCatalogDetailsAsync(item.Name, item.Id, item.Description, "Hosted agent", null, ""),
                    () => StartCatalogChat(ChatTarget.Agents, item)) });
            if (roles.Children.Count == 0) roles.Children.Add(BodyText("No roles match this view."));
            if (defaultAgents.Children.Count == 0) defaultAgents.Children.Add(BodyText("No app definitions match this view."));
            if (_agents.Count > 0 && hosted.Children.Count == 0) hosted.Children.Add(BodyText("No hosted agents match your search."));
            Arrange(roles); Arrange(defaultAgents); Arrange(hosted);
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

        bool SaveChoice(string role, AppAgentChoice choice)
        {
            if (profile is null || profile != _edition.Profile || _connecting) return false;
            var updated = new Dictionary<string, AppAgentChoice>(_appAgentChoices, StringComparer.Ordinal) { [role] = choice };
            try { _state.SaveAgentChoices(profile, updated); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { issue.Message = "Windows could not save the agent assignment."; issue.IsOpen = true; return false; }
            _appAgentChoices = updated;
            if (role == AppAgentRole.Welcome) ResetWelcome();
            if (role == AppAgentRole.Chat) _chatAgentSelection = null;
            if (role == AppAgentRole.ConversationName)
            {
                foreach (var pending in _nameRequests.Values) pending.Cancel();
                _nameRequests.Clear();
            }
            return true;
        }
    }

    private static TextBlock Section(string text)
    {
        var heading = BodyText(text);
        heading.Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"];
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        return heading;
    }

    private static string ModelLabel(AppAgentEntry agent) => string.Join(" · ", agent.Definition.ConfiguredModels.Select(m => m.Id));
    private Task ShowAppAgentDetailsAsync(AppAgentEntry entry) => ShowCatalogDetailsAsync(entry.Definition.Name, entry.Id,
        entry.Definition.Description, "App agent", ModelLabel(entry), entry.Definition.Instructions);
}

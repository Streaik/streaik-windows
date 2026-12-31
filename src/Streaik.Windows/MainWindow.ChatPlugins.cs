using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private sealed record ChatPluginScope(string Profile, string Chat, string? Agent);
    private sealed class ChatPluginPreview(ChatPluginScope scope, AgentChatRoute route, AppAgentDefinition? definition, ClientChatPluginSelection selection)
    {
        public ChatPluginScope Scope { get; } = scope;
        public AgentChatRoute Route { get; } = route;
        public AppAgentDefinition? Definition { get; } = definition;
        public ClientChatPluginSelection Selection { get; } = selection;
        public ChatPluginCatalog? Catalog { get; set; }
        public ChatPluginPreferences Preferences { get; private set; } = new();
        public ClientChatPlugin[]? Packages { get; set; }
        public Dictionary<Guid, ChatMcpServer> Entries { get; } = [];
        public HashSet<Guid> ClientIds { get; set; } = [];
        public CancellationTokenSource? Request { get; set; }

        public void SetPreferences(ChatPluginPreferences preferences)
        {
            Preferences = preferences;
            Packages = Catalog?.ClientPlugins(Route.Target, preferences);
        }

        public IEnumerable<(string PluginId, string Name, McpServer Server)> ActiveServers() => (Packages ?? [])
            .SelectMany(plugin => Selection.Servers(plugin).Select(item => (plugin.Id, item.Key, item.Value)));
        public IEnumerable<(string PluginId, string PluginName, string Key, SkillDraft Skill)> ActiveSkills() => (Packages ?? [])
            .SelectMany(plugin => Selection.Skills(plugin).Select(item => (plugin.Id, plugin.Title, item.Key, item.Value)));
    }

    private readonly Dictionary<ChatPluginScope, ClientChatPluginSelection> _chatPluginSelections = [];
    private readonly Dictionary<(string Plugin, string? Skill), Button> _agentPluginBadges = [];
    private ChatPluginPreview? _chatPluginPreview;
    private event Action? ChatPluginPreviewChanged;

    private ChatPluginScope? CurrentChatPluginScope() => !_closed && !_connecting && _edition.Profile is { } profile &&
        (!_agentMode || _selectedAgentKey is not null) ? new(profile, _conversation.Id, _agentMode ? _selectedAgentKey : null) : null;

    private AppAgentDefinition? CurrentPluginAgent => _agentMode ? SelectedAgentDefinition : null;

    private void RefreshChatPluginPreview(AgentChatRoute? route)
    {
        var target = route?.Target;
        var scope = CurrentChatPluginScope();
        var definition = CurrentPluginAgent;
        if (_preferences.ToolChoice == ChatToolChoice.None || target is not (ChatTarget.Gateway or ChatTarget.Direct) ||
            _agentMode && definition is null || RealtimeChatChoice() is not null)
            scope = null;
        if (_chatPluginPreview is { } previous)
        {
            if (previous.Scope == scope && previous.Route == route && ReferenceEquals(previous.Definition, definition))
            {
                SyncChatPluginDiscovery(previous);
                return;
            }
            _chatPluginPreview = null;
            previous.Request?.Cancel();
        }
        if (scope is null || route is null) return;
        var preview = _chatPluginPreview = new(scope, route.Value, definition, _chatPluginSelections.GetValueOrDefault(scope) ?? new());
        _ = LoadChatPluginPreviewAsync(preview);
    }

    private bool IsCurrent(ChatPluginPreview preview) => ReferenceEquals(preview, _chatPluginPreview) && _preferences.ToolChoice != ChatToolChoice.None &&
        preview.Scope == CurrentChatPluginScope() && preview.Route == ActiveChatRoute && ReferenceEquals(preview.Definition, CurrentPluginAgent);

    private async Task<ChatPluginCatalog> ReadChatPluginCatalogAsync(string profile, AppAgentDefinition? definition, ChatTarget target,
        bool includeInstalled, CancellationToken token)
    {
        var installed = includeInstalled ? await PluginLibraryAsync(profile, null, token) : [];
        return await Task.Run(() => ChatPluginCatalog.ReadAsync(definition, target, installed, token), token);
    }

    private async Task LoadChatPluginPreviewAsync(ChatPluginPreview preview)
    {
        using var request = preview.Request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var token = request.Token;
        bool Current() => !token.IsCancellationRequested && IsCurrent(preview);
        try
        {
            var catalog = await ReadChatPluginCatalogAsync(preview.Scope.Profile, preview.Definition, preview.Route.Target, true, token);
            if (!Current()) return;
            var preferences = _state.ReadChatPluginPreferences(preview.Scope.Profile);
            preview.Request = null;
            preview.Catalog = catalog;
            preview.SetPreferences(preferences);
            NotifyChatPluginPreviewChanged();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is ClientFailure or IOException or JsonException or UnauthorizedAccessException)
        { if (Current()) SetStatus(Problem(error)); }
        finally { if (ReferenceEquals(preview.Request, request)) preview.Request = null; }
    }

    private ChatMcpServer DescribeChatPluginMcp(McpServer server) => new(server, null, new(_mcpHttp, server),
        _ => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>())) { FromPlugin = true };

    private void SyncChatPluginDiscovery(ChatPluginPreview preview)
    {
        if (preview.Packages is null) return;
        var active = preview.ActiveServers().Take(ClientChatPlugin.EndpointLimit).Select(item => item.Server).ToArray();
        var ids = active.Select(server => server.Id).ToHashSet();
        foreach (var stale in preview.Entries.Keys.Where(id => !ids.Contains(id)).ToArray()) preview.Entries.Remove(stale);
        foreach (var server in active)
            if (!preview.Entries.ContainsKey(server.Id)) preview.Entries.Add(server.Id, DescribeChatPluginMcp(server));
        var client = active.Where(server => ChatMcpExecution(preview.Route, server, fromPlugin: true) == McpExecution.Client).ToArray();
        if (preview.ClientIds.SetEquals(client.Select(server => server.Id))) return;
        preview.ClientIds = client.Select(server => server.Id).ToHashSet();
        preview.Request?.Cancel();
        var discover = client.Select(server => preview.Entries[server.Id]).Where(entry => entry.Discovery is null && !entry.ClientDiscoveryFailed).ToArray();
        if (discover.Length > 0) _ = DiscoverAsync();

        async Task DiscoverAsync()
        {
            using var request = preview.Request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            var token = request.Token;
            var includeResources = ChatResourceRead.Allows("client");
            try
            {
                foreach (var entry in discover)
                {
                    if (token.IsCancellationRequested || !IsCurrent(preview)) return;
                    var refreshed = await DiscoverChatPluginMcpAsync(entry, includeResources, token, includeManualResources: true);
                    if (token.IsCancellationRequested || !IsCurrent(preview)) return;
                    preview.Entries[entry.Server.Id] = refreshed;
                    if (!refreshed.ClientDiscoveryFailed) NotifyChatPluginPreviewChanged();
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally { if (ReferenceEquals(preview.Request, request)) preview.Request = null; }
        }
    }

    private static async Task<ChatMcpServer> DiscoverChatPluginMcpAsync(ChatMcpServer entry, bool includeResources, CancellationToken token,
        bool includeManualResources = false)
    {
        try
        {
            var discovery = await entry.Connection.DiscoverAsync(token, includeResources, includeManualResources);
            return entry with { Discovery = discovery };
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is (ClientFailure or HttpRequestException or IOException or JsonException or OperationCanceledException))
        { return entry with { ClientDiscoveryFailed = true }; }
    }

    private void NotifyChatPluginPreviewChanged()
    {
        RefreshComposerMetadata(ActiveChatRoute);
        ChatMcpSelectionChanged?.Invoke();
        ChatPluginPreviewChanged?.Invoke();
    }

    private bool ChangeChatPlugin(ChatPluginPreview preview, Func<ClientChatPluginSelection, bool> change)
    {
        if (!CanChangeConnection || !IsCurrent(preview) || !change(preview.Selection)) return false;
        _chatPluginSelections[preview.Scope] = preview.Selection;
        NotifyChatPluginPreviewChanged();
        return true;
    }

    private IEnumerable<(string PluginId, string Name, ChatMcpServer Entry)> ChatPluginMcpEntries() =>
        _chatPluginPreview is { } preview && IsCurrent(preview) ? preview.ActiveServers().Select(item =>
            (item.PluginId, item.Name, Entry: preview.Entries.GetValueOrDefault(item.Server.Id)))
            .Where(item => item.Entry is not null).Select(item => (item.PluginId, item.Name, item.Entry!)) : [];

    private IEnumerable<(string PluginId, string Name, ChatMcpServer Entry)> ConnectedChatPluginMcp() =>
        ChatPluginMcpEntries().Where(item => item.Entry.Discovery is not null ||
            ChatMcpExecution(ActiveChatRoute, item.Entry.Server, fromPlugin: true) != McpExecution.Client);

    private bool RemoveChatPluginMcp(Guid id) => _chatPluginPreview is { } preview &&
        ConnectedChatPluginMcp().FirstOrDefault(item => item.Entry.Server.Id == id) is { Entry: not null } item &&
        ChangeChatPlugin(preview, selection => selection.DisableItem(item.PluginId, ClientPluginItemKind.Mcp, item.Name));

    private bool RefreshAgentPluginBadges()
    {
        Dictionary<(string Plugin, string? Skill), (string Label, Icon Icon)> items = [];
        if (_chatPluginPreview is { } preview && IsCurrent(preview))
        {
            foreach (var plugin in preview.Packages ?? [])
                if (preview.Selection.IsEnabled(plugin.Id))
                    items[(plugin.Id, null)] = (plugin.Title, Icon.PlugConnected);
            if (preview.Catalog is { } catalog && preview.Preferences.UseHosted(preview.Route.Target))
                foreach (var plugin in catalog.Selected(preview.Preferences))
                    items[(ChatPluginCatalog.InstalledId(plugin), null)] = (plugin.Manifest.Title, Icon.PlugConnected);
            foreach (var (id, name, key, skill) in preview.ActiveSkills())
                items[(id, key)] = ($"{name} · {skill.Name}", SkillsIcon);
        }
        foreach (var key in _agentPluginBadges.Keys.Where(key => !items.ContainsKey(key)).ToArray())
        {
            _contextBadges.Children.Remove(_agentPluginBadges[key]);
            _agentPluginBadges.Remove(key);
        }
        foreach (var (key, item) in items)
        {
            if (!_agentPluginBadges.TryGetValue(key, out var badge))
            {
                (badge, _) = ContextBadge(item.Label, item.Icon, () => RemoveAgentPluginBadge(key));
                _agentPluginBadges.Add(key, badge);
                _contextBadges.Children.Add(badge);
            }
            badge.IsEnabled = CanChangeConnection;
        }
        return items.Count != 0;
    }

    private bool RemoveAgentPluginBadge((string Plugin, string? Skill) key)
    {
        if (_chatPluginPreview is not { } preview) return false;
        if (key.Skill is { } skill) return ChangeChatPlugin(preview, selection => selection.DisableItem(key.Plugin, ClientPluginItemKind.Skill, skill));
        return preview.Catalog?.Installed.FirstOrDefault(plugin => ChatPluginCatalog.InstalledId(plugin) == key.Plugin) is { } installed
            ? SetInstalledChatPlugin(preview, installed, false)
            : ChangeChatPlugin(preview, selection => selection.SetEnabled(key.Plugin, false));
    }

    private bool SetInstalledChatPlugin(ChatPluginPreview preview, AgentPluginPackage plugin, bool enabled)
    {
        if (!CanChangeConnection || !IsCurrent(preview)) return false;
        var ids = preview.Preferences.EnabledIds ?? [];
        var next = preview.Preferences with { EnabledIds = enabled ? ids.Append(plugin.Data.Id).Distinct().ToArray() : ids.Where(id => id != plugin.Data.Id).ToArray() };
        try { _state.SaveChatPluginPreferences(preview.Scope.Profile, next); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { SetStatus(Problem(error)); return false; }
        preview.Selection.SetEnabled(ChatPluginCatalog.InstalledId(plugin), true);
        preview.SetPreferences(next);
        NotifyChatPluginPreviewChanged();
        return true;
    }

    private void AddPluginsSubmenu(MenuFlyout menu)
    {
        AddComposerContextMenu(menu, "Plugins", Icon.PlugConnected, null, Choices);

        IEnumerable<MenuFlyoutItem> Choices()
        {
            if (!CanChangeConnection || _chatPluginPreview is not { Catalog: { } catalog } preview || !IsCurrent(preview)) yield break;
            var choices = new List<(string Name, Action Enable)>();
            foreach (var plugin in catalog.ClientAttachments)
                if (!preview.Selection.IsEnabled(plugin.Id))
                    choices.Add((plugin.Title, () => ChangeChatPlugin(preview, selection => selection.SetEnabled(plugin.Id, true))));
            foreach (var plugin in catalog.Installed)
                if (!preview.Preferences.IsEnabled(plugin.Data.Id))
                    choices.Add((plugin.Manifest.Title, () => SetInstalledChatPlugin(preview, plugin, true)));
            foreach (var (name, enable) in choices.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                var item = new MenuFlyoutItem { Text = name };
                item.Click += (_, _) => enable();
                yield return item;
            }
        }
    }

    private (FrameworkElement Panel, Action Refresh)? BuildChatPluginExecution(AgentChatRoute? route)
    {
        if (route is not { Target: ChatTarget.Gateway } || _edition.Profile is not { } profile || RealtimeChatChoice() is not null) return null;
        ChatPluginPreferences preferences;
        try { preferences = _state.ReadChatPluginPreferences(profile); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
        var selector = new ComboBox { Header = L.Text("Execution"), SelectedIndex = -1,
            ItemsSource = new[] { L.Text("Default"), L.Text("Client"), L.Text("Hosted") } };
        AutomationProperties.SetName(selector, L.Text("Execution"));
        selector.SelectedIndex = (int)preferences.Execution;
        var restoring = false;
        selector.SelectionChanged += (_, _) =>
        {
            if (restoring || !Current() || selector.SelectedIndex < 0) return;
            try
            {
                var next = _state.ReadChatPluginPreferences(profile) with { Execution = (ChatPluginExecution)selector.SelectedIndex };
                _state.SaveChatPluginPreferences(profile, next);
                preferences = next;
                if (_chatPluginPreview is { Catalog: not null } preview && IsCurrent(preview)) preview.SetPreferences(next);
                NotifyChatPluginPreviewChanged();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                SetStatus(Problem(error));
                restoring = true;
                selector.SelectedIndex = (int)preferences.Execution;
                restoring = false;
            }
        };
        Refresh();
        return (HostedChatExecutionCard("Plugins", selector), Refresh);

        bool Current() => !_closed && CanChangeConnection && route == ActiveChatRoute && profile == _edition.Profile;
        void Refresh() => selector.IsEnabled = Current();
    }

    private async Task<(IReadOnlyDictionary<string, SkillDraft> Skills, IReadOnlyList<ChatMcpServer> Servers, JsonArray? Hosted)> CaptureChatPluginsAsync(
        ChatRun run, string profile, CancellationToken token, string chat, TurnSelection turn, Action<string> progress, Action<string> notice)
    {
        Dictionary<string, SkillDraft> skills = new(StringComparer.Ordinal);
        List<ChatMcpServer> servers = [];
        if (run.Route.Target is not (ChatTarget.Gateway or ChatTarget.Direct)) return (skills, servers, null);
        var scope = new ChatPluginScope(profile, chat, run.AgentKey);
        var selection = _chatPluginSelections.GetValueOrDefault(scope) ?? new();
        var preferences = _state.ReadChatPluginPreferences(profile);
        var hasInstalledSelection = preferences.EnabledIds is { Length: > 0 };
        if (run.Definition is null && !hasInstalledSelection) return (skills, servers, null);
        progress(L.Text("AgentPluginsLoading"));
        var catalog = _chatPluginPreview is { Catalog: { } loaded } preview && preview.Scope == scope && preview.Route.Target == run.Route.Target &&
            ReferenceEquals(preview.Definition, run.Definition) ? loaded
            : await ReadChatPluginCatalogAsync(profile, run.Definition, run.Route.Target, hasInstalledSelection, token);
        var packages = catalog.ClientPlugins(run.Route.Target, preferences);
        foreach (var plugin in packages)
            foreach (var (id, skill) in selection.Skills(plugin)) skills.TryAdd(id, skill);
        var pending = packages.SelectMany(plugin => selection.Servers(plugin).Select(item => item.Value)).ToArray();
        if (pending.Length > ClientChatPlugin.EndpointLimit) throw new ClientFailure("A turn supports at most 32 plugin MCP endpoints.");
        var options = ProjectChatMcpOptions(run.Route, turn.Options, run.Clock, turn, run.Definition);
        var includeResources = options.ResourceRead.Allows("client");
        foreach (var server in pending)
        {
            var entry = DescribeChatPluginMcp(server);
            if (options.ForRoute(run.Route.Target, run.Route.Protocol, server, true) == McpExecution.Client)
                entry = await DiscoverChatPluginMcpAsync(entry, includeResources, token);
            if (entry.ClientDiscoveryFailed) notice(L.Text("AgentPluginMcpUnavailable", server.Title));
            else servers.Add(entry);
        }
        token.ThrowIfCancellationRequested();
        var hosted = await Task.Run(() => catalog.HostedPluginsAsync(run.Route.Target, preferences, token), token);
        return (skills, servers, hosted);
    }
}

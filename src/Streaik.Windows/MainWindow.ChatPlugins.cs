using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private sealed record ChatPluginScope(string Profile, string Chat, string Agent);
    private sealed class ChatPluginPreview(ChatPluginScope scope, AgentChatRoute route, AppAgentDefinition definition, ClientChatPluginSelection selection)
    {
        public ChatPluginScope Scope { get; } = scope;
        public AgentChatRoute Route { get; } = route;
        public AppAgentDefinition Definition { get; } = definition;
        public ClientChatPluginSelection Selection { get; } = selection;
        public ClientChatPlugin[]? Packages { get; set; }
        public Dictionary<Guid, ChatMcpServer> Entries { get; } = [];
        public HashSet<Guid> ClientIds { get; set; } = [];
        public CancellationTokenSource? Request { get; set; }
        public string? Error { get; set; }

        public IEnumerable<(string PluginId, string Name, McpServer Server)> ActiveServers() => (Packages ?? [])
            .SelectMany(plugin => Selection.Servers(plugin).Select(item => (plugin.Id, item.Key, item.Value)));
        public IEnumerable<(string PluginId, string PluginName, string Key, SkillDraft Skill)> ActiveSkills() => (Packages ?? [])
            .SelectMany(plugin => Selection.Skills(plugin).Select(item => (plugin.Id, plugin.Name, item.Key, item.Value)));
    }

    private readonly Dictionary<ChatPluginScope, ClientChatPluginSelection> _chatPluginSelections = [];
    private readonly Dictionary<(string Plugin, string? Skill), Button> _agentPluginBadges = [];
    private ChatPluginPreview? _chatPluginPreview;
    private event Action? ChatPluginPreviewChanged;

    private ChatPluginScope? CurrentChatPluginScope() => !_closed && !_connecting && _agentMode && _edition.Profile is { } profile &&
        _selectedAgentKey is { } agent ? new(profile, _conversation.Id, agent) : null;

    private void RefreshChatPluginPreview(AgentChatRoute? route)
    {
        var target = route?.Target;
        var scope = CurrentChatPluginScope();
        var definition = scope is null ? null : SelectedAgentDefinition;
        if (_preferences.ToolChoice == ChatToolChoice.None || target is not (ChatTarget.Gateway or ChatTarget.Direct) || definition is null)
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
        if (scope is null || !AgentPluginArchives.HasClientArchives(definition, target!.Value)) return;
        var preview = _chatPluginPreview = new(scope, route!.Value, definition!, _chatPluginSelections.GetValueOrDefault(scope) ?? new());
        _ = LoadChatPluginPreviewAsync(preview);
    }

    private bool IsCurrent(ChatPluginPreview preview) => ReferenceEquals(preview, _chatPluginPreview) && _preferences.ToolChoice != ChatToolChoice.None &&
        preview.Scope == CurrentChatPluginScope() && preview.Route == ActiveChatRoute && ReferenceEquals(preview.Definition, SelectedAgentDefinition);

    private async Task LoadChatPluginPreviewAsync(ChatPluginPreview preview)
    {
        using var request = preview.Request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var token = request.Token;
        bool Current() => !token.IsCancellationRequested && IsCurrent(preview);
        try
        {
            var packages = await Task.Run(() => ClientChatPlugin.ReadAsync(preview.Definition, preview.Route.Target, token), token);
            if (!Current()) return;
            preview.Request = null;
            preview.Packages = packages;
            NotifyChatPluginPreviewChanged();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is ClientFailure or IOException or JsonException or UnauthorizedAccessException)
        {
            if (Current()) { preview.Error = error.Message; NotifyChatPluginPreviewChanged(); }
        }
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
            var includeResources = ResourceReadSettings.ForAgent(preview.Definition).Allows("client");
            try
            {
                foreach (var entry in discover)
                {
                    if (token.IsCancellationRequested || !IsCurrent(preview)) return;
                    var refreshed = await DiscoverChatPluginMcpAsync(entry, includeResources, token);
                    if (token.IsCancellationRequested || !IsCurrent(preview)) return;
                    preview.Entries[entry.Server.Id] = refreshed;
                    if (!refreshed.ClientDiscoveryFailed) NotifyChatPluginPreviewChanged();
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally { if (ReferenceEquals(preview.Request, request)) preview.Request = null; }
        }
    }

    private static async Task<ChatMcpServer> DiscoverChatPluginMcpAsync(ChatMcpServer entry, bool includeResources, CancellationToken token)
    {
        try
        {
            var discovery = await entry.Connection.DiscoverAsync(token, includeResources);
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
                if (preview.Selection.IsEnabled(plugin.Id) && !preview.Selection.IsPartial(plugin.Id))
                    items[(plugin.Id, null)] = (plugin.Name, Icon.PlugConnected);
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

    private bool RemoveAgentPluginBadge((string Plugin, string? Skill) key) => _chatPluginPreview is { } preview &&
        ChangeChatPlugin(preview, selection => key.Skill is { } skill
            ? selection.DisableItem(key.Plugin, ClientPluginItemKind.Skill, skill) : selection.SetEnabled(key.Plugin, false));

    private (StackPanel Panel, Action Refresh)? BuildChatPluginSettings()
    {
        if (_chatPluginPreview is not { } preview || !IsCurrent(preview)) return null;
        var panel = new StackPanel { Spacing = 8 };
        panel.Loaded += (_, _) => { ChatPluginPreviewChanged += Draw; Draw(); };
        panel.Unloaded += (_, _) => ChatPluginPreviewChanged -= Draw;
        Draw();
        return (panel, () =>
        {
            foreach (var toggle in panel.Children.OfType<ToggleSwitch>()) toggle.IsEnabled = CanChangeConnection && IsCurrent(preview);
        });

        void Draw()
        {
            panel.Children.Clear();
            if (!IsCurrent(preview)) return;
            if (preview.Error is { } error) { panel.Children.Add(Caption(error)); return; }
            if (preview.Packages is null) { panel.Children.Add(Caption(L.Text("AgentPluginsLoading"))); return; }
            foreach (var plugin in preview.Packages)
            {
                var enabled = preview.Selection.IsEnabled(plugin.Id);
                var toggle = LabelSwitch(plugin.Name, enabled);
                toggle.IsEnabled = CanChangeConnection;
                if (preview.Selection.IsPartial(plugin.Id)) toggle.Header = L.Text("PluginPartiallyActive");
                toggle.Toggled += (_, _) =>
                {
                    if (toggle.IsOn != enabled) ChangeChatPlugin(preview, selection => selection.SetEnabled(plugin.Id, toggle.IsOn));
                };
                panel.Children.Add(toggle);
            }
        }
    }

    private async Task<(IReadOnlyDictionary<string, SkillDraft> Skills, IReadOnlyList<ChatMcpServer> Servers)> CaptureClientPluginsAsync(
        ChatRun run, string profile, CancellationToken token)
    {
        Dictionary<string, SkillDraft> skills = new(StringComparer.Ordinal);
        List<ChatMcpServer> servers = [];
        if (run.AgentKey is not { } agent || !AgentPluginArchives.HasClientArchives(run.Definition, run.Route.Target)) return (skills, servers);
        var scope = new ChatPluginScope(profile, _conversation.Id, agent);
        var selection = _chatPluginSelections.GetValueOrDefault(scope) ?? new();
        SetChatProgress(L.Text("AgentPluginsLoading"));
        var packages = _chatPluginPreview is { Packages: { } loaded } preview && preview.Scope == scope && preview.Route.Target == run.Route.Target &&
            ReferenceEquals(preview.Definition, run.Definition) ? loaded
            : await Task.Run(() => ClientChatPlugin.ReadAsync(run.Definition, run.Route.Target, token), token);
        foreach (var plugin in packages)
            foreach (var (id, skill) in selection.Skills(plugin)) skills.TryAdd(id, skill);
        var pending = packages.SelectMany(plugin => selection.Servers(plugin).Select(item => item.Value)).ToArray();
        if (pending.Length > ClientChatPlugin.EndpointLimit) throw new ClientFailure("A turn supports at most 32 plugin MCP endpoints.");
        var includeResources = ResourceReadSettings.ForAgent(run.Definition).Allows("client");
        foreach (var server in pending)
        {
            var entry = DescribeChatPluginMcp(server);
            if (ChatMcpExecution(run.Route, server, fromPlugin: true) == McpExecution.Client)
                entry = await DiscoverChatPluginMcpAsync(entry, includeResources, token);
            if (entry.ClientDiscoveryFailed) SetStatus(L.Text("AgentPluginMcpUnavailable", server.Title));
            else servers.Add(entry);
        }
        token.ThrowIfCancellationRequested();
        return (skills, servers);
    }
}

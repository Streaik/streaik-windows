using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    internal const Icon ModelContextIcon = Icon.Connector;
    private readonly McpLibrary _mcpLibrary;
    private readonly HttpClient _mcpHttp = IEditionSession.CreateRemoteClient();
    private readonly Dictionary<string, Dictionary<Guid, ChatMcpServer>> _mcpSelections = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]?> _mcpArtwork = new(StringComparer.Ordinal);
    private Action? _leaveMcpPage, _refreshMcpPage;
    private IEditionSession McpEdition => _edition;
    private string McpProfile => _edition.Profile ?? "local";

    private Uri[] McpRegistrySources(out string? issue)
    {
        issue = null;
        var urls = McpEdition.McpHostRegistries.ToList();
        try { if (McpRegistrySettings.Load() is { } url) urls.Add(url); }
        catch (ClientFailure error) { issue = error.Message; }
        return urls.DistinctBy(url => url.AbsoluteUri, StringComparer.Ordinal).ToArray();
    }

    private FrameworkElement BuildModelContextPage(TextBlock heading)
    {
        var catalog = new ModelContextView(this, heading, null, null, _lifetime.Token);
        _leaveMcpPage = catalog.Dispose;
        _refreshMcpPage = catalog.Reload;
        return CenterColumn(catalog.Root, 1120);
    }

    private void AddModelContextSubmenu(MenuFlyout menu)
    {
        AddComposerContextMenu(menu, "ModelContext", ModelContextIcon, ShowModelContextPickerAsync, Choices, leading: McpComposerActions);

        IEnumerable<MenuFlyoutItem> Choices()
        {
            var chat = _conversation.Id;
            var profile = McpProfile;
            bool Current() => CanChangeConnection && !_closed && _page == "chat" && _conversation.Id == chat && McpProfile == profile;
            if (!Current() || ActiveChatRoute is not { Target: ChatTarget.Gateway or ChatTarget.Direct }) yield break;
            McpServer[] installed;
            try { installed = _mcpLibrary.Read(profile); }
            catch (ClientFailure) { yield break; }
            var enabled = SelectedChatMcp(chat).Select(entry => entry.Server.Remote.Endpoint)
                .Concat(ConnectedChatPluginMcp().Select(item => item.Entry.Server.Remote.Endpoint)).ToHashSet(StringComparer.Ordinal);
            foreach (var server in installed)
            {
                if (enabled.Contains(server.Remote.Endpoint) || _mcpDiscovering.ContainsKey((chat, server.Id)) || McpCredentialIssue(server) is not null) continue;
                var item = new MenuFlyoutItem { Text = server.Title, Icon = FluentIconOf(ModelContextIcon) };
                item.Click += async (_, _) =>
                {
                    if (!Current() || SelectedChatMcp(chat).Any(entry => entry.Server.Id == server.Id)) return;
                    try { await ConnectChatMcpAsync(chat, server, Current, _lifetime.Token); }
                    catch (ClientFailure error) { if (Current()) SetStatus(error.Message); }
                    catch (OperationCanceledException) { }
                };
                yield return item;
            }
        }
    }

    private static void AddComposerContextMenu(MenuFlyout menu, string title, Icon? icon, Func<Task>? open,
        Func<IEnumerable<MenuFlyoutItem>> choices, Func<bool>? available = null, Func<IEnumerable<MenuFlyoutItemBase>>? leading = null)
    {
        MenuFlyoutItem OpenItem(string label, Icon? glyph)
        {
            var item = new MenuFlyoutItem { Icon = glyph is { } mark ? FluentIconOf(mark) : null }.Localize(MenuFlyoutItem.TextProperty, label);
            if (open is not null) item.Click += async (_, _) => await open();
            return item;
        }

        var index = menu.Items.Count;
        menu.Items.Add(OpenItem(title, icon));
        menu.Opening += (_, _) =>
        {
            var shortcuts = choices().ToArray();
            if (shortcuts.Length == 0 && leading is null)
            {
                var direct = OpenItem(title, icon);
                direct.Visibility = open is null || available?.Invoke() == false ? Visibility.Collapsed : Visibility.Visible;
                menu.Items[index] = direct;
                return;
            }
            var submenu = new MenuFlyoutSubItem { Icon = icon is { } mark ? FluentIconOf(mark) : null }.Localize(MenuFlyoutSubItem.TextProperty, title);
            if (leading is not null)
            {
                foreach (var action in leading()) submenu.Items.Add(action);
                if (shortcuts.Length > 0 || open is not null) submenu.Items.Add(new MenuFlyoutSeparator());
            }
            foreach (var shortcut in shortcuts) submenu.Items.Add(shortcut);
            if (open is not null) submenu.Items.Add(OpenItem("MoreEllipsis", Icon.MoreHorizontal));
            menu.Items[index] = submenu;
        };
    }

    private async Task ShowModelContextPickerAsync()
    {
        if (!CanShowSettings || !CanChangeConnection || _page != "chat") return;
        var content = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch };
        using var catalog = new ModelContextView(this, null, _conversation.Id, content, _lifetime.Token);
        content.Content = catalog.Root;
        await ShowSettingsDialogAsync(L.Text("ModelContext"), content, 800, 560);
    }

    private bool ManagedMcp(McpServer server) => server.UseAppAccount && server.Values.Count == 0 && server.ExtraHeaders.Length == 0
        && McpCatalog.AcceptsManagedBearer(server.Remote.Headers) && McpCatalog.Endpoint(server.Remote.Endpoint) is { } endpoint
        && McpEdition.IsManagedMcp(endpoint);

    private string? McpCredentialIssue(McpServer server)
    {
        if (ManagedMcp(server)) return server.Remote.RequiresEntra && _edition.Profile is null ? "Sign in with Microsoft." : null;
        if (server.Remote.RequiresEntra) return "Microsoft MCP authentication is unavailable.";
        try { McpCatalog.ResolveHeaders(server); return null; }
        catch (ClientFailure) { return "Credentials needed"; }
    }

    private async Task CheckMcpAsync(McpServer server, CancellationToken lifetime)
    {
        if (McpCredentialIssue(server) is { } issue) throw new ClientFailure(issue);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        request.CancelAfter(TimeSpan.FromSeconds(18));
        var profile = _edition.Profile;
        try
        {
            await McpConnection.CheckAsync(_mcpHttp, server, ManagedMcp(server) && profile is not null ? async token =>
            {
                var bearer = await McpEdition.AcquireMcpBearerAsync(new Uri(server.Remote.Endpoint), token);
                if (_edition.Profile != profile || _closed || _connecting) throw new ClientFailure("Microsoft sign-in changed.");
                return bearer;
            } : null, request.Token);
        }
        catch (OperationCanceledException) when (!lifetime.IsCancellationRequested) { throw new ClientFailure("The MCP connection timed out."); }
        catch (Exception error) when (error is HttpRequestException or JsonException or IOException)
        { throw new ClientFailure("Could not connect to the MCP server."); }
    }

    private async Task<byte[]?> LoadMcpArtworkAsync(McpIcon[] icons, string theme, CancellationToken token)
    {
        foreach (var icon in icons.Where(i => i.Theme == theme).Concat(icons.Where(i => i.Theme is null)).Take(3))
        {
            token.ThrowIfCancellationRequested();
            if (_mcpArtwork.TryGetValue(icon.Url, out var cached)) { if (cached is not null) return cached; continue; }
            if (McpCatalog.WebUrl(icon.Url) is not { IsLoopback: false } url || url.HostNameType != UriHostNameType.Dns
                || !url.Host.Contains('.') || url.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)) continue;
            byte[]? bytes = null;
            using var request = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
            request.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                using var response = await _mcpHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, request.Token);
                if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType is "image/png" or "image/jpeg" or "image/webp" or "image/x-icon" or "image/vnd.microsoft.icon")
                    bytes = await McpCatalog.ReadBodyAsync(response.Content, 96 * 1024, request.Token);
            }
            catch (Exception error) when (error is HttpRequestException or IOException or ClientFailure or OperationCanceledException) { token.ThrowIfCancellationRequested(); }
            if (_mcpArtwork.Count >= 64) _mcpArtwork.Clear();
            _mcpArtwork[icon.Url] = bytes;
            if (bytes is not null) return bytes;
        }
        return null;
    }

    private sealed class ModelContextView : IDisposable
    {
        private readonly MainWindow _host;
        private readonly string? _conversation;
        private readonly ContentControl? _dialog;
        private readonly CancellationTokenSource _lifetime;
        private readonly CancellationToken _token;
        private readonly NavigationView _tabs;
        private readonly TextBox _search;
        private readonly Button _add, _refresh, _more;
        private readonly TextBlock _message, _status;
        private readonly ItemsRepeater _cards;
        private readonly ScrollViewer _scroll;
        private readonly Registry[] _sources;
        private readonly string? _registryConfigurationError;
        private readonly Dictionary<string, string> _chosen = new(StringComparer.Ordinal);
        private McpListing[] _catalog = [];
        private Dictionary<string, McpListing> _byEndpoint = new(StringComparer.Ordinal);
        private McpServer[] _installed = [];
        private string? _profile, _libraryError, _operation;
        private bool _loading, _started, _editing;
        internal Grid Root { get; }
        private bool RegistryTab => SelectedFilter(_tabs) == "registry";
        private bool Active => !_token.IsCancellationRequested && !_host._closed && (_conversation is { } id
            ? _host._page == "chat" && _host._conversation.Id == id : _host._page == "mcp");
        private bool Editable => Active && !_host._connecting && _profile == _host.McpProfile && _libraryError is null;

        private sealed class Registry(Uri url)
        {
            internal readonly Uri Url = url;
            internal readonly List<McpListing> Items = [];
            internal readonly HashSet<string> Cursors = new(StringComparer.Ordinal);
            internal string? Next;
            internal bool Failed;
        }

        internal ModelContextView(MainWindow host, TextBlock? heading, string? conversation, ContentControl? dialog, CancellationToken lifetime)
        {
            _host = host;
            _conversation = conversation;
            _dialog = dialog;
            _lifetime = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            _token = _lifetime.Token;
            _sources = host.McpRegistrySources(out _registryConfigurationError).Select(url => new Registry(url)).ToArray();

            Root = new Grid { Padding = heading is null ? new(0, 4, 0, 0) : new(20, 16, 20, 12), RowSpacing = 8 };
            for (int i = 0; i < 7; i++) Root.RowDefinitions.Add(new() { Height = i == 5 ? new(1, GridUnitType.Star) : GridLength.Auto });
            _add = IconButton(L.Ref("AddByURL"), Icon.Add, async (_, _) => await EditAsync(null, false));
            _refresh = IconButton(L.Ref("RefreshRegistry"), Icon.ArrowClockwise, async (_, _) => await LoadRegistryAsync(reset: true));
            var toolbar = new Grid { ColumnSpacing = 8 };
            toolbar.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            toolbar.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            _search = new TextBox {  MinWidth = 0 }.Localize(TextBox.PlaceholderTextProperty, "Search6d7a3");
            _search.Localize(AutomationProperties.NameProperty, "SearchMCPServers");
            _tabs = FilterTabs(L.Ref("ModelContext"), new[] { ("installed", "Installed"), ("registry", "Registry") });
            if (heading is not null)
            {
                _add.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
                heading.VerticalAlignment = VerticalAlignment.Center;
                toolbar.Children.Add(heading);
                var actions = ProtocolActions("ModelContextProtocolWebsite", "ModelContextProtocolSpecification", "https://modelcontextprotocol.io/", _refresh, _add);
                Grid.SetColumn(actions, 1);
                toolbar.Children.Add(actions);
            }
            else
            {
                Grid.SetColumn(_refresh, 1);
                toolbar.Children.Add(_refresh);
                _add.VerticalAlignment = VerticalAlignment.Center;
                _tabs.PaneFooter = _add;
            }
            _message = LiveText();
            _status = LiveText();
            _scroll = host.CatalogScroll("Model Context", McpCard.MeasureHeight(), out _cards, "McpCardTemplate", 2);
            _more = new Button {  HorizontalAlignment = HorizontalAlignment.Center }.Localize(ContentControl.ContentProperty, "LoadMore");
            _more.Click += async (_, _) => await LoadRegistryAsync();
            Place(Root, toolbar, 0); Place(Root, _search, 1); Place(Root, _tabs, 2);
            Place(Root, _message, 3); Place(Root, _status, 4); Place(Root, _scroll, 5); Place(Root, _more, 6);
            _search.TextChanged += (_, _) => Render(resetScroll: true);
            _tabs.SelectionChanged += async (_, _) =>
            {
                _operation = null;
                Render(resetScroll: true);
                if (RegistryTab && !_started) await LoadRegistryAsync();
            };
            Reload();
            if (conversation is not null) _tabs.SelectedItem = _tabs.MenuItems[1];
            Root.Loaded += async (_, _) => { if (!_started && _sources.Length != 0) await LoadRegistryAsync(); };
        }

        internal void Reload()
        {
            if (!Active) return;
            var profile = _host.McpProfile;
            if (profile != _profile) _operation = null;
            _profile = profile;
            try { _installed = _host._mcpLibrary.Read(profile); _libraryError = null; }
            catch (ClientFailure error) { _installed = []; _libraryError = error.Message; }
            Render();
        }

        private async Task LoadRegistryAsync(bool reset = false)
        {
            if (!Active || _loading || _sources.Length == 0) return;
            _loading = true;
            _operation = null;
            Render();
            var sources = _sources.Where(source => reset || !_started || source.Next is not null).ToArray();
            _started = true;
            try
            {
                await Task.WhenAll(sources.Select(async source =>
                {
                    using var request = CancellationTokenSource.CreateLinkedTokenSource(_token);
                    request.CancelAfter(TimeSpan.FromSeconds(12));
                    try
                    {
                        var page = await McpCatalog.ReadAsync(_host._mcpHttp, source.Url, reset ? null : source.Next, request.Token);
                        if (!Active) return;
                        if (reset) { source.Items.Clear(); source.Cursors.Clear(); }
                        source.Items.AddRange(page.Servers.Take(Math.Max(0, 4000 - source.Items.Count)));
                        source.Next = source.Items.Count < 4000 && page.NextCursor is { } next && source.Cursors.Add(next) && source.Cursors.Count < 100 ? next : null;
                        source.Failed = false;
                    }
                    catch (Exception error) when (error is HttpRequestException or JsonException or IOException or ClientFailure or OperationCanceledException)
                    { source.Failed = !_token.IsCancellationRequested; }
                }));
                if (!Active) return;
                _byEndpoint = new(StringComparer.Ordinal);
                var noTransport = new HashSet<string>(StringComparer.Ordinal);
                var result = new List<McpListing>();
                foreach (var listing in _sources.SelectMany(source => source.Items))
                {
                    var remotes = listing.Remotes.Where(remote => _byEndpoint.TryAdd(remote.Endpoint, listing)).ToArray();
                    if (remotes.Length != 0 || listing.Remotes.Length == 0 && noTransport.Add(listing.Name))
                        result.Add(listing with { Remotes = remotes });
                }
                _catalog = result.ToArray();
            }
            finally { _loading = false; if (Active) Render(); }
        }

        private void Render(bool resetScroll = false)
        {
            if (!Active) return;
            var registry = RegistryTab;
            var terms = _search.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            bool Match(params string?[] fields) => terms.All(term => fields.Any(field => field?.Contains(term, StringComparison.OrdinalIgnoreCase) == true));
            var cards = registry
                ? _catalog.Where(item => Match([item.Title, item.Name, item.Description, .. item.Remotes.Select(remote => remote.Endpoint)])).Select(RegistryCard).ToArray()
                : _installed.Select(server => (Server: server, Listing: server.Listing ?? _byEndpoint.GetValueOrDefault(server.Remote.Endpoint)))
                    .Where(item => Match(item.Server.Title, item.Server.Remote.Endpoint, item.Listing?.Title, item.Listing?.Name, item.Listing?.Description))
                    .Select(item => InstalledCard(item.Server, item.Listing)).ToArray();
            _cards.ItemsSource = cards;
            _add.IsEnabled = Editable && !_editing;
            _refresh.Visibility = registry && _sources.Length != 0 ? Visibility.Visible : Visibility.Collapsed;
            _refresh.IsEnabled = !_loading;
            _more.Visibility = registry && _sources.Any(source => source.Next is not null) ? Visibility.Visible : Visibility.Collapsed;
            _more.IsEnabled = !_loading;
            Show(_message, _libraryError ?? (registry ? _registryConfigurationError ?? (_sources.Length == 0 ? "No registry configured. You can still add a server by URL."
                : _loading ? "Loading MCP servers…" : _sources.Any(source => source.Failed) ? L.Text("CouldNotLoadTheMCPRegistry") : Empty("No servers in the registry."))
                : Empty("No MCP servers installed.")));
            Show(_status, _operation);
            if (resetScroll) _scroll.ChangeView(null, 0, null, disableAnimation: true);

            string? Empty(string fallback) => cards.Length != 0 ? null : terms.Length == 0 ? fallback : "No matching MCP servers.";
        }

        private McpCardData InstalledCard(McpServer server, McpListing? listing)
        {
            var issue = _host.McpCredentialIssue(server);
            return new(server.Title, listing, issue, () =>
            {
                var actions = Actions();
                actions.Children.Add(CopyButton(server.Remote.Endpoint));
                actions.Children.Add(IconButton(L.Ref("Edit523b1", server.Title), Icon.Edit, async (_, _) => await EditAsync(server, false)));
                actions.Children.Add(IconButton(L.Ref("Remove", server.Title), Icon.Delete, (_, _) => Remove(server.Id)));
                AddLinks(actions, listing);
                return (_conversation is { } chat ? SelectionSwitch(chat, server, issue is null) : null, actions);
            }, _host.LoadMcpArtworkAsync);
        }

        private McpCardData RegistryCard(McpListing item) => new(item.Title, item,
            item.Remotes.Length == 0 ? "No compatible Streamable HTTP endpoint" : null, () =>
            {
                var header = _conversation is not null ? new Grid { VerticalAlignment = VerticalAlignment.Center } : null;
                var body = new StackPanel { Spacing = 4 };
                var actions = Actions();
                var preferred = item.Remotes.FirstOrDefault(remote => McpCatalog.AcceptsManagedBearer(remote.Headers) && _host.McpEdition.IsManagedMcp(new(remote.Endpoint)))
                    ?? item.Remotes.FirstOrDefault();
                if (item.Remotes.Length > 1)
                {
                    var picker = new ComboBox { ItemsSource = item.Remotes.Select(remote => remote.Endpoint).ToArray(),
                        HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        SelectedItem = _chosen.GetValueOrDefault(item.Name) ?? preferred?.Endpoint };
                    AutomationProperties.SetName(picker, L.Text("ServerURLFor", item.Title));
                    picker.SelectionChanged += (_, _) =>
                    {
                        if (picker.SelectedItem is not string url) return;
                        _chosen[item.Name] = url;
                        Populate(item.Remotes.First(remote => remote.Endpoint == url));
                    };
                    body.Children.Add(picker);
                    preferred = item.Remotes.FirstOrDefault(remote => remote.Endpoint == picker.SelectedItem as string) ?? preferred;
                }
                body.Children.Add(actions);
                Populate(preferred);
                return (header, body);

                void Populate(McpRemote? remote)
                {
                    actions.Children.Clear();
                    header?.Children.Clear();
                    if (remote is not null)
                    {
                        var installed = _installed.FirstOrDefault(server => server.Remote.Endpoint == remote.Endpoint);
                        if (header is not null && _conversation is { } chat && installed is not null)
                            header.Children.Add(SelectionSwitch(chat, installed, _host.McpCredentialIssue(installed) is null));
                        actions.Children.Add(CopyButton(remote.Endpoint));
                        actions.Children.Add(installed is null
                            ? IconButton(L.Ref("Installbd624", item.Title), Icon.Add, async (_, _) => await InstallAsync(item, remote))
                            : IconButton(L.Ref("Remove", item.Title), Icon.Delete, (_, _) => Remove(installed.Id)));
                    }
                    AddLinks(actions, item);
                }
            }, _host.LoadMcpArtworkAsync);

        private ToggleSwitch SelectionSwitch(string chat, McpServer server, bool ready)
        {
            bool Selected() => _host._mcpSelections.TryGetValue(chat, out var ids) && ids.ContainsKey(server.Id);
            var toggle = new ToggleSwitch { OnContent = null, OffContent = null, MinWidth = 0 };
            AutomationProperties.SetName(toggle, L.Text("UseInThisConversation", server.Title));
            var changing = false;
            void Sync()
            {
                if (changing) return;
                toggle.IsOn = Selected();
                toggle.IsEnabled = Editable && (ready || Selected()) && !_host._mcpDiscovering.ContainsKey((chat, server.Id));
            }
            Sync();
            toggle.Loaded += (_, _) => { _host.ChatMcpSelectionChanged += Sync; Sync(); };
            toggle.Unloaded += (_, _) => _host.ChatMcpSelectionChanged -= Sync;
            toggle.Toggled += async (_, _) =>
            {
                if (changing || toggle.IsOn == Selected()) return;
                changing = true;
                toggle.IsEnabled = false;
                try
                {
                    if (!Editable) return;
                    if (!toggle.IsOn) { _host.RemoveChatMcp(chat, server.Id); Report(null); return; }
                    var profile = _profile;
                    Report($"Connecting to {server.Title}…");
                    await _host.ConnectChatMcpAsync(chat, server, () => Editable && profile == _profile && _installed.Contains(server), _token);
                    Report(null);
                }
                catch (ClientFailure error) { Report(error.Message); }
                catch (OperationCanceledException) when (_token.IsCancellationRequested) { }
                finally { changing = false; Sync(); }
            };
            return toggle;
        }

        private async Task InstallAsync(McpListing listing, McpRemote remote)
        {
            if (!Editable || _editing) return;
            var candidate = new McpServer(Guid.NewGuid(), listing.Title, remote, listing with { Remotes = [] }, [], []);
            if (!_host.ManagedMcp(candidate) && (remote.RequiresEntra || McpCatalog.Fields(remote.Headers, candidate.Values).Any(field => !field.Fixed)))
                await EditAsync(candidate, true);
            else Save(candidate);
        }

        private async Task EditAsync(McpServer? server, bool installing)
        {
            if (!Editable || _editing || (_dialog is null && !_host.CanShowSettings)) return;
            _editing = true;
            _profile = _host.McpProfile;
            var profile = _profile;
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_token);
            var title = installing ? "Install MCP server" : server is null ? "Add MCP server" : "Edit MCP server";
            void CloseEditor()
            {
                if (_dialog is not null) { if (Active) _dialog.Content = Root; }
                else _host._settingsDialog?.Hide();
                lifetime.Cancel();
            }
            var editor = _host.BuildMcpEditor(server, title, _dialog is not null,
                () => Editable && profile == _profile, candidate => Save(candidate, inlineError: true), CloseEditor, lifetime.Token);
            if (_dialog is not null)
            {
                _dialog.Content = editor;
                // The ContentDialog cannot host a nested dialog. The editor owns its own cancellation on exit.
                await WaitForCloseAsync(lifetime.Token);
            }
            else await _host.ShowSettingsDialogAsync(title, editor, 570, 450);
            lifetime.Cancel();
            _editing = false;
            if (Active) Render();

            static async Task WaitForCloseAsync(CancellationToken token)
            {
                try { await Task.Delay(Timeout.Infinite, token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            }
        }

        private bool Save(McpServer server, bool inlineError = false)
        {
            if (!Editable || _profile is null) return false;
            try
            {
                if (!_host.ManagedMcp(server) && !server.Remote.RequiresEntra) McpCatalog.ResolveHeaders(server);
                if (server.Remote.RequiresEntra && _host.McpCredentialIssue(server) is { } issue) throw new ClientFailure(issue);
                var old = _installed.FirstOrDefault(item => item.Id == server.Id);
                _installed = _host._mcpLibrary.Change(_profile, items => [.. items.Where(item => item.Id != server.Id), server]);
                if (old is not null) ForgetSelection(server.Id);
                _operation = null;
                Render();
                return true;
            }
            catch (ClientFailure error) when (!inlineError) { Report(error.Message); return false; }
        }

        private void Remove(Guid id)
        {
            if (!Editable || _editing || _profile is null) return;
            try
            {
                _installed = _host._mcpLibrary.Change(_profile, items => items.Where(item => item.Id != id).ToArray());
                ForgetSelection(id);
                _operation = null;
                Render();
            }
            catch (ClientFailure error) { Report(error.Message); }
        }

        private void ForgetSelection(Guid id)
        {
            foreach (var chat in _host._mcpSelections.Keys.ToArray()) _host.RemoveChatMcp(chat, id);
        }
        private void Report(string? message) { if (Active) { _operation = message; Show(_status, message); } }
        public void Dispose() { _lifetime.Cancel(); _lifetime.Dispose(); }

        private static StackPanel Actions() => new() { Orientation = Orientation.Horizontal, Spacing = 2, HorizontalAlignment = HorizontalAlignment.Right };
        private static TextBlock LiveText()
        {
            var text = BodyText("");
            AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Polite);
            return text;
        }
        private static void Show(TextBlock text, string? message)
        {
            text.Text = message ?? "";
            text.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
        }
        private Button CopyButton(string endpoint) => IconButton(L.Ref("CopyServerURL"), Icon.Copy, (_, _) =>
        {
            try { var text = new DataPackage(); text.SetText(endpoint); Clipboard.SetContent(text); Report("URL copied."); }
            catch (Exception error) when (error is COMException or UnauthorizedAccessException) { Report("Could not copy the URL."); }
        });

        private void AddLinks(StackPanel actions, McpListing? listing)
        {
            Add(listing?.Website, "Website", Icon.Globe);
            Add(listing?.Repository, "Repository", Icon.Link);
            void Add(string? value, string label, Icon icon)
            {
                if (McpCatalog.WebUrl(value) is not { } url) return;
                actions.Children.Add(IconButton(label, icon, async (_, _) =>
                {
                    try { if (!await Launcher.LaunchUriAsync(url)) Report($"Could not open the {label.ToLowerInvariant()}."); }
                    catch (Exception error) when (error is COMException or UnauthorizedAccessException) { Report("Could not open the link."); }
                }));
            }
        }
    }
}

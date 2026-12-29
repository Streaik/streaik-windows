using System.Net.Http;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private const Icon SkillsIcon = Icon.BookOpen;
    private ComposerSkills? _composerSkills;

    // Keep only badge labels and IDs in memory; reading the full local library on every prompt change is unnecessary.
    private sealed class ComposerSkills(string profile, StreaikApi gateway)
    {
        public string Profile { get; } = profile;
        public StreaikApi Gateway { get; } = gateway;
        public (Guid Id, string Name)[] Local { get; private set; } = [];
        public string[] Providers { get; set; } = [];
        public Dictionary<string, string> ProviderNames { get; } = new(StringComparer.Ordinal);
        public HashSet<string> RequestedNames { get; } = new(StringComparer.Ordinal);

        public void SetLocal(IReadOnlyList<LocalSkill> local) => Local = local.Where(skill => skill.Enabled)
            .Select(skill => (skill.Id, skill.Current.Draft.Name)).OrderBy(skill => skill.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    private ComposerSkills? ComposerSkillsFor(AgentChatRoute? route)
    {
        if (_edition.Profile is not { } profile || _edition.Gateway is not { } gateway)
        {
            _composerSkills = null;
            return null;
        }
        if (_composerSkills is { } previous && (previous.Profile != profile || !ReferenceEquals(previous.Gateway, gateway)))
            _composerSkills = null;
        if (_agentMode || route?.Target != ChatTarget.Gateway) return null;
        if (_composerSkills is { } current) return current;

        var skills = _composerSkills = new(profile, gateway);
        try { skills.SetLocal(_state.ReadSkills(profile)); }
        catch (Exception error) when (error is ClientFailure or IOException or UnauthorizedAccessException) { }
        try { skills.Providers = _state.ReadChatSkillPreferences(profile, gateway.SkillGatewayScope).SelectedIds(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return skills;
    }

    private async Task LoadComposerSkillNamesAsync(ComposerSkills skills)
    {
        var ids = skills.Providers.Concat(FavoriteProviderSkills(skills.Gateway.SkillGatewayScope))
            .Where(id => !skills.ProviderNames.ContainsKey(id) && skills.RequestedNames.Add(id)).ToArray();
        if (ids.Length == 0) return;
        try
        {
            var found = await skills.Gateway.SelectedSkillsAsync(ids, _lifetime.Token);
            if (_closed || !ReferenceEquals(skills, _composerSkills)) return;
            foreach (var skill in found) skills.ProviderNames.TryAdd(skill.Id, skill.Name);
            RefreshComposerMetadata(ActiveChatRoute);
        }
        catch (Exception error) when (error is ClientFailure or HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            // Prefer the persisted ID to hiding a skill that the user may want to deactivate.
        }
    }

    private IEnumerable<string> FavoriteProviderSkills(string scope)
    {
        foreach (var key in Favorites.Skills)
        {
            string?[]? fields;
            try { fields = JsonSerializer.Deserialize<string?[]>(key); }
            catch (JsonException) { continue; }
            if (fields is [string id, string gatewayScope] && gatewayScope == scope && OpenAIShellSkills.TryCentralId(id, out _, out _))
                yield return id;
        }
    }

    private static bool CanPickChatSkills(AgentChatRoute? route) => route is { Target: ChatTarget.Gateway or ChatTarget.Direct };

    private void AddSkillsSubmenu(MenuFlyout menu)
    {
        AddComposerContextMenu(menu, "Skills", SkillsIcon, ShowChatSkillsPickerAsync, Choices, () => CanPickChatSkills(ActiveChatRoute));

        IEnumerable<MenuFlyoutItem> Choices()
        {
            var chat = _conversation.Id;
            var route = ActiveChatRoute;
            var skills = ComposerSkillsFor(route);
            bool Current() => !_closed && _page == "chat" && CanChangeConnection && _conversation.Id == chat && route == ActiveChatRoute
                && skills is not null && ReferenceEquals(skills, ComposerSkillsFor(route));
            if (skills is null || !Current() || Favorites.Skills.Count == 0) yield break;
            var local = ReadLocalFavorites(skills.Profile);
            _ = LoadComposerSkillNamesAsync(skills);
            var options = local.Select(skill => (Id: (Guid?)skill.Id, Remote: (string?)null, Name: skill.Current.Draft.Name))
                .Concat(FavoriteProviderSkills(skills.Gateway.SkillGatewayScope).Where(id => !skills.Providers.Contains(id) && skills.ProviderNames.ContainsKey(id))
                    .Select(id => (Id: (Guid?)null, Remote: (string?)id, Name: skills.ProviderNames[id])));
            foreach (var (id, remote, name) in options.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                var item = new MenuFlyoutItem { Text = name, Icon = FluentIconOf(SkillsIcon) };
                item.Click += (_, _) =>
                {
                    if (!Current()) return;
                    try
                    {
                        if (id is { } localId) skills.SetLocal(_state.ChangeSkills(skills.Profile, items => LocalSkills.SetEnabled(items, localId, true)));
                        else if (remote is not null) SaveProviderSkill(skills, remote, true);
                        RefreshComposerMetadata(ActiveChatRoute);
                    }
                    catch (Exception error) when (error is ClientFailure or IOException or UnauthorizedAccessException)
                    { SetStatus(Problem(error)); }
                };
                yield return item;
            }
        }

        LocalSkill[] ReadLocalFavorites(string profile)
        {
            try { return _state.ReadSkills(profile).Where(skill => !skill.Enabled && Favorites.Skills.Contains(CatalogFavorites.SkillKey(skill.Id))).ToArray(); }
            catch (Exception error) when (error is ClientFailure or IOException or UnauthorizedAccessException) { return []; }
        }
    }

    private ChatSkillPreferences SaveProviderSkill(ComposerSkills skills, string id, bool enabled)
    {
        var scope = skills.Gateway.SkillGatewayScope;
        var value = _state.ReadChatSkillPreferences(skills.Profile, scope);
        var selected = value.SelectedIds();
        var next = value with { RemoteSkillIds = enabled ? selected.Append(id).Distinct(StringComparer.Ordinal).ToArray()
            : selected.Where(item => item != id).ToArray() };
        _state.SaveChatSkillPreferences(skills.Profile, scope, next);
        skills.Providers = next.SelectedIds();
        return next;
    }

    private bool RemoveComposerSkill(Guid? local, string? provider)
    {
        if (ComposerSkillsFor(ActiveChatRoute) is not { } skills || _preferences.ToolChoice == ChatToolChoice.None) return false;
        try
        {
            if (local is { } id)
                skills.SetLocal(_state.ChangeSkills(skills.Profile, items => LocalSkills.SetEnabled(items, id, false)));
            else if (provider is not null)
                SaveProviderSkill(skills, provider, false);
            else return false;
            return true;
        }
        catch (Exception error) when (error is ClientFailure or IOException or UnauthorizedAccessException)
        {
            SetStatus(L.Text("WindowsCouldNotDeactivateTheSkill"));
            return false;
        }
    }

    private void UpdateComposerLocalSkills(string profile, IReadOnlyList<LocalSkill> local)
    {
        if (_closed || _composerSkills is not { } skills || skills.Profile != profile) return;
        skills.SetLocal(local);
        RefreshComposerMetadata(ActiveChatRoute);
    }

    private (FrameworkElement Panel, Action Refresh)? BuildChatSkillExecution(AgentChatRoute? route)
    {
        if (ComposerSkillsFor(route) is not { } skills) return null;
        var scope = skills.Gateway.SkillGatewayScope;
        var ready = true;
        SkillExecution execution;
        try { execution = _state.ReadChatSkillPreferences(skills.Profile, scope).Execution; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { ready = false; execution = SkillExecution.Default; }
        var selector = new ComboBox { Header = L.Text("Execution"), SelectedIndex = -1,
            ItemsSource = new[] { L.Text("Default"), L.Text("Client"), L.Text("Hosted") } };
        AutomationProperties.SetName(selector, L.Text("Execution"));
        selector.SelectedIndex = (int)execution;
        var restoring = false;
        selector.SelectionChanged += (_, _) =>
        {
            if (restoring || !Current() || selector.SelectedIndex < 0) return;
            try
            {
                var previous = _state.ReadChatSkillPreferences(skills.Profile, scope);
                var next = (SkillExecution)selector.SelectedIndex;
                _state.SaveChatSkillPreferences(skills.Profile, scope, previous with { Execution = next });
                execution = next;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                SetStatus(Problem(error));
                restoring = true;
                selector.SelectedIndex = (int)execution;
                restoring = false;
            }
        };
        Refresh();
        return (HostedChatExecutionCard("Skills", selector), Refresh);

        bool Current() => ready && !_closed && CanChangeConnection && route == ActiveChatRoute && ReferenceEquals(skills, ComposerSkillsFor(route));
        void Refresh() => selector.IsEnabled = Current();
    }

    private static Border SkillPickerCard(FrameworkElement content) => new()
    {
        Style = (Style)Application.Current.Resources["CatalogCardStyle"], Padding = new(12), Child = content
    };

    private async Task ShowChatSkillsPickerAsync()
    {
        var route = ActiveChatRoute;
        if (!CanShowSettings || !CanChangeConnection || _page != "chat" || !CanPickChatSkills(route)) return;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var (panel, refresh) = BuildChatSkillsPicker(_edition.Profile, route, lifetime.Token);
        _refreshSettingsConnectionActions = refresh;
        try { await ShowSettingsDialogAsync(L.Text("Skills"), panel, 660, 540); }
        finally { lifetime.Cancel(); _refreshSettingsConnectionActions = null; }
    }

    private (FrameworkElement Panel, Action Refresh) BuildChatSkillsPicker(string? profile, AgentChatRoute? route, CancellationToken token)
    {
        var panel = new Grid { RowSpacing = 8 };
        for (var index = 0; index < 4; index++) panel.RowDefinitions.Add(new() { Height = index == 3 ? new(1, GridUnitType.Star) : GridLength.Auto });
        var chat = _conversation.Id;
        var composer = ComposerSkillsFor(route);
        var gateway = composer?.Gateway;
        var preferences = new ChatSkillPreferences();
        IReadOnlyList<LocalSkill> local = [];
        var central = new Dictionary<string, CentralSkill>(StringComparer.Ordinal);
        var search = new TextBox().Localize(TextBox.PlaceholderTextProperty, "Search6d7a3");
        search.Localize(AutomationProperties.NameProperty, "SearchSkills");
        var tabs = FilterTabs(L.Ref("SkillSources"), SkillSourceTabs.Take(2));
        var results = new StackPanel { Spacing = 8 };
        var scroll = SettingsScroll(results);
        var empty = SkillsStatus();
        var progress = SkillsStatus();
        var feedback = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = true };
        var retry = new Button {  Visibility = Visibility.Collapsed }.Localize(ContentControl.ContentProperty, "RetryProviderSkills");
        var initialized = false;
        var loading = false;
        var status = new StackPanel { Spacing = 4, Children = { feedback, progress, retry, empty } };
        Place(panel, search, 0); Place(panel, tabs, 1); Place(panel, status, 2); Place(panel, scroll, 3);
        search.TextChanged += (_, _) => Filter();
        tabs.SelectionChanged += (_, _) => Filter();
        retry.Click += async (_, _) => await LoadCentralAsync();
        panel.Loaded += (_, _) => { ChatPluginPreviewChanged += Render; Render(); };
        panel.Unloaded += (_, _) => ChatPluginPreviewChanged -= Render;
        panel.Loaded += async (_, _) =>
        {
            if (initialized || token.IsCancellationRequested) return;
            try { local = profile is null ? _guestSkills : _state.ReadSkills(profile); }
            catch (Exception error) when (error is ClientFailure or IOException or UnauthorizedAccessException)
            { Report("Windows could not read the local skills library."); }
            if (gateway is not null && profile is not null)
            {
                try { preferences = _state.ReadChatSkillPreferences(profile, gateway.SkillGatewayScope); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { Report("Windows could not read chat skill settings."); }
            }
            initialized = true;
            Refresh();
            if (gateway is not null) await LoadCentralAsync();
            else Render();
        };
        return (panel, Refresh);

        bool Active() => !token.IsCancellationRequested && !_closed && _page == "chat" && chat == _conversation.Id
            && profile == _edition.Profile && route == ActiveChatRoute;
        bool Current() => initialized && Active() && CanChangeConnection && composer is not null && ReferenceEquals(composer, ComposerSkillsFor(route));

        void Refresh() => Render();
        void Filter()
        {
            Render();
            scroll.ChangeView(null, 0, null, disableAnimation: true);
        }

        void Report(string message) { feedback.Message = message; feedback.IsOpen = true; }

        void UpdateProviderBadges()
        {
            if (!Active() || composer is not { } skills || !ReferenceEquals(skills, ComposerSkillsFor(route))) return;
            skills.Providers = preferences.SelectedIds();
            foreach (var id in skills.Providers.Concat(FavoriteProviderSkills(skills.Gateway.SkillGatewayScope)))
                if (central.TryGetValue(id, out var skill)) skills.ProviderNames[id] = skill.Name;
            RefreshComposerMetadata(ActiveChatRoute);
        }

        async Task LoadCentralAsync()
        {
            if (gateway is null || loading || !Active()) return;
            loading = true;
            progress.Text = L.Text("LoadingProviderSkills");
            progress.Visibility = Visibility.Visible;
            retry.Visibility = Visibility.Collapsed;
            if (feedback.Message == L.Text("CouldNotLoadProviderSkills")) feedback.IsOpen = false;
            Render();
            try
            {
                string? cursor = null;
                var seen = new HashSet<string>(StringComparer.Ordinal);
                do
                {
                    var page = await gateway.ListSkillsAsync(cursor, token);
                    token.ThrowIfCancellationRequested();
                    foreach (var item in page.Skills)
                        if (OpenAIShellSkills.TryCentralId(item.Id, out _, out _)) central[item.Id] = item;
                    cursor = page.NextCursor;
                    if (cursor is not null && !seen.Add(cursor)) throw new ClientFailure("The gateway repeated a skills cursor.");
                } while (cursor is not null);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (error is ClientFailure or HttpRequestException or IOException or JsonException or OperationCanceledException)
            {
                if (!token.IsCancellationRequested)
                {
                    Report(L.Text("CouldNotLoadProviderSkills"));
                    retry.Visibility = Visibility.Visible;
                }
            }
            finally
            {
                loading = false;
                if (!token.IsCancellationRequested)
                {
                    progress.Visibility = Visibility.Collapsed;
                    Render();
                    UpdateProviderBadges();
                }
            }
        }

        void Render()
        {
            if (!Active()) return;
            var favoritesOnly = SelectedFilter(tabs) == "favorites";
            bool Show(string key) => !favoritesOnly || Favorites.Skills.Contains(key);
            var words = search.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            bool Matches(string text) => words.All(word => text.Contains(word, StringComparison.OrdinalIgnoreCase));
            results.Children.Clear();
            if (!favoritesOnly && _chatPluginPreview is { } preview && IsCurrent(preview))
                foreach (var (id, name, key, skill) in preview.ActiveSkills())
                    if (Matches($"{name}\n{skill.Name}\n{skill.Description}"))
                        Add($"{name} · {skill.Name}", skill.Description, true,
                            enabled => !enabled && ChangeChatPlugin(preview, selection => selection.DisableItem(id, ClientPluginItemKind.Skill, key)),
                            allowed: () => CanChangeConnection && Active() && IsCurrent(preview));
            foreach (var skill in local.OrderBy(item => item.Current.Draft.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                var draft = skill.Current.Draft;
                var key = CatalogFavorites.SkillKey(skill.Id);
                if (Show(key) && Matches($"{draft.Name}\n{draft.Description}\nlocal:{skill.Id}"))
                    Add(draft.Name, draft.Description, skill.Enabled, enabled =>
                    {
                        try { local = _state.ChangeSkills(profile!, items => LocalSkills.SetEnabled(items, skill.Id, enabled)); }
                        catch (Exception error) when (error is ClientFailure or IOException or UnauthorizedAccessException)
                        { Report("Windows could not update the local skill."); return false; }
                        UpdateComposerLocalSkills(profile!, local);
                        return true;
                    }, key);
            }
            var selected = preferences.SelectedIds().ToHashSet(StringComparer.Ordinal);
            if (gateway is not null)
            {
                var scope = gateway.SkillGatewayScope;
                foreach (var item in central.Values.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase))
                {
                    var key = CatalogFavorites.SkillKey(item.Id, scope);
                    if (Show(key) && Matches($"{item.Name}\n{item.Description}\n{item.Id}"))
                        Add(item.Name, item.Description, selected.Contains(item.Id), enabled => SetCentralEnabled(item.Id, enabled), key,
                            ProviderDirectory.Find(item.Id.Split('/')[0]));
                }
                // Selected entries remain removable even when the gateway no longer lists them.
                if (!loading)
                    foreach (var missing in selected.Where(id => !central.ContainsKey(id) && Matches(id) && Show(CatalogFavorites.SkillKey(id, scope))))
                        Add(missing, "This skill is not available in the current gateway catalog.", true, enabled =>
                    {
                        if (!SetCentralEnabled(missing, enabled)) return false;
                        search.Focus(FocusState.Programmatic);
                        Render();
                        return true;
                    }, CatalogFavorites.SkillKey(missing, scope));
            }
            SetStatusText(empty, results.Children.Count != 0 || !initialized || loading || retry.Visibility == Visibility.Visible ? null
                : L.Text(words.Length != 0 ? "NoMatchingSkills" : favoritesOnly ? "NoFavoriteSkillsYet" : "NoSkillsFound"));
        }

        bool SetCentralEnabled(string id, bool enabled)
        {
            try { preferences = SaveProviderSkill(composer!, id, enabled); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { Report("Windows could not save chat skill settings."); return false; }
            UpdateProviderBadges();
            return true;
        }

        void Add(string name, string detail, bool enabled, Func<bool, bool> change, string? key = null,
            ProviderProfile? provider = null, Func<bool>? allowed = null)
        {
            var toggle = LabelSwitch(name, enabled);
            toggle.IsEnabled = allowed?.Invoke() ?? Current();
            toggle.OnContent = toggle.OffContent = null;
            toggle.VerticalAlignment = VerticalAlignment.Center;
            var rollback = false;
            toggle.Toggled += (_, _) =>
            {
                if (rollback || !(allowed?.Invoke() ?? Current())) return;
                if (change(toggle.IsOn)) return;
                rollback = true;
                toggle.IsOn = !toggle.IsOn;
                rollback = false;
            };
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            var mark = new Grid { Width = 32, Height = 32, VerticalAlignment = VerticalAlignment.Center };
            var fallback = FluentIconOf(SkillsIcon);
            mark.Children.Add(fallback);
            if (provider is not null)
                mark.Children.Add(new ProviderLogo(provider, loaded => fallback.Visibility = loaded ? Visibility.Collapsed : Visibility.Visible, 20, 0));
            row.Children.Add(mark);
            var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { SettingsHeading(name) } };
            if (!string.IsNullOrWhiteSpace(detail)) text.Children.Add(Caption(detail));
            Grid.SetColumn(text, 1);
            row.Children.Add(text);
            if (key is not null)
            {
                var favorite = FavoriteButtons.CreateCardToggle(name, new(Favorites.Skills.Contains(key), value =>
                {
                    if (!Active()) return;
                    SetFavorite(FavoriteKind.Skill, key, value);
                    if (value) UpdateProviderBadges();
                    else if (SelectedFilter(tabs) == "favorites") { search.Focus(FocusState.Programmatic); Render(); }
                }));
                Grid.SetColumn(favorite, 2);
                row.Children.Add(favorite);
            }
            Grid.SetColumn(toggle, 3);
            row.Children.Add(toggle);
            results.Children.Add(SkillPickerCard(row));
        }
    }

    private async Task<ChatSkillTurn?> CaptureChatSkillsAsync(AgentChatRoute route, string profile, CancellationToken token,
        IReadOnlyDictionary<string, SkillDraft>? packaged = null, AppAgentDefinition? agent = null,
        TurnSelection? selection = null, Action<string>? progress = null, Action<string>? notice = null)
    {
        if (route.Target is not (ChatTarget.Gateway or ChatTarget.Direct)) return null;
        var gateway = _edition.Gateway;
        var agentMode = selection?.AgentMode ?? _agentMode;
        var discovery = agentMode ? McpSearchSettings.SkillDiscoveryForAgent(agent ?? (selection is null ? SelectedAgentDefinition : selection.Agent))
            : (selection?.Options ?? ChatMcpOptions).WithAgentDefaults(DefaultChatAgent).SkillDiscovery;
        var discover = discovery is { Enabled: true, Hosted: false };
        var configured = !agentMode && route.Target == ChatTarget.Gateway && gateway is not null;
        if (!configured && !discover) return packaged is { Count: > 0 }
            ? ChatSkillTurn.Create(SkillExecution.Client, [], [], gateway, packaged: packaged) : null;
        var preferences = configured ? _state.ReadChatSkillPreferences(profile, gateway!.SkillGatewayScope) : null;
        IReadOnlyList<LocalSkill> local;
        try { local = _state.ReadSkills(profile); }
        catch (Exception error) when (error is ClientFailure or IOException or UnauthorizedAccessException)
        {
            (notice ?? SetStatus)(L.Text("WindowsCouldNotReadTheLocalSkillLibraryThisTurnWillNotUseLocalSki"));
            local = [];
        }
        var ids = preferences?.SelectedIds() ?? [];
        if (ids.Length > 0) (progress ?? SetChatProgress)("Loading selected skills…");
        var central = configured ? await gateway!.SelectedSkillsAsync(ids, token) : [];
        // When discovery is enabled outside the existing configured-skill route, don't alter the configured skill set.
        return ChatSkillTurn.Create(preferences?.Execution ?? SkillExecution.Client, local, central, gateway, discover,
            discover ? (goal, skills, ct) => RankSkillDiscoveryAsync(route, discovery.Model, goal, skills, ct) : null,
            includeConfigured: configured, packaged: packaged);
    }
}

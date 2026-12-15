using System.Net.Http;
using System.Text.Json;
using CommunityToolkit.WinUI.Controls;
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
        var ids = skills.Providers.Where(id => !skills.ProviderNames.ContainsKey(id) && skills.RequestedNames.Add(id)).ToArray();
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

    private bool RemoveComposerSkill(Guid? local, string? provider)
    {
        if (ComposerSkillsFor(ActiveChatRoute) is not { } skills || _preferences.ToolChoice == ChatToolChoice.None) return false;
        try
        {
            if (local is { } id)
                skills.SetLocal(_state.ChangeSkills(skills.Profile, items => LocalSkills.SetEnabled(items, id, false)));
            else if (provider is not null)
            {
                var scope = skills.Gateway.SkillGatewayScope;
                var preferences = _state.ReadChatSkillPreferences(skills.Profile, scope);
                var ids = preferences.SelectedIds().Where(id => id != provider).ToArray();
                _state.SaveChatSkillPreferences(skills.Profile, scope, preferences with { RemoteSkillIds = ids });
                skills.Providers = ids;
            }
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

    private (FrameworkElement Panel, Action Refresh) BuildChatSkillsSettings(string? profile, AgentChatRoute? route, CancellationToken token)
    {
        var panel = SettingsPanel(L.Ref("Skills"));
        var supported = !_agentMode && route?.Target == ChatTarget.Gateway;
        var gateway = supported ? _edition.Gateway : null;
        var preferences = new ChatSkillPreferences();
        IReadOnlyList<LocalSkill> local = [];
        var central = new Dictionary<string, CentralSkill>(StringComparer.Ordinal);
        var search = new TextBox().Localize(TextBox.PlaceholderTextProperty, "Search6d7a3");
        search.Localize(AutomationProperties.NameProperty, "SearchSkills");
        var controls = new StackPanel { Spacing = 8 };
        var results = new StackPanel { Spacing = 4 };
        var empty = BodyText("");
        var progress = BodyText(L.Ref("LoadingSkills"));
        var feedback = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = true };
        var retry = new Button {  Visibility = Visibility.Collapsed }.Localize(ContentControl.ContentProperty, "RetryProviderSkills");
        ComboBox? execution = null;
        var initialized = false;
        var loading = false;
        var restoring = false;
        if (gateway is not null && profile is not null)
        {
            execution = new ComboBox { ItemsSource = new[] { "Default", "Client", "Hosted" }, SelectedIndex = 0 };
            execution.Localize(AutomationProperties.NameProperty, "Execution");
            var card = new SettingsCard {  Content = execution }.Localize(SettingsCard.HeaderProperty, "Execution");
            card.SizeChanged += (_, args) => card.ContentAlignment = args.NewSize.Width < 340
                ? ContentAlignment.Vertical : ContentAlignment.Right;
            controls.Children.Add(card);
            execution.SelectionChanged += (_, _) =>
            {
                if (restoring || !Current() || execution.SelectedIndex < 0) return;
                if (!Save(preferences with { Execution = (SkillExecution)execution.SelectedIndex }))
                {
                    restoring = true;
                    execution.SelectedIndex = (int)preferences.Execution;
                    restoring = false;
                }
            };
        }
        else if (_chatPluginPreview is null) panel.Children.Add(BodyText(supported ? L.Text("ConnectToAGatewayToEnableSkills")
            : L.Text("ChatSkillsAreAvailableOnlyOnGatewayChatRoutes")));
        panel.Children.Add(controls);
        panel.Children.Add(search);
        panel.Children.Add(feedback);
        panel.Children.Add(progress);
        panel.Children.Add(retry);
        panel.Children.Add(results);
        panel.Children.Add(empty);
        progress.Visibility = Visibility.Collapsed;
        search.TextChanged += (_, _) => Render();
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
                if (execution is not null) execution.SelectedIndex = (int)preferences.Execution;
            }
            initialized = true;
            Refresh();
            if (gateway is not null) await LoadCentralAsync();
            else Render();
        };
        Refresh();
        return (panel, Refresh);

        bool Current() => initialized && !token.IsCancellationRequested && !_closed && CanChangeConnection && supported
            && profile is not null && gateway is not null && profile == _edition.Profile && ReferenceEquals(gateway, _edition.Gateway)
            && route == ActiveChatRoute && !_agentMode;

        void Refresh()
        {
            var enabled = Current();
            if (execution is not null) execution.IsEnabled = enabled;
            foreach (var toggle in results.Children.OfType<ToggleSwitch>())
                toggle.IsEnabled = toggle.Tag is Func<bool> allowed ? allowed() : enabled;
        }

        bool Save(ChatSkillPreferences next)
        {
            try { _state.SaveChatSkillPreferences(profile!, gateway!.SkillGatewayScope, next); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { Report("Windows could not save chat skill settings."); return false; }
            preferences = next;
            UpdateProviderBadges();
            return true;
        }

        void Report(string message) { feedback.Message = message; feedback.IsOpen = true; }

        void UpdateProviderBadges()
        {
            if (ComposerSkillsFor(ActiveChatRoute) is not { } skills || skills.Profile != profile || !ReferenceEquals(skills.Gateway, gateway)) return;
            skills.Providers = preferences.SelectedIds();
            foreach (var id in skills.Providers)
                if (central.TryGetValue(id, out var skill)) skills.ProviderNames[id] = skill.Name;
            RefreshComposerMetadata(ActiveChatRoute);
        }

        async Task LoadCentralAsync()
        {
            if (gateway is null || loading || token.IsCancellationRequested) return;
            loading = true;
            progress.Text = L.Text("LoadingProviderSkills");
            progress.Visibility = Visibility.Visible;
            retry.Visibility = Visibility.Collapsed;
            if (feedback.Message == "Could not load provider skills.") feedback.IsOpen = false;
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
            var words = search.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            bool Matches(string text) => words.All(word => text.Contains(word, StringComparison.OrdinalIgnoreCase));
            results.Children.Clear();
            if (_chatPluginPreview is { } preview && IsCurrent(preview))
                foreach (var (id, name, key, skill) in preview.ActiveSkills())
                    if (Matches($"{name}\n{skill.Name}\n{skill.Description}"))
                        Add($"{name} · {skill.Name}", skill.Description, true,
                            enabled => !enabled && ChangeChatPlugin(preview, selection => selection.DisableItem(id, ClientPluginItemKind.Skill, key)),
                            () => CanChangeConnection && !token.IsCancellationRequested && IsCurrent(preview));
            foreach (var skill in local.OrderBy(item => item.Current.Draft.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                var draft = skill.Current.Draft;
                if (Matches($"{draft.Name}\n{draft.Description}\nlocal:{skill.Id}"))
                    Add(draft.Name, $"Local · {draft.Description}", skill.Enabled, enabled =>
                    {
                        try { local = _state.ChangeSkills(profile!, items => LocalSkills.SetEnabled(items, skill.Id, enabled)); }
                        catch (Exception error) when (error is ClientFailure or IOException or UnauthorizedAccessException)
                        { Report("Windows could not update the local skill."); return false; }
                        UpdateComposerLocalSkills(profile!, local);
                        return true;
                    });
            }
            var selected = preferences.SelectedIds().ToHashSet(StringComparer.Ordinal);
            foreach (var item in central.Values.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase))
                if (Matches($"{item.Name}\n{item.Description}\n{item.Id}"))
                    Add(item.Name, $"{item.Id} · {item.Description}", selected.Contains(item.Id), enabled =>
                        SetCentralEnabled(item.Id, enabled));
            // Keep a way to turn off a previously selected skill while its catalog is unavailable.
            if (!loading)
                foreach (var missing in selected.Where(id => !central.ContainsKey(id) && Matches(id)))
                    Add(missing, "This skill is not available in the current gateway catalog.", true, enabled =>
                    {
                        if (!SetCentralEnabled(missing, enabled)) return false;
                        Render();
                        return true;
                    });
            empty.Visibility = results.Children.Count == 0 && !loading && retry.Visibility != Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
            empty.Text = words.Length == 0 ? L.Text("NoSkillsFound") : L.Text("NoMatchingSkills");
        }

        bool SetCentralEnabled(string id, bool enabled) => Save(preferences with
        {
            RemoteSkillIds = enabled ? [.. preferences.SelectedIds(), id] : preferences.SelectedIds().Where(value => value != id).ToArray()
        });

        void Add(string name, string detail, bool enabled, Func<bool, bool> change, Func<bool>? allowed = null)
        {
            var toggle = LabelSwitch(name, enabled);
            toggle.Tag = allowed;
            toggle.IsEnabled = allowed?.Invoke() ?? Current();
            ToolTipService.SetToolTip(toggle, detail);
            var rollback = false;
            toggle.Toggled += (_, _) =>
            {
                if (rollback || !(allowed?.Invoke() ?? Current())) return;
                if (change(toggle.IsOn)) return;
                rollback = true;
                toggle.IsOn = !toggle.IsOn;
                rollback = false;
            };
            results.Children.Add(toggle);
        }
    }

    private async Task<ChatSkillTurn?> CaptureChatSkillsAsync(AgentChatRoute route, string profile, CancellationToken token,
        IReadOnlyDictionary<string, SkillDraft>? packaged = null, AppAgentDefinition? agent = null)
    {
        if (route.Target is not (ChatTarget.Gateway or ChatTarget.Direct)) return null;
        var gateway = _edition.Gateway;
        var discovery = _agentMode ? McpSearchSettings.SkillDiscoveryForAgent(agent ?? SelectedAgentDefinition) : ChatMcpOptions.SkillDiscovery;
        var discover = discovery is { Enabled: true, Hosted: false };
        var configured = !_agentMode && route.Target == ChatTarget.Gateway && gateway is not null;
        if (!configured && !discover) return packaged is { Count: > 0 }
            ? ChatSkillTurn.Create(SkillExecution.Client, [], [], gateway, packaged: packaged) : null;
        var preferences = configured ? _state.ReadChatSkillPreferences(profile, gateway!.SkillGatewayScope) : null;
        IReadOnlyList<LocalSkill> local;
        try { local = _state.ReadSkills(profile); }
        catch (Exception error) when (error is ClientFailure or IOException or UnauthorizedAccessException)
        {
            SetStatus(L.Text("WindowsCouldNotReadTheLocalSkillLibraryThisTurnWillNotUseLocalSki"));
            local = [];
        }
        var ids = preferences?.SelectedIds() ?? [];
        if (ids.Length > 0) SetChatProgress("Loading selected skills…");
        var central = configured ? await gateway!.SelectedSkillsAsync(ids, token) : [];
        // When discovery is enabled outside the existing configured-skill route, don't alter the configured skill set.
        return ChatSkillTurn.Create(preferences?.Execution ?? SkillExecution.Client, local, central, gateway, discover,
            discover ? (goal, skills, ct) => RankSkillDiscoveryAsync(route, discovery.Model, goal, skills, ct) : null,
            includeConfigured: configured, packaged: packaged);
    }
}

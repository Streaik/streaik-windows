using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private string? _chatProviderProfile;
    private Dictionary<string, JsonObject> _chatProviderOptions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<NativeToolBadge, (Button Button, TextBlock Caption)> _nativeToolBadges = [];
    private Action? _refreshChatSettingsCounts;

    private void LoadChatProviderSettings(string? profile)
    {
        if (_chatProviderProfile == profile) return;
        _chatProviderOptions = profile is null ? new(StringComparer.OrdinalIgnoreCase) : _state.ReadChatProviderSettings(profile);
        _chatProviderProfile = profile;
    }

    private IReadOnlyDictionary<string, JsonObject>? ModelChatOptions(string profile, AgentChatRoute route, string[] candidates)
    {
        if (_agentMode || route.Target == ChatTarget.Agents) return null;
        LoadChatProviderSettings(profile);
        return ChatProviderSettings.WithAgentDefaults(DefaultChatAgent, _chatProviderOptions, candidates);
    }

    private IReadOnlyDictionary<string, JsonObject> ChatToolProviderOptions(IEnumerable<string> modelIds)
    {
        IReadOnlyDictionary<string, JsonObject> options = _chatProviderOptions;
        foreach (var group in modelIds.GroupBy(ChatProviderSettings.ProviderId))
            options = ChatProviderSettings.WithAgentDefaults(DefaultChatAgent, options, group.ToArray());
        return options;
    }

    private bool RefreshNativeToolBadges(AgentChatRoute? route)
    {
        IReadOnlyList<NativeToolBadge> active = [];
        if (!_agentMode && route is { Target: ChatTarget.Direct or ChatTarget.Gateway } current && _edition.Profile is { } profile)
        {
            var models = ModelChoices().Where(model => !model.SupportsChat() &&
                (current.Target != ChatTarget.Direct || Direct?.Supports(model, current.Protocol) == true)).Select(model => model.Id).ToArray();
            if (models.Length > 0)
            {
                try
                {
                    LoadChatProviderSettings(profile);
                    active = ChatProviderSettings.ToolBadges(current.Target, current.Protocol, models, ChatToolProviderOptions(models));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
        foreach (var badge in _nativeToolBadges.Keys.Except(active).ToArray())
        {
            _contextBadges.Children.Remove(_nativeToolBadges[badge].Button);
            _nativeToolBadges.Remove(badge);
        }
        foreach (var badge in active)
        {
            var brand = ProviderDirectory.Find(badge.Provider);
            var provider = brand?.Name ?? badge.Provider;
            // Native labels come from provider data, not from the required UI resources.
            var tool = L.TryText(badge.Label) ?? badge.NativeType ?? badge.Label ?? L.Text("Tool");
            var prefixed = tool.StartsWith(provider + " ", StringComparison.OrdinalIgnoreCase);
            var shortName = prefixed ? tool[(provider.Length + 1)..].TrimStart() : "";
            var label = shortName.Length > 0 ? char.ToUpper(shortName[0]) + shortName[1..] : tool;
            var removeName = prefixed ? provider + tool[provider.Length..] : $"{provider} {tool}";
            if (!_nativeToolBadges.TryGetValue(badge, out var view))
            {
                Grid? mark = null;
                if (brand is not null)
                {
                    var fallback = MetaIcon(Icon.Wrench);
                    var logo = new ProviderLogo(brand, visible => fallback.Visibility = visible ? Visibility.Collapsed : Visibility.Visible, 14, 0);
                    AutomationProperties.SetAccessibilityView(logo, AccessibilityView.Raw);
                    mark = new Grid { Children = { fallback, logo } };
                }
                view = ContextBadge(label, Icon.Wrench, () => RemoveNativeToolBadge(badge), mark, removeName);
                _nativeToolBadges.Add(badge, view);
                _contextBadges.Children.Add(view.Button);
            }
            else SetContextBadgeLabel(view.Button, view.Caption, label, removeName);
            view.Button.IsEnabled = CanChangeConnection;
        }
        return active.Count > 0;
    }

    private bool RemoveNativeToolBadge(NativeToolBadge badge)
    {
        if (_closed || _agentMode || !CanChangeConnection || !_nativeToolBadges.ContainsKey(badge)
            || _edition.Profile is not { } profile || profile != _chatProviderProfile
            || ChatProviderSettings.WithoutTool(ChatToolProviderOptions(ModelChoices().Where(model => !model.SupportsChat())
                .Select(model => model.Id)), badge) is not { } changed) return false;
        var options = new Dictionary<string, JsonObject>(_chatProviderOptions, StringComparer.OrdinalIgnoreCase)
        { [badge.Provider] = changed.GetValueOrDefault(badge.Provider) ?? new() };
        try { _state.SaveChatProviderSettings(profile, options); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            SetStatus(L.Ref("WindowsCouldNotSaveProviderSettingsTryAgain"));
            return false;
        }
        _chatProviderOptions = options;
        return true;
    }

    private async Task ShowChatSettingsTabsAsync(IReadOnlyList<ToggleSwitch> localSwitches, FrameworkElement choice, Action refreshTools)
    {
        var route = ActiveChatRoute;
        var hostedTools = new StackPanel { Spacing = 8 };
        var hostedSection = new StackPanel { Spacing = 8, Children = { hostedTools } };
        var skillExecution = BuildChatSkillExecution(route);
        if (skillExecution is { } execution) hostedSection.Children.Add(execution.Panel);
        var pluginExecution = BuildChatPluginExecution(route);
        if (pluginExecution is { } pluginFields) hostedSection.Children.Add(pluginFields.Panel);
        var tools = SectionNavigation(L.Text("ToolSections"), NavigationViewPaneDisplayMode.Left);
        tools.OpenPaneLength = 152;
        tools.IsPaneOpen = true;
        AddSection(tools, L.Text("Hosted"), SettingsScroll(hostedSection), FluentIconOf(Icon.Cloud));
        AddSection(tools, L.Text("Local"), SettingsScroll(CompactToolSwitches(localSwitches)), FluentIconOf(Icon.Desktop));
        AddSection(tools, L.Text("Choice"), SettingsScroll(choice), FluentIconOf(Icon.RadioButton));
        tools.Content = SectionContent(tools);
        var sections = new List<(string Label, FrameworkElement Panel, Icon? Icon)> { (L.Text("Tools"), tools, null) };
        NavigationViewItem? toolTab = null;
        var hostedCount = 0;
        var context = AddChatMcpSettings(sections, hostedTools, route, count =>
        {
            hostedCount = count;
            RefreshToolCounts();
        });
        if (hostedTools.Children.Count == 0 && skillExecution is null && pluginExecution is null) hostedTools.Children.Add(Caption(L.Text("NoHostedChatTools")));
        var model = !_agentMode && route?.Target is ChatTarget.Gateway or ChatTarget.Direct ? SelectedChatItem(route) : null;
        var profile = _edition.Profile;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var general = BuildGeneralChatSettings(lifetime.Token);
        sections.Insert(0, (L.Text("General"), general.Panel, null));
        var refresh = refreshTools;
        refreshTools = () =>
        {
            refresh();
            general.Refresh();
            if (skillExecution is { } fields) fields.Refresh();
            if (pluginExecution is { } settings) settings.Refresh();
        };
        _refreshSettingsConnectionActions = refreshTools;
        if (profile is not null && RealtimeChatChoice() is { } suisseModel && suisseModel.SupportsSuisseSpeech() &&
            ProviderDirectory.Form(suisseModel, "audio", "suissespeech") is { } suisseForm)
        {
            const string suisseProvider = "suissespeech";
            var editor = new ProviderSchemaEditor(suisseForm.Schema, _chatProviderOptions.GetValueOrDefault(suisseProvider) ?? new(), () => { });
            sections.Add((ModelPickerPresentation.ProviderLabel(suisseProvider), editor.View, null));
            try
            {
                await ShowSettingsDialogAsync(L.Text("Settings"), BuildSections(), 550, 420, dialog =>
                {
                    dialog.PrimaryButtonText = L.Text("Save");
                    dialog.CloseButtonText = L.Text("Cancel");
                    dialog.PrimaryButtonClick += (_, args) =>
                    {
                        if (!CanChangeConnection || _edition.Profile != profile || RealtimeChatChoice()?.Id != suisseModel.Id) { args.Cancel = true; return; }
                        var options = new Dictionary<string, JsonObject>(_chatProviderOptions, StringComparer.OrdinalIgnoreCase) { [suisseProvider] = editor.Draft };
                        try { _state.SaveChatProviderSettings(profile, options); }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                        { args.Cancel = true; SetStatus(L.Ref("WindowsCouldNotSaveProviderSettingsTryAgain")); return; }
                        _chatProviderOptions = options;
                    };
                });
            }
            finally { lifetime.Cancel(); }
            return;
        }
        if (RealtimeChatChoice() is { } liveModel && liveModel.SupportsGeminiLiveInteraction() &&
            ProviderDirectory.Form(liveModel, "audio", "google-interactions") is not null)
        {
            var (fields, read) = GoogleSpeechFields(_preferences.GoogleLiveSpeech);
            sections.Add((ModelPickerPresentation.ProviderLabel("google"), fields, null));
            try
            {
                await ShowSettingsDialogAsync(L.Text("Settings"), BuildSections(), 550, 420, dialog =>
                {
                    dialog.PrimaryButtonText = L.Text("Save");
                    dialog.CloseButtonText = L.Text("Cancel");
                    dialog.PrimaryButtonClick += (_, args) =>
                    {
                        if (!CanChangeConnection || RealtimeChatChoice()?.Id != liveModel.Id) { args.Cancel = true; return; }
                        _preferences.GoogleLiveSpeech = read();
                        SavePreferences();
                    };
                });
            }
            finally { lifetime.Cancel(); }
            return;
        }
        if (model is null || profile is null || route is not { } formRoute || ChatProviderSettings.ProviderId(model.Id) is not { } provider
            || ChatProviderForms.Find(model, "/" + formRoute.Protocol.Path()) is not { } registration)
        {
            await ShowWithoutProviderAsync();
            return;
        }

        try { LoadChatProviderSettings(profile); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            sections.Add((registration.Label, new InfoBar { IsOpen = true, IsClosable = false, Severity = InfoBarSeverity.Error,
                 }.Localize(InfoBar.MessageProperty, "WindowsCouldNotReadProviderSettingsTheSavedSettingsWereNotChanged"), null));
            await ShowWithoutProviderAsync();
            return;
        }
        var host = new ContentControl { IsTabStop = false, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var panel = new StackPanel { Spacing = 10 };
        var reset = new Button().Localize(ContentControl.ContentProperty, "Defaults");
        var feedback = new InfoBar { IsClosable = false, Severity = InfoBarSeverity.Error };
        panel.Children.Add(feedback);
        panel.Children.Add(host);
        panel.Children.Add(reset);
        sections.Add((registration.Label, panel, null));

        var gateway = route?.Target == ChatTarget.Gateway ? _edition.Gateway : null;
        var catalog = new ChatProviderSkillCatalog(
            token => Task.Run(() => _state.ReadSkills(profile), token),
            gateway is null ? null : gateway.ListSkillsAsync,
            gateway is null ? null : gateway.PrepareShellSkillAsync);
        var editorLife = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        ContentDialog? dialog = null;
        var dirty = false;
        var busy = false;
        var resetToDefault = false;
        var defaults = ChatProviderSettings.AgentOptions(DefaultChatAgent, model.Id)?.GetValueOrDefault(provider);
        bool Current() => !_closed && CanChangeConnection && !_agentMode && profile == _edition.Profile
            && ActiveChatRoute == route && SelectedChatItem(route)?.Id == model.Id;
        IChatProviderForm Create(JsonObject options) => registration.Create(new(model, options, () => { resetToDefault = false; dirty = true; Refresh(); },
            editorLife.Token, catalog, value => { busy = value; Refresh(); }));
        var form = Create(_chatProviderOptions.GetValueOrDefault(provider) ?? defaults ?? new());
        host.Content = form.View;
        reset.Click += (_, _) =>
        {
            if (!Current() || busy) return;
            editorLife.Cancel();
            editorLife.Dispose();
            editorLife = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            form = Create(defaults ?? new());
            host.Content = form.View;
            resetToDefault = true;
            dirty = true;
            feedback.IsOpen = false;
            Refresh();
        };
        _refreshSettingsConnectionActions = Refresh;
        try
        {
            await ShowSettingsDialogAsync(L.Text("Settings"), BuildSections(), 620, 545, value =>
            {
                dialog = value;
                dialog.PrimaryButtonText = L.Text("Save");
                dialog.PrimaryButtonClick += (_, args) =>
                {
                    if (!Current() || busy || !dirty) { args.Cancel = true; return; }
                    var options = new Dictionary<string, JsonObject>(_chatProviderOptions, StringComparer.OrdinalIgnoreCase);
                    if (resetToDefault) options.Remove(provider);
                    else options[provider] = (JsonObject)form.Draft.DeepClone();
                    try { _state.SaveChatProviderSettings(profile, options); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        args.Cancel = true;
                        feedback.Message = L.Text("WindowsCouldNotSaveProviderSettingsTryAgain");
                        feedback.IsOpen = true;
                        feedback.StartBringIntoView();
                        return;
                    }
                    _chatProviderOptions = options;
                };
                Refresh();
            });
        }
        finally
        {
            lifetime.Cancel();
            editorLife.Cancel();
            editorLife.Dispose();
        }

        void Refresh()
        {
            refreshTools();
            reset.IsEnabled = Current() && !busy;
            host.IsEnabled = Current();
            if (dialog is null) return;
            dialog.CloseButtonText = dirty ? L.Text("Cancel") : L.Text("Close");
            dialog.IsPrimaryButtonEnabled = Current() && dirty && !busy;
        }

        async Task ShowWithoutProviderAsync()
        {
            try { await ShowSettingsDialogAsync(L.Text("Settings"), BuildSections(), 550, 420); }
            finally { lifetime.Cancel(); }
        }

        Grid BuildSections()
        {
            NavigationViewItem? contextTab = null;
            var grid = TopSections(L.Text("ChatSettingsSections"), sections.ToArray(), unscrolledPanel: tools, configureItem: (panel, item) =>
            {
                if (panel == tools) toolTab = item;
                else if (panel == context) contextTab = item;
            });
            _refreshChatSettingsCounts = RefreshCounts;
            RefreshCounts();
            return grid;

            void RefreshCounts()
            {
                general.Refresh();
                RefreshToolCounts();
                var active = ActiveChatRoute;
                var mcpCount = active is { } current && _edition.Profile is not null
                    ? ChatMcpTurn.ConnectedServers(current.Target, current.Protocol, ProjectChatMcpOptions(current, ChatMcpOptions), SelectedChatMcp(_conversation.Id)).Length : 0;
                mcpCount += ConnectedChatPluginMcp().Count();
                SetLabel(contextTab, "ModelContext", mcpCount);
            }
        }

        void RefreshToolCounts()
        {
            var localCount = localSwitches.Count(toggle => toggle.IsOn);
            SetLabel(toolTab, "Tools", hostedCount + localCount);
        }

        static void SetLabel(NavigationViewItem? item, string resource, int count)
        {
            if (item is null) return;
            var label = L.Text(resource);
            if (count > 0) label = $"{label} ({count:N0})";
            if (Equals(item.Content, label) && AutomationProperties.GetName(item) == label) return;
            item.Content = label;
            AutomationProperties.SetName(item, label);
            ToolTipService.SetToolTip(item, label);
        }
    }
}

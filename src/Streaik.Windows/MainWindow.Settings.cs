using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using Icon = FluentIcons.Common.Icon;
#if STREAIK_BUNDLED
using RouteSetting = Streaik.Client.BundleRoute;
#else
using RouteSetting = Streaik.Client.InferenceRoute;
#endif

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private ContentDialog? _settingsDialog
    {
        get;
        set
        {
            field = value;
            CurrentRun?.Attach(!_closed && _page == "chat" && value is null);
        }
    }
    private Action? _refreshSettingsConnectionActions;

    private bool CanShowSettings => !_closed && _settingsDialog is null && Shell.XamlRoot is not null;

    private async Task ShowUserSettingsAsync()
    {
        if (!CanShowSettings) return;
        var refreshActions = new List<Action>();
        var sections = new List<(string Key, Icon Icon, FrameworkElement Content)> { ("General", Icon.Settings, BuildGeneralSettings(refreshActions)) };
#if STREAIK_BYOK
        sections.Add(("ApiKeys", Icon.Key, BuildKeySettings(refreshActions)));
#else
        sections.Add(("Account", Icon.Person, BuildAccountSettings(refreshActions)));
#endif
        sections.Add(("Routes", Icon.Globe, BuildRouteSettings(refreshActions)));
        var modelContext = BuildModelContextPreferences(refreshActions);
        sections.Add(("ModelContext", ModelContextIcon, modelContext));
        sections.Add(("Chat", Icon.Chat, BuildChatPreferences()));
        sections.Add(("Attachments", Icon.Attach, BuildAttachmentPreferences(refreshActions)));
        sections.Add(("Transcriptions", Icon.Mic, BuildTranscriptionSplitPreferences(refreshActions)));
        sections.Add(("Speech", Icon.Speaker2, BuildSpeechPreferences(refreshActions)));
        if (_appAgentCatalog.Roles.Length > 0) sections.Add(("Agents", Icon.Bot, BuildAgentSettings(refreshActions)));
        sections.Add(("Decisions", Icon.BrainCircuit, BuildDecisionSettings(refreshActions)));

        _refreshSettingsConnectionActions = () => refreshActions.ForEach(refresh => refresh());
        try
        {
            _refreshSettingsConnectionActions();
            await ShowSettingsDialogAsync("", UserSettingsSections(sections, modelContext), 650, 440,
                dialog => dialog.Localize(ContentDialog.TitleProperty, "Settings"));
        }
        finally { _refreshSettingsConnectionActions = null; }
    }

    private static NavigationView UserSettingsSections(List<(string Key, Icon Icon, FrameworkElement Content)> items, FrameworkElement unscrolledPanel)
    {
        var sections = SectionNavigation("", NavigationViewPaneDisplayMode.Left).Localize(AutomationProperties.NameProperty, "SettingsSections");
        sections.OpenPaneLength = 208;
        sections.CompactPaneLength = 48;
        sections.IsPaneOpen = true;
        foreach (var (key, icon, panel) in items)
        {
            var label = L.Ref(key);
            var item = new NavigationViewItem { Tag = panel == unscrolledPanel ? panel : SettingsScroll(panel), Icon = FluentIconOf(icon) };
            item.Localize(ContentControl.ContentProperty, label).Localize(AutomationProperties.NameProperty, label)
                .Localize(ToolTipService.ToolTipProperty, label);
            sections.MenuItems.Add(item);
        }
        sections.Content = SectionContent(sections);
        sections.SizeChanged += (_, args) =>
        {
            var compact = args.NewSize.Width < 500;
            var mode = compact ? NavigationViewPaneDisplayMode.LeftCompact : NavigationViewPaneDisplayMode.Left;
            if (sections.PaneDisplayMode == mode) return;
            sections.PaneDisplayMode = mode;
            sections.IsPaneOpen = !compact;
        };

        return sections;
    }

    private FrameworkElement BuildGeneralSettings(List<Action> refreshActions)
    {
        var general = SettingsPanel(L.Ref("General"));
        general.Children.Add(BuildStorageSetting(refreshActions));
        var languageIssue = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false }
            .Localize(InfoBar.MessageProperty, "SaveLocalSettingsFailed");
        var language = new ComboBox().Localize(AutomationProperties.NameProperty, "Language");
        language.Items.Add(new ComboBoxItem().Localize(ContentControl.ContentProperty, "UseWindowsLanguage"));
        language.Items.Add(new ComboBoxItem { Tag = UiLanguage.English, Content = "English", Language = UiLanguage.English });
        language.Items.Add(new ComboBoxItem { Tag = UiLanguage.Dutch, Content = "Nederlands", Language = UiLanguage.Dutch });
        language.Items.Add(new ComboBoxItem { Tag = UiLanguage.Spanish, Content = "Español", Language = UiLanguage.Spanish });
        var selected = UiLanguage.Normalize(_preferences.Language);
        language.SelectedItem = language.Items.OfType<ComboBoxItem>().First(item => (string?)item.Tag == selected);
        var restoring = false;
        language.SelectionChanged += (_, args) =>
        {
            if (restoring || language.SelectedItem is not ComboBoxItem item) return;
            var previous = _preferences.Language;
            _preferences.Language = item.Tag as string;
            try { _state.Save(_preferences); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                _preferences.Language = previous;
                restoring = true;
                language.SelectedItem = args.RemovedItems.FirstOrDefault();
                restoring = false;
                languageIssue.IsOpen = true;
                return;
            }
            languageIssue.IsOpen = false;
            L.Use(_preferences.Language);
            Shell.Language = L.Language;
            if (_settingsDialog is { } dialog) dialog.Language = L.Language;
            RefreshStatusLanguage();
            RefreshChatControls();
            RefreshMessageTimes();
            _refreshProviderAvailability?.Invoke();
            _refreshImagePage?.Invoke();
            _refreshVideoPage?.Invoke();
            _refreshSettingsConnectionActions?.Invoke();
        };
        general.Children.Add(PreferenceCard("Language", language));
        general.Children.Add(languageIssue);

        var theme = new ComboBox().Localize(AutomationProperties.NameProperty, "ColorMode");
        foreach (var mode in new[] { "System", "Light", "Dark" })
            theme.Items.Add(new ComboBoxItem { Tag = mode }.Localize(ContentControl.ContentProperty, mode));
        theme.SelectedItem = theme.Items.OfType<ComboBoxItem>().FirstOrDefault(item => (string?)item.Tag == _preferences.Theme) ?? theme.Items[0];
        theme.SelectionChanged += (_, _) =>
        {
            if (theme.SelectedItem is not ComboBoxItem { Tag: string value } || value == _preferences.Theme) return;
            _preferences.Theme = value;
            ApplyTheme();
            SavePreferences();
        };
        general.Children.Add(PreferenceCard("ColorMode", theme));
        general.Children.Add(BuildChatBackgroundSettings());
        return general;
    }

    private static SettingsCard PreferenceCard(string key, FrameworkElement input)
    {
        var card = new SettingsCard { Content = input }.Localize(SettingsCard.HeaderProperty, key);
        card.SizeChanged += (_, args) => card.ContentAlignment = args.NewSize.Width < 320
            ? ContentAlignment.Vertical : ContentAlignment.Right;
        return card;
    }

    private FrameworkElement BuildRouteSettings(List<Action> refreshActions)
    {
        var panel = new StackPanel { Spacing = 12 };
        var rows = new List<(RouteSetting Id, ToggleSwitch Toggle, TextBox? Url, InferenceRoute UrlRoute)>();
        var updating = false;
        (RouteSetting Id, string Label, InferenceRoute UrlRoute)[] options =
#if STREAIK_BUNDLED
            [(RouteSetting.Direct, "Direct", InferenceRoute.None), (RouteSetting.Local, "Local", InferenceRoute.None),
                (RouteSetting.Cloud, "Cloud", InferenceRoute.CloudGateway), (RouteSetting.Agents, "Agents", InferenceRoute.None)];
        BundleRouteAvailability CurrentRoutes() => _edition.BundleRoutes;
#else
            [(RouteSetting.Direct, "Direct", InferenceRoute.None), (RouteSetting.CloudGateway, "Gateway", InferenceRoute.CloudGateway),
                (RouteSetting.CloudAgents, "Agents", InferenceRoute.CloudAgents)];
        RouteAvailability CurrentRoutes() => _edition.Routes;
#endif
        foreach (var (id, label, urlRoute) in options)
        {
            var routes = CurrentRoutes();
            if ((routes.Configured & id) == 0) continue;
            var toggle = LabelSwitch(L.Ref(label), routes.Has(id));
            var row = new StackPanel { Spacing = 4 };
            row.Children.Add(toggle);
            TextBox? url = null;
            if (urlRoute != InferenceRoute.None && (_edition.Routes.Configured & urlRoute) != 0)
            {
                url = new TextBox { IsReadOnly = true,  }.Localize(TextBox.PlaceholderTextProperty, "URLUnavailable");
                url.Localize(AutomationProperties.NameProperty, "RouteUrl", L.Ref(label));
                row.Children.Add(url);
            }
            panel.Children.Add(row);
            rows.Add((id, toggle, url, urlRoute));
            toggle.Toggled += async (_, _) =>
            {
                if (updating) return;
                var current = CurrentRoutes();
                if (!CanChangeConnection || !current.CanToggle(id)) { Refresh(); return; }
                var enabled = current.Toggle(id, toggle.IsOn);
                if (enabled == current.Enabled) return;
#if STREAIK_BUNDLED
                _preferences.EnabledBundleRoutes = enabled;
                if (!toggle.IsOn && id == RouteSetting.Cloud)
                    _preferences.PreferCloudGateway = _preferences.PreferCloudAgents = false;
#else
                _preferences.EnabledRoutes = enabled;
                if (!toggle.IsOn && id == InferenceRoute.CloudGateway) _preferences.PreferCloudGateway = false;
                if (!toggle.IsOn && id == InferenceRoute.CloudAgents) _preferences.PreferCloudAgents = false;
#endif
                if (!toggle.IsOn && id == RouteSetting.Direct)
                {
                    _preferences.DirectProtocol = null;
                    if (_restoredModelRoute?.Target == ChatTarget.Direct) _restoredModelRoute = null;
                    if (_requestedAgentRoute?.Target == ChatTarget.Direct) _requestedAgentRoute = null;
                }
                SavePreferences();
                ResetWelcome();
                await ConnectAsync();
            };
        }
#if STREAIK_BYOK
        var retry = new Button {  HorizontalAlignment = HorizontalAlignment.Left }.Localize(ContentControl.ContentProperty, "RefreshConnection");
#if STREAIK_BUNDLED
        panel.Children.Add(retry);
#else
        if (rows.Any(row => row.Url is not null)) panel.Children.Add(retry);
#endif
        retry.Click += async (_, _) => await ConnectAsync();
        refreshActions.Add(() => retry.IsEnabled = CanChangeConnection);
#endif
        refreshActions.Add(Refresh);
        return panel;

        void Refresh()
        {
            updating = true;
            var routes = CurrentRoutes();
            foreach (var (id, toggle, url, urlRoute) in rows)
            {
                toggle.IsOn = routes.Has(id);
                toggle.IsEnabled = CanChangeConnection && routes.CanToggle(id);
                if (url is not null) url.Text = _edition.RouteUrl(urlRoute)?.AbsoluteUri ?? "";
            }
            updating = false;
        }
    }

    private FrameworkElement BuildChatPreferences()
    {
        var panel = new StackPanel { Spacing = 12 };
        var output = _preferences.ToolOutput;
        panel.Children.Add(Group("Context",
            Setting("System", _preferences.ShareSystemContext, value => _preferences.ShareSystemContext = value),
            Setting("User", _preferences.ShareUserContext, value => _preferences.ShareUserContext = value)));
        var dictate = new ComboBox().Localize(AutomationProperties.NameProperty, "Dictate");
        foreach (var (value, label) in new[] { (DictationMode.Windows, "WindowsDictation"), (DictationMode.Transcriptions, "Transcriptions"), (DictationMode.Off, "Off") })
            dictate.Items.Add(new ComboBoxItem { Tag = value }.Localize(ContentControl.ContentProperty, label));
        dictate.SelectedItem = dictate.Items.OfType<ComboBoxItem>().First(item => Equals(item.Tag, _preferences.Dictate));
        dictate.SelectionChanged += (_, _) =>
        {
            if (dictate.SelectedItem is not ComboBoxItem { Tag: DictationMode value } || value == _preferences.Dictate) return;
            CancelComposerDictation();
            _preferences.Dictate = value;
            SavePreferences();
            RefreshDictationControls();
        };
        panel.Children.Add(Group("Input", PreferenceCard("Dictate", dictate),
            Setting("ShowContextSize", _preferences.ShowContextSize, value => _preferences.ShowContextSize = value, refresh: true)));
        panel.Children.Add(Group("Output",
            Setting("ShowTokensPerMessage", _preferences.ShowMessageTokens, value => _preferences.ShowMessageTokens = value, refresh: true),
            Setting("ShowProviderLogo", _preferences.ShowProviderLogo, value => _preferences.ShowProviderLogo = value, refresh: true),
            Setting("ShowMetrics", _preferences.ShowMetrics, value => _preferences.ShowMetrics = value, refresh: true),
            Setting("ShowDecisions", _preferences.ShowDecisions, value => _preferences.ShowDecisions = value, refresh: true)));
        panel.Children.Add(Group("ToolOutput",
            Setting("Text", output.Text, value => output.Text = value),
            Setting("Links", output.Links, value => output.Links = value),
            Setting("Images", output.Images, value => output.Images = value),
            Setting("Audio", output.Audio, value => output.Audio = value),
            Setting("Video", output.Video, value => output.Video = value),
            Setting("Documents", output.Documents, value => output.Documents = value)));
        return panel;

        StackPanel Group(string key, params FrameworkElement[] controls)
        {
            var group = new StackPanel();
            var heading = BodyText(L.Ref(key));
            heading.Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"];
            AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
            group.Children.Add(heading);
            foreach (var control in controls) group.Children.Add(control);
            return group;
        }

        ToggleSwitch Setting(string key, bool enabled, Action<bool> update, bool refresh = false)
        {
            var toggle = LabelSwitch(L.Ref(key), enabled);
            toggle.Toggled += (_, _) =>
            {
                update(toggle.IsOn);
                SavePreferences();
                if (refresh) RefreshChatPresentation();
            };
            return toggle;
        }
    }

    private FrameworkElement BuildAttachmentPreferences(List<Action> refreshActions)
    {
        var panel = SettingsPanel(L.Ref("Attachments"));
        var uploads = LabelSwitch(L.Ref("ChatFileUploads"), _preferences.ChatFileUploadsEnabled);
        var toggle = LabelSwitch(L.Ref("ChatConvertToText"), _preferences.ConvertAttachmentsToText);
        toggle.Toggled += (_, _) =>
        {
            _preferences.ConvertAttachmentsToText = toggle.IsOn;
            SavePreferences();
        };
        var sizeLabel = new Grid { ColumnSpacing = 8 };
        sizeLabel.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        sizeLabel.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var size = Caption($"{_preferences.ChatMaxFileSizeMb} MB");
        Grid.SetColumn(size, 1);
        sizeLabel.Children.Add(BodyText(L.Ref("ChatMaximumFileSize")));
        sizeLabel.Children.Add(size);
        var slider = new Slider { Minimum = ChatAttachments.MinFileMb, Maximum = ChatAttachments.MaxFileMb,
            StepFrequency = 1, SmallChange = 1, LargeChange = 10, Value = _preferences.ChatMaxFileSizeMb }
            .Localize(AutomationProperties.NameProperty, "ChatMaximumFileSize");
        uploads.Toggled += (_, _) =>
        {
            _preferences.ChatFileUploadsEnabled = uploads.IsOn;
            Refresh();
            SaveAndRefreshChat();
        };
        slider.ValueChanged += (_, args) =>
        {
            var maxFileMb = (int)Math.Round(args.NewValue);
            if (maxFileMb == _preferences.ChatMaxFileSizeMb) return;
            _preferences.ChatMaxFileSizeMb = maxFileMb;
            size.Text = $"{maxFileMb} MB";
            SaveAndRefreshChat();
        };
        var fileSize = new StackPanel { Spacing = 2 };
        fileSize.Children.Add(sizeLabel);
        fileSize.Children.Add(slider);
        panel.Children.Add(uploads);
        panel.Children.Add(toggle);
        panel.Children.Add(fileSize);
        refreshActions.Add(Refresh);
        return panel;

        void Refresh()
        {
            uploads.IsEnabled = CanChangeConnection;
            slider.IsEnabled = CanChangeConnection && uploads.IsOn;
        }

        void SaveAndRefreshChat()
        {
            if (_statusResource is { Key: "ChatFileUploadsDisabled" or "ChatFileOverLimit" or "ChatAttachmentsOverLimit" }) SetStatus("");
            SavePreferences();
            RefreshChatControls();
        }
    }

    private FrameworkElement BuildSpeechPreferences(List<Action> refreshActions)
    {
        var toggle = LabelSwitch(L.Ref("ShowVoiceModels"), _preferences.ShowVoiceModels);
        var preview = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 84, MaxHeight = 180,
            Text = SpeechPreviewText }.Localize(TextBox.HeaderProperty, "SpeechPreview").Localize(AutomationProperties.NameProperty, "SpeechPreview");
        var language = L.Language;
        var updating = false;
        toggle.Toggled += (_, _) =>
        {
            if (!CanChangeConnection || toggle.IsOn == _preferences.ShowVoiceModels) return;
            _preferences.ShowVoiceModels = toggle.IsOn;
            if (!toggle.IsOn)
            {
                if (_speechSelection is not null) SpeechChoices();
                if (_imageModelSelection is not null) ImageModelChoices();
                if (_videoModelSelection is not null) VideoModelChoices();
                var previous = _transcriptionSettings.Model;
                if (previous is not null) TranscriptionChoice();
                if (previous != _transcriptionSettings.Model) SaveTranscriptionSettings();
            }
            SavePreferences();
            RefreshChatControls();
            _refreshSpeechPage?.Invoke();
            _refreshImagePage?.Invoke();
            _refreshVideoPage?.Invoke();
            _refreshTranscriptionPage?.Invoke();
        };
        preview.TextChanging += (_, _) =>
        {
            if (updating) return;
            var value = string.IsNullOrWhiteSpace(preview.Text) ? null : preview.Text.ReplaceLineEndings("\n");
            if (value == _preferences.SpeechPreviewText) return;
            _preferences.SpeechPreviewText = value;
            SavePreferences();
        };
        preview.LostFocus += (_, _) => RestoreDefault();
        refreshActions.Add(() =>
        {
            toggle.IsEnabled = CanChangeConnection;
            if (language == L.Language) return;
            language = L.Language;
            RestoreDefault();
        });
        return new StackPanel { Spacing = 8, Children = { toggle, preview } };

        void RestoreDefault()
        {
            if (!string.IsNullOrWhiteSpace(_preferences.SpeechPreviewText)) return;
            updating = true;
            preview.Text = SpeechPreviewText;
            updating = false;
        }
    }

    private FrameworkElement BuildDecisionSettings(List<Action> refreshActions)
    {
        var panel = new StackPanel { Spacing = 12 };
        var execution = new ComboBox().Localize(ComboBox.HeaderProperty, "Execution");
        execution.Items.Add(new ComboBoxItem().Localize(ContentControl.ContentProperty, "Client"));
        execution.Items.Add(new ComboBoxItem().Localize(ContentControl.ContentProperty, "Hosted"));
        execution.SelectedIndex = (int)_preferences.DecisionExecution;
        execution.Localize(AutomationProperties.NameProperty, "Execution");
        var route = LabelSwitch(L.Ref("RouteDecision"), _preferences.RouteDecision);
        execution.SelectionChanged += (_, _) =>
        {
            if (!CanChangeConnection || execution.SelectedIndex < 0) return;
            _preferences.DecisionExecution = (DecisionExecution)execution.SelectedIndex;
            SavePreferences();
            Refresh();
        };
        route.Toggled += (_, _) =>
        {
            if (!CanChangeConnection || _preferences.DecisionExecution != DecisionExecution.Client) return;
            _preferences.RouteDecision = route.IsOn;
            SavePreferences();
        };
        panel.Children.Add(execution);
        panel.Children.Add(route);
        refreshActions.Add(Refresh);
        return panel;

        void Refresh()
        {
            execution.IsEnabled = CanChangeConnection;
            route.IsEnabled = CanChangeConnection && _preferences.DecisionExecution == DecisionExecution.Client;
        }
    }

    private static ToggleSwitch LabelSwitch(string label, bool enabled)
    {
        var toggle = new ToggleSwitch { IsOn = enabled, OnContent = label, OffContent = label, MinWidth = 0 };
        AutomationProperties.SetName(toggle, label);
        return toggle;
    }

    private static ToggleSwitch LabelSwitch(LocalizedText label, bool enabled) => LabelSwitch("", enabled)
        .Localize(AutomationProperties.NameProperty, label).Localize(ToggleSwitch.OnContentProperty, label)
        .Localize(ToggleSwitch.OffContentProperty, label);

    private static Grid CompactToolSwitches(IReadOnlyList<ToggleSwitch> switches)
    {
        var grid = new Grid { ColumnSpacing = 8 };
        var columns = 0;
        Arrange(1);
        grid.SizeChanged += (_, args) => Arrange(args.NewSize.Width >= 380 ? 2 : 1);
        return grid;

        void Arrange(int count)
        {
            if (count == columns) return;
            columns = count;
            grid.ColumnDefinitions.Clear();
            grid.RowDefinitions.Clear();
            for (var i = 0; i < columns; i++) grid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            for (var i = 0; i < (switches.Count + columns - 1) / columns; i++) grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            foreach (var (i, toggle) in switches.Index())
            {
                Grid.SetColumn(toggle, i % columns);
                Grid.SetRow(toggle, i / columns);
                if (!grid.Children.Contains(toggle)) grid.Children.Add(toggle);
            }
        }
    }

    private async Task ShowChatSettingsAsync()
    {
        if (!CanShowSettings) return;
        var switches = new List<ToggleSwitch>();
        foreach (var plugin in LocalPlugins.All)
        {
            var toggle = LabelSwitch(plugin.LabelResource is { } key ? L.Text(key) : plugin.Label, _preferences.LocalPlugins?.Contains(plugin.Id) == true);
            toggle.Toggled += (_, _) =>
            {
                if (!CanChangeConnection) return;
                _preferences.LocalPlugins ??= [];
                if (toggle.IsOn) _preferences.LocalPlugins.Add(plugin.Id);
                else _preferences.LocalPlugins.Remove(plugin.Id);
                SavePreferences();
                RefreshChatControls();
                ChatToolPreferencesChanged?.Invoke();
            };
            switches.Add(toggle);
        }
        var (choice, refreshChoice) = BuildChatToolPolicySettings(ActiveChatRoute);
        void RefreshTools()
        {
            refreshChoice();
            var toolsEnabled = ActiveChatRoute is not { } route || !ChatRoutes.SupportsToolChoice(route.Target) || _preferences.ToolChoice != ChatToolChoice.None;
            foreach (var toggle in switches) toggle.IsEnabled = CanChangeConnection && toolsEnabled;
        }
        _refreshSettingsConnectionActions = RefreshTools;
        try
        {
            _refreshSettingsConnectionActions();
            await ShowChatSettingsTabsAsync(switches, choice, RefreshTools);
        }
        finally { _refreshSettingsConnectionActions = null; _refreshChatSettingsCounts = null; }
    }

    private async Task ShowSettingsDialogAsync(string title, FrameworkElement body, double preferredWidth, double preferredHeight,
        Action<ContentDialog>? configure = null)
    {
        if (!CanShowSettings || Shell.XamlRoot is not { } root) return;
        var dialog = new ContentDialog
        {
            XamlRoot = root, Title = title, Content = body, RequestedTheme = Shell.RequestedTheme, Language = L.Language
        };
        dialog.Localize(ContentDialog.CloseButtonTextProperty, "Close");
        dialog.Resources["ContentDialogMaxWidth"] = preferredWidth + 48;
        dialog.Resources["ContentDialogMinWidth"] = 0d;
        configure?.Invoke(dialog);
        _settingsDialog = dialog;
        Resize(root, null);
        root.Changed += Resize;
        try { await dialog.ShowAsync(); }
        finally
        {
            root.Changed -= Resize;
            _settingsDialog = null;
        }

        // Fit within the viewport, leaving space for the native title, padding and buttons.
        void Resize(XamlRoot sender, XamlRootChangedEventArgs? _)
        {
            body.Width = Math.Clamp(sender.Size.Width - 84, 0, preferredWidth);
            body.Height = Math.Clamp(sender.Size.Height - 156, 0, preferredHeight);
        }
    }

    private static StackPanel SettingsPanel(string title)
    {
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(SettingsHeading(title));
        return panel;
    }

    private static StackPanel SettingsPanel(LocalizedText title)
    {
        return new StackPanel { Spacing = 10, Children = { SettingsHeading(title) } };
    }

    private static TextBlock SettingsHeading(string title) => StyleSettingsHeading(BodyText(title));
    private static TextBlock SettingsHeading(LocalizedText title) => StyleSettingsHeading(BodyText(title));

    private static TextBlock StyleSettingsHeading(TextBlock heading)
    {
        heading.Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"];
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        return heading;
    }

    private static ScrollViewer SettingsScroll(FrameworkElement panel) => new()
    {
        Content = panel, Padding = new(12, 10, 8, 6), HorizontalScrollMode = ScrollMode.Disabled,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalContentAlignment = HorizontalAlignment.Stretch
    };

    private static SettingsExpander SettingsGroup(string title, string description, FrameworkElement content) => new()
    {
        Header = title, Description = description, HorizontalAlignment = HorizontalAlignment.Stretch,
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        ItemsHeader = new Border { Child = content, Padding = new(16) }
    };

#if !STREAIK_BYOK
    private FrameworkElement BuildAccountSettings(List<Action> refreshActions)
    {
        var panel = SettingsPanel(L.Ref("Account"));
        var identity = new SettingsCard { Header = "Microsoft Entra",  }.Localize(SettingsCard.DescriptionProperty, "YourOrganizationManagesTheRemoteGatewayAndAgents");
        var profile = BodyText("");
        var signIn = new Button { HorizontalAlignment = HorizontalAlignment.Left };
        var signOut = new Button {  HorizontalAlignment = HorizontalAlignment.Left }.Localize(ContentControl.ContentProperty, "LogOut");
        signIn.Click += async (_, _) => await ConnectAsync(_edition.SignInAsync);
        signOut.Click += async (_, _) => await ConnectAsync(_ => _edition.SignOutAsync());
        var actions = new StackPanel { Spacing = 8 };
        actions.Children.Add(profile);
        actions.Children.Add(signIn);
        actions.Children.Add(signOut);
        identity.ContentAlignment = ContentAlignment.Vertical;
        identity.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        identity.Content = actions;
        AutomationProperties.SetLiveSetting(profile, AutomationLiveSetting.Polite);
        panel.Children.Add(identity);
        refreshActions.Add(() =>
        {
            var signedIn = _edition.Profile is not null;
            profile.Text = (signedIn ? $"Signed in as {_edition.AccountLabel}." : "Not signed in.")
                + (_status.Length == 0 ? "" : $"\n{_status}");
            var label = L.Text(signedIn ? "SignInAgain" : "SignInWithMicrosoft");
            if (signIn.Content is not TextBlock text || text.Text != label)
            {
                signIn.Content = BodyText(label);
                AutomationProperties.SetName(signIn, label);
            }
            signIn.IsEnabled = CanChangeConnection;
            signOut.IsEnabled = CanChangeConnection && signedIn;
        });
        return panel;
    }
#endif
}

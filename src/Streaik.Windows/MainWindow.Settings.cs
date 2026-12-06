using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private ContentDialog? _settingsDialog;
    private Action? _refreshSettingsConnectionActions;

    private bool CanShowSettings => !_closed && _settingsDialog is null && Shell.XamlRoot is not null;

    private async Task ShowUserSettingsAsync()
    {
        if (!CanShowSettings) return;
        var refreshActions = new List<Action>();
        var sections = new List<(string Label, Icon Icon, FrameworkElement Content)> { ("General", Icon.Settings, BuildGeneralSettings(refreshActions)) };
#if STREAIK_BYOK
        sections.Add(("API keys", Icon.Key, BuildKeySettings(refreshActions)));
#else
        sections.Add(("Account", Icon.Person, BuildAccountSettings(refreshActions)));
#endif
        sections.Add(("Chat", Icon.Chat, BuildChatPreferences()));
        sections.Add(("Attachments", Icon.Attach, BuildAttachmentPreferences()));
        if (_appAgentCatalog.Roles.Length > 0) sections.Add(("Agents", Icon.Bot, BuildAgentSettings(refreshActions)));
        sections.Add(("Decisions", Icon.BrainCircuit, BuildDecisionSettings(refreshActions)));

        _refreshSettingsConnectionActions = () => refreshActions.ForEach(refresh => refresh());
        try
        {
            _refreshSettingsConnectionActions();
            await ShowSettingsDialogAsync("Settings", UserSettingsSections(sections), 650, 440);
        }
        finally { _refreshSettingsConnectionActions = null; }
    }

    private static NavigationView UserSettingsSections(List<(string Label, Icon Icon, FrameworkElement Content)> items)
    {
        var sections = SectionNavigation("Settings sections", NavigationViewPaneDisplayMode.Left);
        sections.OpenPaneLength = 156;
        sections.CompactPaneLength = 48;
        sections.IsPaneOpen = true;
        foreach (var (label, icon, panel) in items)
            AddSection(sections, label, SettingsScroll(panel), FluentIconOf(icon));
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
        var general = SettingsPanel("General");
        var theme = new ComboBox { ItemsSource = new[] { "System", "Light", "Dark" }, SelectedItem = _preferences.Theme };
        if (theme.SelectedIndex < 0) theme.SelectedIndex = 0;
        AutomationProperties.SetName(theme, "Color mode");
        theme.SelectionChanged += (_, _) =>
        {
            if (theme.SelectedItem is not string value || value == _preferences.Theme) return;
            _preferences.Theme = value;
            ApplyTheme();
            SavePreferences();
        };
        var colorMode = new SettingsCard { Header = "Color mode", Content = theme };
        colorMode.SizeChanged += (_, args) => colorMode.ContentAlignment = args.NewSize.Width < 280
            ? ContentAlignment.Vertical : ContentAlignment.Right;
        general.Children.Add(colorMode);
#if STREAIK_BYOK && !STREAIK_BUNDLED
        if (Edition.HasHostedEndpoints)
        {
            var retry = new Button { Content = "Refresh connection", HorizontalAlignment = HorizontalAlignment.Left };
            retry.Click += async (_, _) => await ConnectAsync();
            general.Children.Add(SettingsGroup("Connection", $"Configured at build time.\nGateway: {Edition.HostedGateway?.AbsoluteUri ?? "Not configured"}\nAgent backend: {Edition.HostedAgentBackend?.AbsoluteUri ?? "Not configured"}", retry));
            refreshActions.Add(() => retry.IsEnabled = CanChangeConnection);
        }
#elif STREAIK_BUNDLED
        BundleRuntimeSource[] sources = Edition.HasHostedEndpoints
            ? [BundleRuntimeSource.Local, BundleRuntimeSource.Hosted, BundleRuntimeSource.Off]
            : [BundleRuntimeSource.Local, BundleRuntimeSource.Off];
        var source = new ComboBox { Header = "Runtime source", ItemsSource = sources, SelectedItem = _edition.RuntimeSource };
        var retry = new Button { Content = "Restart connection", HorizontalAlignment = HorizontalAlignment.Left };
        source.SelectionChanged += async (_, _) =>
        {
            if (!CanChangeConnection || source.SelectedItem is not BundleRuntimeSource selected || selected == _edition.RuntimeSource) return;
            _preferences.BundleRuntime = selected;
            _preferences.UseBundledRuntimes = selected == BundleRuntimeSource.Local;
            SavePreferences();
            await ConnectAsync();
        };
        retry.Click += async (_, _) => await ConnectAsync();
        var connection = new StackPanel { Spacing = 10 };
        connection.Children.Add(source);
        connection.Children.Add(retry);
        var description = Edition.HasHostedEndpoints
            ? $"Local runs both services on this PC. Hosted sends requests and applicable provider keys to the configured services, with no local fallback.\nHosted Gateway: {Edition.HostedGateway?.AbsoluteUri ?? "Not configured"}\nHosted agent backend: {Edition.HostedAgentBackend?.AbsoluteUri ?? "Not configured"}"
            : "Local runs both services on this PC. No hosted endpoints were configured for this build.";
        general.Children.Add(SettingsGroup("Connection", description, connection));
        refreshActions.Add(() =>
        {
            source.IsEnabled = CanChangeConnection;
            retry.IsEnabled = CanChangeConnection && _edition.RuntimeSource != BundleRuntimeSource.Off;
        });
#endif
        return general;
    }

    private FrameworkElement BuildChatPreferences()
    {
        var panel = new StackPanel { Spacing = 12 };
        var output = _preferences.ToolOutput;
        panel.Children.Add(Group("Input",
            Setting("Dictate", _preferences.Dictate, value => _preferences.Dictate = value),
            Setting("Show context size", _preferences.ShowContextSize, value => _preferences.ShowContextSize = value, refresh: true)));
        panel.Children.Add(Group("Output",
            Setting("Show tokens per message", _preferences.ShowMessageTokens, value => _preferences.ShowMessageTokens = value, refresh: true),
            Setting("Show provider logo", _preferences.ShowProviderLogo, value => _preferences.ShowProviderLogo = value, refresh: true),
            Setting("Show metrics", _preferences.ShowMetrics, value => _preferences.ShowMetrics = value, refresh: true),
            Setting("Show decisions", _preferences.ShowDecisions, value => _preferences.ShowDecisions = value, refresh: true)));
        panel.Children.Add(Group("Tool output",
            Setting("Text", output.Text, value => output.Text = value),
            Setting("Links", output.Links, value => output.Links = value),
            Setting("Images", output.Images, value => output.Images = value),
            Setting("Audio", output.Audio, value => output.Audio = value),
            Setting("Video", output.Video, value => output.Video = value),
            Setting("Documents", output.Documents, value => output.Documents = value)));
        return panel;

        StackPanel Group(string title, params ToggleSwitch[] toggles)
        {
            var group = new StackPanel();
            var heading = BodyText(title);
            heading.Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"];
            AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
            group.Children.Add(heading);
            foreach (var toggle in toggles) group.Children.Add(toggle);
            return group;
        }

        ToggleSwitch Setting(string label, bool enabled, Action<bool> update, bool refresh = false)
        {
            var toggle = LabelSwitch(label, enabled);
            toggle.Toggled += (_, _) =>
            {
                update(toggle.IsOn);
                SavePreferences();
                if (refresh) RefreshChatPresentation();
            };
            return toggle;
        }
    }

    private FrameworkElement BuildAttachmentPreferences()
    {
        var panel = SettingsPanel("Attachments");
        var toggle = LabelSwitch("Convert files to text", _preferences.ConvertAttachmentsToText);
        toggle.Toggled += (_, _) =>
        {
            _preferences.ConvertAttachmentsToText = toggle.IsOn;
            SavePreferences();
        };
        panel.Children.Add(toggle);
        return panel;
    }

    private FrameworkElement BuildDecisionSettings(List<Action> refreshActions)
    {
        var panel = new StackPanel { Spacing = 12 };
        var execution = new ComboBox { Header = "Execution", ItemsSource = new[] { "Client", "Hosted" }, SelectedIndex = (int)_preferences.DecisionExecution };
        AutomationProperties.SetName(execution, "Execution");
        var route = LabelSwitch("Route decision", _preferences.RouteDecision);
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
        var panel = SettingsPanel("General");
        var tools = SettingsPanel("Tools");
        var switches = new List<ToggleSwitch>();
        foreach (var plugin in LocalPlugins.All)
        {
            var toggle = LabelSwitch(plugin.Label, _preferences.LocalPlugins?.Contains(plugin.Id) == true);
            toggle.Toggled += (_, _) =>
            {
                if (!CanChangeConnection) return;
                _preferences.LocalPlugins ??= [];
                if (toggle.IsOn) _preferences.LocalPlugins.Add(plugin.Id);
                else _preferences.LocalPlugins.Remove(plugin.Id);
                SavePreferences();
                RefreshChatControls();
            };
            switches.Add(toggle);
        }
        tools.Children.Add(CompactToolSwitches(switches));
        var supported = ActiveChatRoute is { } route && ChatRoutes.SupportsToolChoice(route.Target);
        var choices = new ComboBox
        {
            ItemsSource = new[] { "Automatic", "None" }, IsEnabled = supported && _turn is null,
            SelectedIndex = _preferences.ToolChoice == ChatToolChoice.None ? 1 : 0
        };
        AutomationProperties.SetName(choices, "Tool choice");
        choices.SelectionChanged += (_, _) =>
        {
            if (!supported || _turn is not null || choices.SelectedIndex < 0) return;
            _preferences.ToolChoice = choices.SelectedIndex == 1 ? ChatToolChoice.None : ChatToolChoice.Automatic;
            SavePreferences();
            RefreshChatControls();
        };
        if (supported)
        {
            var card = new SettingsCard { Header = "Tool choice", Content = choices };
            card.SizeChanged += (_, args) => card.ContentAlignment = args.NewSize.Width < 280
                ? ContentAlignment.Vertical : ContentAlignment.Right;
            panel.Children.Add(card);
        }
        else panel.Children.Add(BodyText("Hosted agents manage their own tool choice."));
        void RefreshGeneral()
        {
            choices.IsEnabled = supported && CanChangeConnection;
            foreach (var toggle in switches) toggle.IsEnabled = CanChangeConnection && (!supported || choices.SelectedIndex != 1);
        }
        _refreshSettingsConnectionActions = RefreshGeneral;
        choices.SelectionChanged += (_, _) => _refreshSettingsConnectionActions?.Invoke();
        try
        {
            _refreshSettingsConnectionActions();
            await ShowChatSettingsTabsAsync(panel, tools, RefreshGeneral);
        }
        finally { _refreshSettingsConnectionActions = null; }
    }

    private async Task ShowSettingsDialogAsync(string title, FrameworkElement body, double preferredWidth, double preferredHeight,
        Action<ContentDialog>? configure = null)
    {
        if (!CanShowSettings || Shell.XamlRoot is not { } root) return;
        var dialog = new ContentDialog
        {
            XamlRoot = root, Title = title, Content = body, CloseButtonText = "Close", RequestedTheme = Shell.RequestedTheme
        };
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

    private static TextBlock SettingsHeading(string title)
    {
        var heading = BodyText(title);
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
        var panel = SettingsPanel("Account");
        var identity = new SettingsCard { Header = "Microsoft Entra", Description = "Your organization manages the remote Gateway and Agents." };
        var profile = BodyText("");
        var signIn = new Button { HorizontalAlignment = HorizontalAlignment.Left };
        var signOut = new Button { Content = "Log out", HorizontalAlignment = HorizontalAlignment.Left };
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
            var label = signedIn ? "Sign in again" : "Sign in with Microsoft";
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

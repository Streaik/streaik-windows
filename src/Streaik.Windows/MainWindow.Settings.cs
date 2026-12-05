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
        if (_appAgentCatalog.Roles.Length > 0) sections.Add(("Agents", Icon.Bot, BuildAgentSettings(refreshActions)));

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
        general.Children.Add(new SettingsCard { Header = "Storage", Description = "Conversation history is stored on this PC." });
#if STREAIK_CLOUD
        var retry = new Button { Content = "Refresh models", HorizontalAlignment = HorizontalAlignment.Left };
        retry.Click += async (_, _) => await ConnectAsync();
        general.Children.Add(SettingsGroup("Connection", $"Uses {Edition.CloudGateway}. No services run on this PC.", retry));
        refreshActions.Add(() => retry.IsEnabled = CanChangeConnection);
#elif STREAIK_BYOK
        var bundled = new ToggleSwitch { Header = "Use bundled Gateway and Agents", IsOn = _preferences.UseBundledRuntimes };
        var retry = new Button { Content = "Restart connection", HorizontalAlignment = HorizontalAlignment.Left };
        bundled.Toggled += async (_, _) =>
        {
            if (!CanChangeConnection) return;
            _preferences.UseBundledRuntimes = bundled.IsOn;
            SavePreferences();
            await ConnectAsync();
        };
        retry.Click += async (_, _) => await ConnectAsync();
        var connection = new StackPanel { Spacing = 10 };
        connection.Children.Add(bundled);
        connection.Children.Add(retry);
        general.Children.Add(SettingsGroup("Connection", "Runs both services on this PC. Turning them off does not switch to a hosted service.", connection));
        refreshActions.Add(() =>
        {
            bundled.IsEnabled = CanChangeConnection;
            retry.IsEnabled = CanChangeConnection && bundled.IsOn;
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
            };
            switches.Add(toggle);
        }
        tools.Children.Add(CompactToolSwitches(switches));
        var supported = ChatRoutes.SupportsToolChoice(_conversation.Target);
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
        };
        if (supported)
        {
            var card = new SettingsCard { Header = "Tool choice", Content = choices };
            card.SizeChanged += (_, args) => card.ContentAlignment = args.NewSize.Width < 280
                ? ContentAlignment.Vertical : ContentAlignment.Right;
            panel.Children.Add(card);
        }
        else panel.Children.Add(BodyText("Hosted agents manage their own tool choice."));
        _refreshSettingsConnectionActions = () =>
        {
            choices.IsEnabled = supported && CanChangeConnection;
            foreach (var toggle in switches) toggle.IsEnabled = CanChangeConnection && (!supported || choices.SelectedIndex != 1);
        };
        choices.SelectionChanged += (_, _) => _refreshSettingsConnectionActions?.Invoke();
        try
        {
            _refreshSettingsConnectionActions();
            await ShowSettingsDialogAsync("Chat settings", TopSections("Chat settings sections", [("General", panel), ("Tools", tools)]), 550, 420);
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
        var heading = BodyText(title);
        heading.Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"];
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        panel.Children.Add(heading);
        return panel;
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

#if STREAIK_BYOK
    private FrameworkElement BuildKeySettings(List<Action> refreshActions)
    {
        var panel = SettingsPanel("API keys");
        var fields = new StackPanel { Spacing = 10 };
        var provider = new TextBox { Header = "Provider ID", PlaceholderText = "openai", MinWidth = 0 };
        var secret = new PasswordBox { Header = "Provider API key", PasswordRevealMode = PasswordRevealMode.Hidden, MinWidth = 0 };
        var status = BodyText("");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var saved = new SettingsCard { Header = "Configured providers" };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var save = new Button { Content = "Save key" };
        var remove = new Button { Content = "Remove key" };
        fields.SizeChanged += (_, args) => actions.Orientation = args.NewSize.Width < 235
            ? Orientation.Vertical : Orientation.Horizontal;
        refreshActions.Add(() => save.IsEnabled = remove.IsEnabled = CanChangeConnection);
        save.Click += async (_, _) => await UpdateAsync(false);
        remove.Click += async (_, _) => await UpdateAsync(true);
        actions.Children.Add(save);
        actions.Children.Add(remove);
#if STREAIK_CLOUD
        var description = $"Windows protects saved keys. The app sends them only to {Edition.CloudGateway}, which calls your provider.";
#else
        const string description = "Windows protects saved keys. Only the bundled services on this PC receive them to call your provider.";
#endif
        panel.Children.Add(saved);
        fields.Children.Add(provider);
        fields.Children.Add(secret);
        fields.Children.Add(actions);
        var editor = SettingsGroup("Manage provider keys", description, fields);
        editor.IsExpanded = true;
        panel.Children.Add(editor);
        panel.Children.Add(status);
        RefreshSaved();
        return panel;

        void RefreshSaved()
        {
            try
            {
                var providers = string.Join(", ", _edition.KeyProviders);
                saved.Description = providers.Length == 0 ? "No keys configured." : providers;
            }
            catch (Exception e) { saved.Description = Problem(e); }
        }

        async Task UpdateAsync(bool delete)
        {
            if (!CanChangeConnection) return;
            save.IsEnabled = remove.IsEnabled = false;
            try
            {
                _edition.SetKey(provider.Text, delete ? null : secret.Password.Trim());
                secret.Password = "";
                RefreshSaved();
                status.Text = delete ? "Key removed." : "Key saved.";
                await ConnectAsync();
                if (_status.Length > 0) status.Text += " " + _status;
            }
            catch (Exception e) { status.Text = Problem(e); }
            finally { save.IsEnabled = remove.IsEnabled = CanChangeConnection; }
        }
    }
#else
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

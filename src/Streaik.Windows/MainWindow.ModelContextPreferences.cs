using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Streaik.Client;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private FrameworkElement BuildModelContextPreferences(List<Action> refreshActions)
    {
        var form = LabelSwitch(L.Ref("Form"), false);
        var url = Unsupported("URL").Localize(AutomationProperties.HelpTextProperty, "UrlElicitationUnavailable");
        // Keep the hint hoverable even though the switch is disabled.
        var urlRow = new Border { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), Child = url }
            .Localize(ToolTipService.ToolTipProperty, "UrlElicitationUnavailable");
        var elicitation = SettingsPanel(L.Ref("Elicitation"));
        elicitation.Children.Add(form);
        elicitation.Children.Add(urlRow);

        var timeout = new Slider
        {
            Minimum = ChatMcpSettings.MinToolTimeoutMinutes, Maximum = ChatMcpSettings.MaxToolTimeoutMinutes,
            StepFrequency = 1, SmallChange = 1, LargeChange = 5, IsThumbToolTipEnabled = true
        }.Localize(AutomationProperties.NameProperty, "McpToolTimeout");
        var reset = LabelSwitch(L.Ref("McpResetTimeoutOnProgress"), false);
        var tools = SettingsPanel(L.Ref("Tools"));
        tools.Children.Add(timeout);
        tools.Children.Add(reset);

        var client = new StackPanel { Spacing = 12, Children = { Card(elicitation), Card(tools) } };
        var extensions = Card(new StackPanel { Children = { Unsupported("Apps"), Unsupported("Skills") } });
        var syncing = false;
        form.Toggled += (_, _) => Save(value => value with { FormElicitation = form.IsOn });
        timeout.ValueChanged += (_, args) => Save(value => value with { ToolTimeoutMinutes = (int)Math.Round(args.NewValue) });
        reset.Toggled += (_, _) => Save(value => value with { ResetTimeoutOnProgress = reset.IsOn });
        refreshActions.Add(Refresh);

        var tabs = SectionNavigation("").Localize(AutomationProperties.NameProperty, "ModelContext");
        AddTab("Client", client, Icon.Desktop);
        AddTab("Extensions", extensions, Icon.PlugConnected);
        var panel = new Grid();
        panel.RowDefinitions.Add(new() { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        Place(panel, tabs, 0);
        Place(panel, SectionContent(tabs), 1);
        return panel;

        void AddTab(string key, FrameworkElement content, Icon icon) =>
            AddSection(tabs, "", SettingsScroll(content), FluentIconOf(icon))
                .Localize(ContentControl.ContentProperty, key).Localize(AutomationProperties.NameProperty, key)
                .Localize(ToolTipService.ToolTipProperty, key);

        void Save(Func<ChatMcpSettings, ChatMcpSettings> update)
        {
            if (syncing) return;
            var current = ChatMcpOptions;
            var next = update(current);
            if (next != current) SaveChatMcpOptions(next);
            Refresh();
        }

        void Refresh()
        {
            var value = ChatMcpOptions;
            syncing = true;
            form.IsOn = value.FormElicitation;
            timeout.Value = value.ToolTimeoutMinutes;
            timeout.Header = L.Text("McpToolTimeoutMinutes", value.ToolTimeoutMinutes);
            reset.IsOn = value.ResetTimeoutOnProgress;
            form.IsEnabled = timeout.IsEnabled = reset.IsEnabled = CanChangeConnection && _edition.Profile is not null;
            syncing = false;
        }

        static ToggleSwitch Unsupported(string key)
        {
            var toggle = LabelSwitch(L.Ref(key), false);
            toggle.IsEnabled = false;
            return toggle;
        }

        static Border Card(FrameworkElement child) => new()
        { Style = (Style)Application.Current.Resources["CatalogCardStyle"], Padding = new(12), Child = child };
    }
}

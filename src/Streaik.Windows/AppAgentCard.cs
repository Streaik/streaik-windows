using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;

namespace Streaik.Windows;

internal sealed class AppAgentCard : Grid
{
    private sealed record Option(string? Key, string Label);

    internal AppAgentCard(AppAgentRole role, IReadOnlyList<AppAgentEntry> agents, AppAgentChoice choice, bool editable,
        Func<AppAgentChoice, bool> save, Func<AppAgentEntry?, string?> availability, Action<AppAgentEntry> details)
    {
        var body = new StackPanel { Spacing = 8 };
        Children.Add(new Border { Style = (Style)Application.Current.Resources["CatalogCardStyle"], Child = body });
        var title = Text(role.Label, "BodyStrongTextBlockStyle");
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level2);
        body.Children.Add(title);
        var toggle = new ToggleSwitch { Header = "Enabled", IsOn = choice.Enabled, IsEnabled = editable };
        AutomationProperties.SetName(toggle, $"Enable {role.Label}");
        body.Children.Add(toggle);
        var hostDefault = agents.FirstOrDefault(a => a.Key == role.DefaultKey);
        var options = new List<Option> { new(null, hostDefault is null ? "App default (not assigned)" : $"App default ({hostDefault.Definition.Name})") };
        options.AddRange(agents.OrderBy(a => a.Definition.Name, StringComparer.CurrentCultureIgnoreCase).Select(a => new Option(a.Key, a.Definition.Name)));
        if (choice.AgentKey is { } missing && options.All(item => item.Key != missing)) options.Add(new(missing, $"{missing} (unavailable)"));
        var picker = new ComboBox { Header = "Agent", HorizontalAlignment = HorizontalAlignment.Stretch };
        var optionItems = options.Select(option => new ComboBoxItem { Content = option.Label, Tag = option }).ToArray();
        foreach (var item in optionItems) picker.Items.Add(item);
        picker.SelectedItem = OptionItem(choice.AgentKey);
        AutomationProperties.SetName(picker, $"Agent for {role.Label}");
        body.Children.Add(picker);
        var description = Text("", "BodyTextBlockStyle");
        var badge = Text("", "CaptionTextBlockStyle");
        body.Children.Add(description);
        body.Children.Add(new Border { Style = (Style)Application.Current.Resources["CatalogBadgeStyle"], Child = badge,
            HorizontalAlignment = HorizontalAlignment.Left });
        var detail = new Button { Content = "Details" };
        AutomationProperties.SetName(detail, $"Details: {role.Label}");
        detail.Click += (_, _) => { if (SelectedEntry() is { } entry) details(entry); };
        body.Children.Add(detail);
        var updating = false;
        toggle.Toggled += (_, _) => Change();
        picker.SelectionChanged += (_, _) => Change();
        Refresh();

        ComboBoxItem OptionItem(string? key) => optionItems.First(item => ((Option)item.Tag).Key == key);
        AppAgentEntry? SelectedEntry() => agents.FirstOrDefault(a => a.Key == ((picker.SelectedItem as ComboBoxItem)?.Tag is Option option
            ? option.Key ?? role.DefaultKey : role.DefaultKey));
        void Refresh()
        {
            var entry = SelectedEntry();
            description.Text = entry?.Definition.Description ?? "No agent assigned.";
            badge.Text = !role.RunsOnWindows ? "Workflow not available on Windows" : !choice.Enabled ? "Off" : availability(entry) ?? "Available on Windows";
            picker.IsEnabled = editable && choice.Enabled;
            detail.IsEnabled = entry is not null;
        }
        void Change()
        {
            if (updating || picker.SelectedItem is not ComboBoxItem { Tag: Option option }) return;
            var wanted = new AppAgentChoice(toggle.IsOn, option.Key);
            if (wanted == choice) return;
            if (save(wanted)) choice = wanted;
            else
            {
                updating = true;
                picker.SelectedItem = OptionItem(choice.AgentKey);
                toggle.IsOn = choice.Enabled;
                updating = false;
            }
            Refresh();
        }
    }

    private static TextBlock Text(string value, string style) => new() { Text = value, TextWrapping = TextWrapping.Wrap,
        Style = (Style)Application.Current.Resources[style] };
}

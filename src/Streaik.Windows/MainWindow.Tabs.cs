using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    // Match AIHappey Desktop: section selectors use the stock WinUI indicator and overflow.
    private static NavigationView SectionNavigation(string name, NavigationViewPaneDisplayMode mode = NavigationViewPaneDisplayMode.Top)
    {
        var tabs = new NavigationView
        {
            PaneDisplayMode = mode, IsSettingsVisible = false, IsBackButtonVisible = NavigationViewBackButtonVisible.Collapsed,
            IsPaneToggleButtonVisible = false, IsTitleBarAutoPaddingEnabled = false, AlwaysShowHeader = false
        };
        if (mode == NavigationViewPaneDisplayMode.Top) tabs.Height = 56;
        AutomationProperties.SetName(tabs, name);
        return tabs;
    }

    private static NavigationViewItem AddSection(NavigationView tabs, string label, object tag, IconElement? icon = null)
    {
        var item = new NavigationViewItem { Content = label, Tag = tag, Icon = icon };
        if (icon is not null)
        {
            AutomationProperties.SetName(item, label);
            ToolTipService.SetToolTip(item, label);
        }
        tabs.MenuItems.Add(item);
        return item;
    }

    private static IconElement? FilterTabIcon(string key) => key switch
    {
        "all" => FluentIconOf(Icon.Apps),
        "agent" => FluentIconOf(Icon.Bot),
        "voice" => FluentIconOf(Icon.Speaker2),
        "favorites" => FluentIconOf(Icon.Star),
        "local" => FluentIconOf(Icon.Desktop),
        "central" or "registry" => FluentIconOf(Icon.Globe),
        "available" or "installed" => FluentIconOf(Icon.Checkmark),
        "input" => FluentIconOf(Icon.ArrowImport),
        "output" => FluentIconOf(Icon.ArrowExport),
        "memory" => FluentIconOf(Icon.BrainCircuit),
        _ => null
    };

    private static NavigationView FilterTabs(LocalizedText name, IEnumerable<(string Key, string LabelKey)> options)
    {
        var tabs = SectionNavigation("").Localize(AutomationProperties.NameProperty, name);
        foreach (var (key, labelKey) in options)
        {
            var item = new NavigationViewItem { Tag = key, Icon = FilterTabIcon(key) }
                .Localize(ContentControl.ContentProperty, labelKey).Localize(AutomationProperties.NameProperty, labelKey);
            tabs.MenuItems.Add(item);
        }
        if (tabs.MenuItems.Count > 0) tabs.SelectedItem = tabs.MenuItems[0];
        return tabs;
    }

    // The results stay in their own grid row; changing filters never moves the results view.
    private static NavigationView FilterTabs(string name, IEnumerable<(string Key, string Label)> options)
    {
        var tabs = SectionNavigation(name);
        foreach (var (key, label) in options) AddSection(tabs, label, key);
        if (tabs.MenuItems.Count > 0) tabs.SelectedItem = tabs.MenuItems[0];
        return tabs;
    }

    private static string SelectedFilter(NavigationView tabs) => (tabs.SelectedItem as NavigationViewItem)?.Tag as string ?? "all";

    private static Grid TopSections(string name, (string Label, FrameworkElement Panel)[] items) =>
        TopSections(name, items.Select(item => (item.Label, item.Panel, (Icon?)null)).ToArray());

    private static Grid TopSections(string name, (string Label, FrameworkElement Panel, Icon? Icon)[] items,
        FrameworkElement? unscrolledPanel = null, Action<FrameworkElement, NavigationViewItem>? configureItem = null)
    {
        var tabs = SectionNavigation(name);
        foreach (var (label, panel, icon) in items)
        {
            var item = AddSection(tabs, label, panel == unscrolledPanel ? panel : SettingsScroll(panel), icon is { } glyph ? FluentIconOf(glyph) : null);
            configureItem?.Invoke(panel, item);
        }
        var body = new Grid();
        body.RowDefinitions.Add(new() { Height = GridLength.Auto });
        body.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        Place(body, tabs, 0);
        Place(body, SectionContent(tabs), 1);
        return body;
    }

    private static ContentControl SectionContent(NavigationView tabs)
    {
        var content = new ContentControl
        {
            IsTabStop = false, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch
        };
        tabs.SelectionChanged += (_, _) => ShowSelection();
        tabs.SelectedItem = tabs.MenuItems[0];
        ShowSelection();
        return content;

        void ShowSelection()
        {
            if (tabs.SelectedItem is NavigationViewItem { Tag: FrameworkElement panel } && content.Content != panel)
                content.Content = panel;
        }
    }

    private static void Place(Grid grid, FrameworkElement element, int row)
    {
        Grid.SetRow(element, row);
        grid.Children.Add(element);
    }
}

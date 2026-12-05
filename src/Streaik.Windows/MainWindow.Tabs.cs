using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private static TabView NativeTabs(string name)
    {
        var tabs = new TabView { IsAddTabButtonVisible = false, CanDragTabs = false, CanReorderTabs = false,
            TabWidthMode = TabViewWidthMode.SizeToContent, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch };
        AutomationProperties.SetName(tabs, name);
        return tabs;
    }

    private static TabViewItem AddTab(TabView tabs, string label, FrameworkElement? content = null, string? key = null)
    {
        var item = new TabViewItem { Header = label, Content = content, Tag = key ?? label, IsClosable = false };
        tabs.TabItems.Add(item);
        return item;
    }

    private static readonly (string Key, string Label)[] SourceTabs = [("all", "All"), ("local", "Local"), ("central", "Central")];

    // Keep a single results surface (and its virtualized cards) when switching filters.
    private static TabView FilterTabs(string name, IEnumerable<(string Key, string Label)> options,
        FrameworkElement results)
    {
        var tabs = NativeTabs(name);
        foreach (var (key, label) in options)
            AddTab(tabs, label, new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch, IsTabStop = false }, key);
        var displayed = (TabViewItem)tabs.TabItems[0];
        ((ContentControl)displayed.Content).Content = results;
        tabs.SelectedItem = displayed;
        tabs.SelectionChanged += (_, _) =>
        {
            if (tabs.SelectedItem is not TabViewItem next || next == displayed) return;
            ((ContentControl)displayed.Content).Content = null;
            ((ContentControl)next.Content).Content = results;
            displayed = next;
        };
        return tabs;
    }

    private static string SelectedTab(TabView tabs) => (tabs.SelectedItem as TabViewItem)?.Tag as string ?? "all";

    private static void Place(Grid grid, FrameworkElement element, int row)
    {
        Grid.SetRow(element, row);
        grid.Children.Add(element);
    }
}

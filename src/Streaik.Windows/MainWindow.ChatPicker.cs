using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Streaik.Client;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private static CatalogItem[] PickedItems(IEnumerable<CatalogItem> entries, IReadOnlyList<string> keys, bool multiple)
    {
        if (keys.Count == 0) return [];
        var options = entries.ToDictionary(item => item.Id, StringComparer.Ordinal);
        return keys.Select(options.GetValueOrDefault).OfType<CatalogItem>().Take(multiple ? keys.Count : 1).ToArray();
    }

    private static string PickerCaption(CatalogItem[] choices, string placeholder) => choices.Length == 0 ? placeholder
        : string.Join(", ", choices.Select(choice => choice.Name));

    private static void ChangeCandidates(List<string> candidates, IReadOnlyList<string> current, IEnumerable<string> removed,
        IEnumerable<string> added, bool multiple)
    {
        candidates.Clear();
        if (multiple) candidates.AddRange(current.Except(removed, StringComparer.Ordinal));
        foreach (var id in added)
            if (!candidates.Contains(id, StringComparer.Ordinal)) candidates.Add(id);
    }

    private Flyout ChatPicker(string label, Func<IEnumerable<CatalogItem>> entries, Func<bool> canSelectMany,
        Func<string[]> selected, Action<string[], string[], bool> change, Button? footer = null)
    {
        var filter = new TextBox { PlaceholderText = label };
        AutomationProperties.SetName(filter, label);
        var list = new ListView { MaxHeight = 360, DisplayMemberPath = nameof(CatalogItem.Name) };
        AutomationProperties.SetName(list, label == "Search models" ? "Models" : "Agents");
        var summary = Caption("");
        var done = new Button { Content = "Done", HorizontalAlignment = HorizontalAlignment.Right };
        var panel = new StackPanel { Width = 300, Spacing = 8 };
        panel.Children.Add(filter);
        panel.Children.Add(list);
        panel.Children.Add(summary);
        if (footer is not null) panel.Children.Add(footer);
        panel.Children.Add(done);
        var flyout = new Flyout { Content = panel, Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        var updating = false;
        var multiple = false;
        flyout.Opened += (_, _) =>
        {
            updating = true;
            multiple = canSelectMany();
            list.SelectionMode = multiple ? ListViewSelectionMode.Multiple : ListViewSelectionMode.None;
            list.IsMultiSelectCheckBoxEnabled = multiple;
            list.IsItemClickEnabled = !multiple;
            done.Visibility = multiple ? Visibility.Visible : Visibility.Collapsed;
            filter.Text = "";
            updating = false;
            Update();
            filter.Focus(FocusState.Programmatic);
        };
        filter.TextChanged += (_, _) => Update();
        done.Click += (_, _) => flyout.Hide();
        list.ItemClick += (_, args) =>
        {
            if (multiple || args.ClickedItem is not CatalogItem item) return;
            change([], [item.Id], false);
            flyout.Hide();
        };
        list.SelectionChanged += (_, args) =>
        {
            if (multiple && !updating)
                change(args.RemovedItems.OfType<CatalogItem>().Select(item => item.Id).ToArray(),
                    args.AddedItems.OfType<CatalogItem>().Select(item => item.Id).ToArray(), true);
        };
        return flyout;

        void Update()
        {
            if (updating) return;
            var term = filter.Text.Trim();
            var results = entries().Where(item => item.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
                || item.Id.Contains(term, StringComparison.OrdinalIgnoreCase)).Take(51).ToArray();
            var visible = results.Take(50).ToArray();
            updating = true;
            try
            {
                list.ItemsSource = visible;
                if (multiple)
                {
                    var checkedIds = selected().ToHashSet(StringComparer.Ordinal);
                    list.SelectedItems.Clear();
                    foreach (var item in visible.Where(item => checkedIds.Contains(item.Id))) list.SelectedItems.Add(item);
                }
            }
            finally { updating = false; }
            summary.Text = results.Length switch { 0 => "No matching entries", 51 => "Showing the first 50. Search to narrow the list.", _ => "" };
            summary.Visibility = summary.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
    }
}

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Markup;
using Streaik.Client;
using Windows.System;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private static CatalogItem[] PickedItems(IEnumerable<CatalogItem> entries, IReadOnlyList<string> keys, bool multiple) =>
        ModelSelection.Pick(entries, keys, multiple);

    private static string PickerCaption(CatalogItem[] choices, string placeholder) => choices.Length == 0 ? placeholder
        : string.Join(", ", choices.Select(choice => choice.Name));

    private static void ChangeCandidates(List<string> candidates, IReadOnlyList<string> current, IEnumerable<string> removed,
        IEnumerable<string> added, bool multiple)
    {
        var next = ModelSelection.ApplyChange(current, removed, added, multiple);
        candidates.Clear();
        candidates.AddRange(next);
    }

    private Flyout ChatPicker(string label, Func<IEnumerable<CatalogItem>> entries, Func<bool> canSelectMany,
        Func<string[]> selected, Action<string[], string[], bool> change, Button? footer = null, ModelProviderType? providerType = null)
    {
        var groupModels = providerType is not null;
        var filter = new TextBox { PlaceholderText = label };
        AutomationProperties.SetName(filter, label);
        var list = new ListView { MaxHeight = 360 };
        AutomationProperties.SetName(list, groupModels ? L.Text("Models") : L.Text("Agents"));
        var source = new CollectionViewSource { IsSourceGrouped = true };
        if (groupModels)
        {
            list.ItemTemplate = (DataTemplate)XamlReader.Load("""
                <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
                    <TextBlock Text="{Binding Name}" TextTrimming="CharacterEllipsis" ToolTipService.ToolTip="{Binding Id}" />
                </DataTemplate>
                """);
            list.GroupStyle.Add(new GroupStyle { HeaderTemplate = (DataTemplate)XamlReader.Load("""
                <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
                    <TextBlock Text="{Binding Key}" FontWeight="SemiBold" Margin="12,12,0,4" />
                </DataTemplate>
                """) });
            filter.KeyDown += (_, args) =>
            {
                if (args.Key == VirtualKey.Down && list.Focus(FocusState.Keyboard)) args.Handled = true;
            };
        }
        else list.DisplayMemberPath = nameof(CatalogItem.Name);
        var summary = Caption("");
        var done = new Button {  HorizontalAlignment = HorizontalAlignment.Right }.Localize(ContentControl.ContentProperty, "Done");
        var panel = new StackPanel { Width = 300, Spacing = 8 };
        panel.Children.Add(filter);
        panel.Children.Add(list);
        panel.Children.Add(summary);
        if (footer is not null) panel.Children.Add(footer);
        panel.Children.Add(done);
        var flyout = new Flyout { Content = panel, Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        var updating = false;
        var multiple = false;
        flyout.Opening += (_, _) =>
        {
            updating = true;
            multiple = canSelectMany();
            list.SelectionMode = multiple ? ListViewSelectionMode.Multiple
                : groupModels ? ListViewSelectionMode.Single : ListViewSelectionMode.None;
            list.IsMultiSelectCheckBoxEnabled = multiple;
            list.IsItemClickEnabled = !multiple;
            done.Visibility = multiple ? Visibility.Visible : Visibility.Collapsed;
            filter.Text = "";
            updating = false;
            Update();
        };
        flyout.Opened += (_, _) => filter.Focus(FocusState.Programmatic);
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
            if (!multiple || updating) return;
            var removed = args.RemovedItems.OfType<CatalogItem>().ToArray();
            change(removed.Select(item => item.Id).ToArray(), args.AddedItems.OfType<CatalogItem>().Select(item => item.Id).ToArray(), true);
            if (providerType is { } type && removed.Length > 0 && ProviderFilters.VisibleChoices(type, removed, selected()).Length < removed.Length)
                list.DispatcherQueue.TryEnqueue(() => { if (flyout.IsOpen) Update(); });
        };
        return flyout;

        void Update()
        {
            if (updating) return;
            var term = filter.Text.Trim();
            bool Matches(CatalogItem item) => item.Name.Contains(term, groupModels ? StringComparison.CurrentCultureIgnoreCase : StringComparison.OrdinalIgnoreCase)
                || item.Id.Contains(term, StringComparison.OrdinalIgnoreCase);
            var ids = multiple || groupModels ? selected() : [];
            var groups = groupModels ? ModelGroups() : [];
            var results = groupModels ? groups.SelectMany(group => group).ToArray()
                : entries().Where(Matches).Take(51).ToArray();
            var visible = groupModels ? results : results.Take(50).ToArray();
            updating = true;
            try
            {
                if (groupModels)
                {
                    source.Source = groups;
                    list.ItemsSource = source.View;
                }
                else list.ItemsSource = visible;
                if (multiple || groupModels)
                {
                    var checkedIds = ids.ToHashSet(StringComparer.Ordinal);
                    var checkedItems = visible.Where(item => checkedIds.Contains(item.Id));
                    if (multiple)
                    {
                        list.SelectedItems.Clear();
                        foreach (var item in checkedItems) list.SelectedItems.Add(item);
                    }
                    else list.SelectedItem = checkedItems.FirstOrDefault();
                }
            }
            finally { updating = false; }
            summary.Text = results.Length switch
            {
                0 => L.Text("NoProvidersMatchYourSearch"), 51 when !groupModels => L.Text("ShowingTheFirstSearchToNarrowTheList"), _ => ""
            };
            summary.Visibility = summary.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

            ModelPickerGroup[] ModelGroups() => ProviderFilters.VisibleChoices(providerType!.Value, entries(), ids)
                .GroupBy(ModelPickerPresentation.ProviderId, StringComparer.OrdinalIgnoreCase)
                .Select(group =>
                {
                    var name = ModelPickerPresentation.ProviderLabel(group.Key);
                    var providerMatches = name.Contains(term, StringComparison.CurrentCultureIgnoreCase)
                        || group.Key?.Contains(term, StringComparison.OrdinalIgnoreCase) == true;
                    return new ModelPickerGroup(name, group.Select(item => item with { Name = ModelPickerPresentation.Label(item) })
                        .Where(item => providerMatches || Matches(item)));
                }).Where(group => group.Count != 0).OrderBy(group => group.Key, StringComparer.CurrentCultureIgnoreCase).ToArray();
        }
    }

    public sealed class ModelPickerGroup(string key, IEnumerable<CatalogItem> models) : List<CatalogItem>(models)
    {
        public string Key { get; } = key;
    }
}

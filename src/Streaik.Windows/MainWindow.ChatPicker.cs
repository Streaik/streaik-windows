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

    private string ModelPickerCaption(CatalogItem[] selected, string placeholder, ModelProviderType type,
        IEnumerable<CatalogItem> models) => selected.Length switch
    {
        0 => placeholder,
        1 => ModelPickerPresentation.Label(selected[0]),
        _ => ModelPickerPresentation.SelectionSummary(selected,
            ProviderFilters.VisibleChoices(type, models, selected.Select(model => model.Id)))
    };

    private static void ChangeCandidates(List<string> candidates, IReadOnlyList<string> current, IEnumerable<string> removed,
        IEnumerable<string> added, bool multiple)
    {
        var next = ModelSelection.ApplyChange(current, removed, added, multiple);
        candidates.Clear();
        candidates.AddRange(next);
    }

    private Flyout ChatPicker(string label, Func<IEnumerable<CatalogItem>> entries, Func<bool> canSelectMany,
        Func<string[]> selected, Action<string[], string[], bool> change, ModelProviderType? providerType = null)
    {
        var groupModels = providerType is not null;
        var filter = new TextBox { PlaceholderText = label };
        AutomationProperties.SetName(filter, label);
        var list = new ListView { MaxHeight = 360 };
        AutomationProperties.SetName(list, groupModels ? L.Text("Models") : L.Text("Agents"));
        var source = new CollectionViewSource { IsSourceGrouped = true };
        if (groupModels)
            ConfigureGroupedModelList(filter, list);
        else list.DisplayMemberPath = nameof(CatalogItem.Name);
        var summary = Caption("");
        var done = new Button {  HorizontalAlignment = HorizontalAlignment.Right }.Localize(ContentControl.ContentProperty, "Done");
        var panel = new StackPanel { Width = 300, Spacing = 8 };
        panel.Children.Add(filter);
        panel.Children.Add(list);
        panel.Children.Add(summary);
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
            bool Matches(CatalogItem item) => item.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
                || item.Id.Contains(term, StringComparison.OrdinalIgnoreCase);
            var ids = multiple || groupModels ? selected() : [];
            var groups = providerType is { } type ? GroupPickerModels(ProviderFilters.VisibleChoices(type, entries(), ids), term) : [];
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
        }
    }

    private static Flyout AgentModelPicker(Func<IEnumerable<CatalogItem>> entries, Action<CatalogItem> choose)
    {
        var filter = new TextBox { PlaceholderText = L.Text("SearchModels") };
        AutomationProperties.SetName(filter, L.Text("SearchModels"));
        var list = new ListView { MaxHeight = 360, SelectionMode = ListViewSelectionMode.Single, IsItemClickEnabled = true };
        AutomationProperties.SetName(list, L.Text("Models"));
        ConfigureGroupedModelList(filter, list);
        var source = new CollectionViewSource { IsSourceGrouped = true };
        var empty = Caption(L.Text("NoModelsMatchTheseFilters"));
        var panel = new StackPanel { Width = 300, Spacing = 8 };
        panel.Children.Add(filter);
        panel.Children.Add(list);
        panel.Children.Add(empty);
        var flyout = new Flyout { Content = panel, Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        flyout.Opening += (_, _) => { filter.Text = ""; Update(); };
        flyout.Opened += (_, _) => filter.Focus(FocusState.Programmatic);
        filter.TextChanged += (_, _) => Update();
        list.ItemClick += (_, args) =>
        {
            if (args.ClickedItem is not CatalogItem item) return;
            flyout.Hide();
            choose(item);
        };
        return flyout;

        void Update()
        {
            var groups = GroupPickerModels(entries(), filter.Text.Trim());
            source.Source = groups;
            list.ItemsSource = source.View;
            empty.Visibility = groups.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private static void ConfigureGroupedModelList(TextBox filter, ListView list)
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

    private static ModelPickerGroup[] GroupPickerModels(IEnumerable<CatalogItem> models, string term) => models
        .GroupBy(ModelPickerPresentation.ProviderId, StringComparer.OrdinalIgnoreCase)
        .Select(group =>
        {
            var name = group.Key is null ? L.Text("Models") : ModelPickerPresentation.ProviderLabel(group.Key);
            var providerMatches = name.Contains(term, StringComparison.CurrentCultureIgnoreCase)
                || group.Key?.Contains(term, StringComparison.OrdinalIgnoreCase) == true;
            return new ModelPickerGroup(name, group.Select(item => item with { Name = ModelPickerPresentation.Label(item) })
                .Where(item => providerMatches || item.Name.Contains(term, StringComparison.CurrentCultureIgnoreCase)
                    || item.Id.Contains(term, StringComparison.OrdinalIgnoreCase)));
        }).Where(group => group.Count != 0).OrderBy(group => group.Key, StringComparer.CurrentCultureIgnoreCase).ToArray();

    public sealed class ModelPickerGroup(string key, IEnumerable<CatalogItem> models) : List<CatalogItem>(models)
    {
        public string Key { get; } = key;
    }
}

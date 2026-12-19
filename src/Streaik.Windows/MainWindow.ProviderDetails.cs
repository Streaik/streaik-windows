using System.Globalization;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private Action? _refreshProviderDetails;

    private async Task ShowProviderDetailsAsync(ProviderProfile provider, string? country, ProviderCategoryPresentation? category, IReadOnlyList<string> regions,
        IReadOnlyList<CatalogCardLink> links)
    {
        const string generalKey = "general";
        var status = BodyText("");
        status.Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"];
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);

        var general = new StackPanel { Spacing = 10 };
        var badges = new List<Border>();
        if (!string.IsNullOrWhiteSpace(country)) badges.Add(CatalogCard.TextBadge(country));
        if (category is not null) badges.Add(CatalogCard.CategoryBadge(category));
        badges.AddRange(regions.Where(region => !string.IsNullOrWhiteSpace(region)).Select(CatalogCard.TextBadge));
        if (badges.Count > 0) general.Children.Add(CatalogCard.BadgeRow(badges));
        if (!string.IsNullOrWhiteSpace(provider.Description))
        {
            var text = BodyText(provider.Description);
            text.IsTextSelectionEnabled = true;
            general.Children.Add(text);
        }
        if (links.Count > 0)
        {
            var linkRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
            foreach (var link in links) linkRow.Children.Add(CatalogCard.ExternalLinkButton(link));
            general.Children.Add(linkRow);
        }
        general.Children.Add(status);

        var tabs = SectionNavigation(L.Text("ProviderDetails"));
        var generalTab = AddSection(tabs, L.Text("General"), generalKey);
        var generalScroll = SettingsScroll(general);
        var search = new TextBox { MinWidth = 0 }.Localize(TextBox.PlaceholderTextProperty, "Search6d7a3")
            .Localize(AutomationProperties.NameProperty, "SearchModels");
        var empty = Caption("").Localize(TextBlock.TextProperty, "NoModelsMatchTheseFilters");
        AutomationProperties.SetLiveSetting(empty, AutomationLiveSetting.Polite);
        var modelScroll = CatalogScroll(L.Text("Models"), CatalogCard.MeasureModelItemHeight(readOnly: true), out var cards, columns: 2);
        var modelPanel = new Grid { Padding = new(12, 10, 8, 6), RowSpacing = 8 };
        modelPanel.RowDefinitions.Add(new() { Height = GridLength.Auto });
        modelPanel.RowDefinitions.Add(new() { Height = GridLength.Auto });
        modelPanel.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        Place(modelPanel, search, 0);
        Place(modelPanel, empty, 1);
        Place(modelPanel, modelScroll, 2);
        var content = new ContentControl
        {
            IsTabStop = false, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch
        };
        var body = new Grid();
        body.RowDefinitions.Add(new() { Height = GridLength.Auto });
        body.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        Place(body, tabs, 0);
        Place(body, content, 1);

        (string Key, string Label, CatalogItem[] Models)[] groups = [];
        var updatingTabs = false;
        tabs.SelectionChanged += (_, _) => { if (!updatingTabs) ShowSelection(); };
        search.TextChanged += (_, _) => ShowSelection();
        Refresh();
        try
        {
            await ShowSettingsDialogAsync(provider.Name, body, 720, 480, _ => _refreshProviderDetails = Refresh);
        }
        finally { if (_refreshProviderDetails == Refresh) _refreshProviderDetails = null; }

        void Refresh()
        {
            var selected = SelectedFilter(tabs);
            groups = ModelCapabilities.ProviderGroups(provider.Id, _models.Concat(_directModels));
            status.Text = groups.Length != 0 ? "" : L.Text(_connecting ? "LoadingModels" : "NoModelsAvailableForProvider");
            status.Visibility = status.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

            updatingTabs = true;
            while (tabs.MenuItems.Count > 1) tabs.MenuItems.RemoveAt(tabs.MenuItems.Count - 1);
            var next = generalTab;
            foreach (var (key, label, models) in groups)
            {
                var item = AddSection(tabs, $"{L.Text(CatalogModelLabelKey(label))} ({models.Length:N0})", key);
                if (selected == key) next = item;
            }
            tabs.SelectedItem = next;
            updatingTabs = false;
            ShowSelection();
        }

        void ShowSelection()
        {
            var selected = SelectedFilter(tabs);
            var models = groups.FirstOrDefault(group => group.Key == selected).Models;
            if (models is null)
            {
                content.Content = generalScroll;
                return;
            }
            var query = search.Text.Trim();
            var matches = models.Where(model => model.Id.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || model.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                .Select(model => ProviderModelCard(provider, model)).ToArray();
            cards.ItemsSource = matches;
            empty.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            content.Content = modelPanel;
            modelScroll.ChangeView(null, 0, null, disableAnimation: true);
        }
    }

    private CatalogCardData ProviderModelCard(ProviderProfile provider, CatalogItem model)
    {
        var prefix = provider.Id + "/";
        var title = model.Name.Length > prefix.Length && model.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? model.Name[prefix.Length..] : model.Name;
        var pricing = model.Pricing ?? provider.TokenPricing?.GetValueOrDefault(model.Id);
        return ModelCard(model, readOnly: true) with
        {
            Title = title,
            ModelPrices = new(PerMillionTokens("input"), PerMillionTokens("output"))
        };

        decimal? PerMillionTokens(string key)
        {
            if (pricing is not { ValueKind: JsonValueKind.Object } rates || !rates.TryGetProperty(key, out var value)) return null;
            if (value.ValueKind is not (JsonValueKind.Number or JsonValueKind.String)) return null;
            var parsed = value.ValueKind == JsonValueKind.Number ? value.TryGetDecimal(out var rate)
                : decimal.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out rate);
            return parsed && rate is >= 0 and <= (decimal.MaxValue / 1_000_000m) ? rate * 1_000_000m : null;
        }
    }
}

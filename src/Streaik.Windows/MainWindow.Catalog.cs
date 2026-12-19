using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Streaik.Client;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private static readonly (string Key, string Label)[] ProviderTabs = [("all", "All"), ("available", "EnabledProvidersTab")];
    private static readonly (string Key, string Label, Icon Icon)[] ProviderLinkKinds =
    [
        ("homepage", "ProviderLinkWebsite", Icon.Globe), ("docs", "ProviderLinkDocs", Icon.BookOpen),
        ("pricing", "ProviderLinkPricing", Icon.Money), ("termsOfService", "ProviderLinkTerms", Icon.Document),
        ("privacyPolicy", "ProviderLinkPrivacy", Icon.LockClosed), ("console", "ProviderLinkConsole", Icon.Code)
    ];
    private Action? _refreshProviderAvailability;

    private static string CatalogModelLabelKey(string label) => label == "Image" ? "ImageModelType" : label;

    private FrameworkElement BuildCardCatalog(string id, TextBlock heading)
    {
        var providers = id == "providers";
        var catalog = providers ? [] : _models.Concat(_directModels).DistinctBy(model => (model.Id, model.Type)).ToArray();
        var page = new Grid { Padding = new(20, 16, 20, 12), RowSpacing = 12 };
        for (var i = 0; i < 3; i++) page.RowDefinitions.Add(new() { Height = GridLength.Auto });
        page.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        var search = new TextBox().Localize(TextBox.PlaceholderTextProperty, "Search6d7a3");
        search.Localize(AutomationProperties.NameProperty, providers ? "SearchProviders" : "SearchModels");
        var providerFilter = providers ? null : OverviewFilter("FilterProvider", "AllProviders",
            catalog.Select(ModelPickerPresentation.ProviderId).OfType<string>(), ModelPickerPresentation.ProviderLabel);
        var countryFilter = providers ? OverviewFilter("CountryOfOrigin", "AllCountries",
            ProviderDirectory.All.Select(provider => provider.Country).OfType<string>(), code => CountryName(code) ?? code) : null;
        var regionFilter = providers ? OverviewFilter("AIRegion", "AllRegions",
            ProviderDirectory.All.SelectMany(provider => provider.Regions ?? []), ProviderRegionName) : null;
        var filters = providers ? OverviewFilters(search, countryFilter!, regionFilter!) : OverviewFilters(search, providerFilter!);
        var summary = BodyText("");
        summary.Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"];
        AutomationProperties.SetLiveSetting(summary, AutomationLiveSetting.Polite);
        var scroll = CatalogScroll(heading.Text, providers ? CatalogCard.MeasureProviderItemHeight() : CatalogCard.MeasureModelItemHeight(), out var cards);
        var results = new Grid { RowSpacing = 8 };
        results.RowDefinitions.Add(new() { Height = GridLength.Auto });
        results.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        Place(results, summary, 0);
        Place(results, scroll, 1);
        var capabilities = providers ? [] : ModelCapabilities.Tabs(catalog).ToArray();
        var tabs = providers ? FilterTabs(L.Ref("ProviderAvailability"), ProviderTabs)
            : FilterTabs(L.Ref("ModelCapabilities"), capabilities.Select(option => (option.Key, CatalogModelLabelKey(option.Label))));
        if (providers) _refreshProviderAvailability = () => Update(resetScroll: false, availabilityChanged: true);
        Place(page, heading, 0);
        Place(page, filters, 1);
        Place(page, tabs, 2);
        Place(page, results, 3);
        tabs.SelectionChanged += (_, _) => Update(resetScroll: true);
        search.TextChanged += (_, _) => Update(resetScroll: true);
        foreach (var filter in filters.Children.OfType<ComboBox>())
            filter.SelectionChanged += (_, _) => Update(resetScroll: true);
        Update(resetScroll: false);
        return CenterColumn(page, 1120);

        void Update(bool resetScroll, bool availabilityChanged = false)
        {
            var query = search.Text.Trim();
            var selected = SelectedFilter(tabs);
            if (providers)
            {
                var available = _models.Concat(_directModels)
                    .Select(model => ReplyIdentity.ProviderId(ChatTarget.Gateway, model)).OfType<string>()
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var country = OverviewFilterValue(countryFilter);
                var region = OverviewFilterValue(regionFilter);
                var matches = ProviderDirectory.Search(query).Where(provider =>
                    (country is null || string.Equals(provider.Country, country, StringComparison.OrdinalIgnoreCase))
                    && (region is null || provider.Regions?.Contains(region, StringComparer.OrdinalIgnoreCase) == true)).ToArray();
                var enabled = matches.Where(provider => available.Contains(provider.Id)).ToArray();
                for (var i = 0; i < ProviderTabs.Length; i++)
                {
                    var (key, label) = ProviderTabs[i];
                    var count = key == "all" ? matches.Length : enabled.Length;
                    var item = (NavigationViewItem)tabs.MenuItems[i];
                    var title = $"{L.Text(label)} ({count:N0})";
                    if (Equals(item.Content, title)) continue;
                    item.Content = title;
                    AutomationProperties.SetName(item, title);
                }
                // Discovery updates the inactive count without replacing the All grid or disturbing its scroll position.
                if (availabilityChanged && selected == "all") return;
                var visible = selected == "available" ? enabled : matches;
                cards.ItemsSource = visible.Select(ProviderCard).ToArray();
                summary.Text = visible.Length > 0 ? "" : selected == "available" && _connecting ? L.Text("LoadingModels")
                    : selected == "available" && available.Count == 0 && query.Length == 0 && country is null && region is null ? L.Text("NoProvidersHaveAvailableModels")
                    : L.Text("NoProvidersMatchTheseFilters");
            }
            else
            {
                var provider = OverviewFilterValue(providerFilter);
                var matches = catalog.Where(model => (model.Id.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || model.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                    && (provider is null || string.Equals(ModelPickerPresentation.ProviderId(model), provider, StringComparison.OrdinalIgnoreCase))).ToArray();
                var visible = matches.Where(model => ModelCapabilities.Matches(model, selected)).ToArray();
                for (var i = 0; i < capabilities.Length; i++)
                {
                    var (key, label) = capabilities[i];
                    var count = matches.Count(model => ModelCapabilities.Matches(model, key));
                    var item = (NavigationViewItem)tabs.MenuItems[i];
                    var title = $"{L.Text(CatalogModelLabelKey(label))} ({count:N0})";
                    if (!Equals(item.Content, title)) item.Content = title;
                }
                cards.ItemsSource = visible.Select(model => ModelCard(model)).ToArray();
                summary.Text = visible.Length > 0 ? "" : _connecting ? L.Text("LoadingModels")
                    : catalog.Length == 0 ? L.Text("NoModelsDiscoveredCheckYourConnectionAccountOrProviderKeys")
                    : L.Text("NoModelsMatchTheseFilters");
            }
            summary.Visibility = summary.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (resetScroll) scroll.ChangeView(null, 0, null, disableAnimation: true);
        }
    }

    private ScrollViewer CatalogScroll(string name, double minItemHeight, out ItemsRepeater cards, string template = "CatalogCardTemplate", int columns = 3)
    {
        cards = new ItemsRepeater
        {
            ItemTemplate = (DataTemplate)Shell.Resources[template],
            Layout = new UniformGridLayout
            {
                MinItemWidth = CatalogCard.CatalogItemWidth, MinItemHeight = minItemHeight, MinColumnSpacing = 12, MinRowSpacing = 12,
                MaximumRowsOrColumns = columns, ItemsStretch = UniformGridLayoutItemsStretch.Fill
            }
        };
        var scroll = new ScrollViewer
        {
            Content = cards, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, XYFocusKeyboardNavigation = XYFocusKeyboardNavigationMode.Enabled
        };
        AutomationProperties.SetName(scroll, $"{name} results");
        return scroll;
    }

    private CatalogCardData ProviderCard(ProviderProfile provider)
    {
        var country = CountryName(provider.Country);
        // Match the labels in the web Providers view, including categories with no badge.
        var categoryKey = provider.Category switch
        {
            "model_provider" => "ProviderModelBuilder", "gateway_router" => "Gateway",
            "inference_compute" => "ProviderInferenceCompute", "media_voice" => "ProviderMediaVoice",
            "search_data" => "ProviderSearchData", "app_tools" => "ProviderAppsTools", _ => null
        };
        var kind = categoryKey is null ? null : L.Text(categoryKey);
        var regions = (provider.Regions ?? []).Select(ProviderRegionName).ToArray();
        var links = new List<CatalogCardLink>();
        foreach (var (key, label, icon) in ProviderLinkKinds)
            if (provider.PublicLink(key) is { } uri)
                links.Add(new(uri, icon, label));
        return new(provider.Name, provider.Id, country, provider.Description, kind, string.Join(" · ", regions), provider,
            async () => await ShowProviderDetailsAsync(provider, country, kind, regions, links),
            IconOnlyDetails: true, ProviderLinks: links);
    }

    private CatalogCardData ModelCard(CatalogItem model, bool readOnly = false)
    {
        var providerId = ReplyIdentity.ProviderId(ChatTarget.Gateway, model);
        var brand = providerId is null ? null : ProviderDirectory.Find(providerId);
        var provider = brand?.Name ?? providerId;
        var kind = L.Text(CatalogModelLabelKey(ModelCapabilities.Type(model).Label));
        var tags = string.Join(" · ", model.Tags.Where(tag => !string.IsNullOrWhiteSpace(tag)));
        var capabilities = string.Join(" · ", new[]
        {
            model.ContextWindow is int window ? $"{window:N0} context" : null,
            model.MaxTokens is int limit ? $"{limit:N0} output" : null,
            tags
        }.Where(value => !string.IsNullOrWhiteSpace(value)));
        var direct = !readOnly && _directModels.Any(item => item.Id == model.Id) && (ModelChatRoute.Target == ChatTarget.Direct
            || !GatewayChatModels.Any(item => item.Id == model.Id));
        return new(model.Name, model.Id, provider, model.Description, kind, tags, brand,
            async () => await ShowCatalogDetailsAsync(model.Name, model.Id, model.Description, kind, provider, capabilities),
            !readOnly && (ChatOptionsForGateway(model) || !direct && (model.SupportsOmnio() || model.SupportsGeminiLiveInteraction() || model.SupportsOpenAIRealtime() || model.SupportsAgentVoice()))
                ? () => StartCatalogChat(direct ? ChatTarget.Direct : ChatTarget.Gateway, model) : null,
            ModelLimits: new(model.ContextWindow, model.MaxTokens), ReadOnly: readOnly,
            Favorite: readOnly ? null : FavoriteForCard(FavoriteKind.Model, CatalogFavorites.ModelKey(model)));
    }

    private Task ShowCatalogDetailsAsync(string title, string id, string? description, string? kind, string? subtitle, string hint)
    {
        var panel = new StackPanel { Spacing = 12 };
        foreach (var value in new[] { id, description, kind, subtitle, hint }.Where(value => !string.IsNullOrWhiteSpace(value)))
        {
            var text = BodyText(value!);
            text.IsTextSelectionEnabled = true;
            panel.Children.Add(text);
        }
        return ShowSettingsDialogAsync(title, SettingsScroll(panel), 520, 310);
    }

    private static string? CountryName(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;
        try { return new RegionInfo(code).EnglishName; }
        catch (ArgumentException) { return code; }
    }

    private static string ProviderRegionName(string region) => region == "World" ? L.Text("ProviderRegionWorld") : region;
}

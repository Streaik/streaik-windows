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
    private static readonly ProviderCategoryPresentation[] ProviderCategories =
    [
        new("model_provider", "ProviderModelBuilder", Icon.BrainCircuit),
        new("gateway_router", "Gateway", Icon.ArrowRouting),
        new("inference_compute", "ProviderInferenceCompute", Icon.Desktop),
        new("media_voice", "ProviderMediaVoice", Icon.Mic),
        new("search_data", "ProviderSearchData", Icon.Search),
        new("app_tools", "ProviderAppsTools", Icon.Toolbox)
    ];
    private static readonly (string Key, string Label, Icon Icon)[] ProviderTabs =
    [
        ("all", "All", Icon.Apps), ("available", "EnabledProvidersTab", Icon.Checkmark),
        .. ProviderCategories.Select(category => (category.Key, category.LabelKey, category.Icon))
    ];
    private static readonly (string Key, string Label, Icon Icon)[] ProviderLinkKinds =
    [
        ("homepage", "ProviderLinkWebsite", Icon.Globe), ("docs", "ProviderLinkDocs", Icon.BookOpen),
        ("pricing", "ProviderLinkPricing", Icon.Money), ("termsOfService", "ProviderLinkTerms", Icon.Document),
        ("privacyPolicy", "ProviderLinkPrivacy", Icon.LockClosed), ("console", "ProviderLinkConsole", Icon.Code)
    ];
    private Action? _refreshProviderAvailability;

    private static string CatalogModelLabelKey(string label) => label switch
    {
        "Image" => "ImageModelType",
        "Speech" => "SpeechModelType",
        _ => label
    };

    private static readonly Dictionary<string, (string LabelKey, Icon Icon)> ModelTagBadges = new(StringComparer.OrdinalIgnoreCase)
    {
        ["voice"] = ("Voice", Icon.Speaker2), ["agent"] = ("Agent", Icon.Bot),
        ["realtime"] = ("Realtime", Icon.Pulse), ["video"] = ("Video", Icon.Video), ["steering"] = ("Steering", Icon.ArrowRouting),
    };

    private static Icon CatalogModelIcon(string key) => ModelTagBadges.TryGetValue(key, out var badge) ? badge.Icon : key switch
    {
        "all" => Icon.Apps, "language" => Icon.Chat, "image" => Icon.ImageMultiple, "decision" => Icon.BranchFork,
        "reranking" => Icon.TextSortAscending, "speech" => Icon.Mic, "transcription" => Icon.DocumentText,
        "embedding" => Icon.GridDots, "audio" => Icon.Speaker2, "moderation" => Icon.ShieldCheckmark, _ => Icon.Shapes,
    };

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
            ProviderDirectory.All.SelectMany(ProviderRegions), ProviderRegionName) : null;
        var rows = CatalogExport.ModelRows(_models, _directModels);
        var download = CatalogDownload(providers ? "providers.csv" : "models.csv", () => rows,
            (stream, records, ct) => stream.WriteAsync(providers ? CatalogExport.ProvidersCsv() : CatalogExport.Csv(records), ct).AsTask());
        download.IsEnabled = providers || rows.Any();
        var filters = providers ? OverviewFilters(search, download, countryFilter!, regionFilter!) : OverviewFilters(search, download, providerFilter!);
        var summary = BodyText("");
        summary.Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"];
        AutomationProperties.SetLiveSetting(summary, AutomationLiveSetting.Polite);
        var scroll = CatalogScroll(heading.Text, providers ? CatalogCard.MeasureProviderItemHeight(ProviderCategories[0]) : CatalogCard.MeasureModelItemHeight(), out var cards);
        var results = new Grid { RowSpacing = 8 };
        results.RowDefinitions.Add(new() { Height = GridLength.Auto });
        results.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        var previewError = new InfoBar { Severity = InfoBarSeverity.Error };
        Place(results, providers ? summary : new StackPanel { Children = { summary, previewError } }, 0);
        Place(results, scroll, 1);
        var capabilities = providers ? [] : ModelCapabilities.Tabs(catalog).ToArray();
        var tabs = providers ? BuildProviderTabs() : BuildModelTabs(capabilities);
        var world = providers ? new ProviderWorldMap() : null;
        if (providers) _refreshProviderAvailability = () => Update(resetScroll: false, availabilityChanged: true);
        Place(page, heading, 0);
        Place(page, filters, 1);
        Place(page, tabs, 2);
        Place(page, world is null ? results : ProviderViews(results, world, countryFilter!), 3);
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
                    && (region is null || ProviderRegions(provider).Contains(region, StringComparer.OrdinalIgnoreCase))).ToArray();
                var enabled = matches.Where(provider => available.Contains(provider.Id)).ToArray();
                var byCategory = matches.ToLookup(provider => provider.Category);
                for (var i = 0; i < ProviderTabs.Length; i++)
                {
                    var (key, label, _) = ProviderTabs[i];
                    var count = key switch { "all" => matches.Length, "available" => enabled.Length, _ => byCategory[key].Count() };
                    var item = (NavigationViewItem)tabs.MenuItems[i];
                    var title = $"{L.Text(label)} ({count:N0})";
                    if (Equals(item.Content, title)) continue;
                    item.Content = title;
                    AutomationProperties.SetName(item, title);
                    ToolTipService.SetToolTip(item, title);
                }
                var visible = selected switch { "all" => matches, "available" => enabled, _ => byCategory[selected].ToArray() };
                // Discovery changes Enabled, not the directory or its category grids.
                if (!availabilityChanged || selected == "available") cards.ItemsSource = visible.Select(ProviderCard).ToArray();
                world!.Update(visible);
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
                    if (Equals(item.Content, title)) continue;
                    item.Content = title;
                    AutomationProperties.SetName(item, title);
                    ToolTipService.SetToolTip(item, title);
                }
                cards.ItemsSource = visible.Select(model => ModelCard(model, previewError: previewError)).ToArray();
                summary.Text = visible.Length > 0 ? "" : _connecting ? L.Text("LoadingModels")
                    : catalog.Length == 0 ? L.Text("NoModelsDiscoveredCheckYourConnectionAccountOrProviderKeys")
                    : L.Text("NoModelsMatchTheseFilters");
            }
            summary.Visibility = summary.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (resetScroll) scroll.ChangeView(null, 0, null, disableAnimation: true);
        }
    }

    private static NavigationView ProviderViews(Grid cards, ProviderWorldMap world, ComboBox countryFilter)
    {
        var views = SectionNavigation("", NavigationViewPaneDisplayMode.LeftCompact)
            .Localize(AutomationProperties.NameProperty, "Providers");
        views.IsPaneOpen = false;
        views.CompactPaneLength = 48;
        AddView("ProviderCards", Icon.Apps, cards);
        AddView("ProviderMap", Icon.Globe, world.View);
        views.Content = SectionContent(views);
        foreach (var item in countryFilter.Items.OfType<ComboBoxItem>())
        {
            if (item.Tag is not string code) continue;
            world.Countries[code] = () =>
            {
                views.SelectedItem = views.MenuItems[0];
                countryFilter.SelectedItem = item;
                ((NavigationViewItem)views.SelectedItem).Focus(FocusState.Programmatic);
            };
        }
        return views;

        void AddView(string key, Icon icon, FrameworkElement panel)
        {
            var item = new NavigationViewItem { Tag = panel, Icon = FluentIconOf(icon) };
            item.Localize(AutomationProperties.NameProperty, key).Localize(ToolTipService.ToolTipProperty, key);
            views.MenuItems.Add(item);
        }
    }

    private static NavigationView BuildModelTabs(IEnumerable<(string Key, string Label)> capabilities)
    {
        var tabs = SectionNavigation("").Localize(AutomationProperties.NameProperty, "ModelCapabilities");
        foreach (var (key, label) in capabilities) AddSection(tabs, L.Text(CatalogModelLabelKey(label)), key, FluentIconOf(CatalogModelIcon(key)));
        tabs.SelectedItem = tabs.MenuItems[0];
        return tabs;
    }

    private static NavigationView BuildProviderTabs()
    {
        var tabs = SectionNavigation("").Localize(AutomationProperties.NameProperty, "ProviderAvailability");
        foreach (var (key, label, icon) in ProviderTabs) AddSection(tabs, L.Text(label), key, FluentIconOf(icon));
        tabs.SelectedItem = tabs.MenuItems[0];
        return tabs;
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
        var category = Array.Find(ProviderCategories, entry => entry.Key == provider.Category);
        var regions = ProviderRegions(provider).Select(ProviderRegionName).ToArray();
        var links = new List<CatalogCardLink>();
        foreach (var (key, label, icon) in ProviderLinkKinds)
            if (provider.PublicLink(key) is { } uri)
                links.Add(new(uri, icon, label));
        return new(provider.Name, provider.Id, country, provider.Description, null, string.Join(" · ", regions), provider,
            async () => await ShowProviderDetailsAsync(provider, country, category, regions, links),
            IconOnlyDetails: true, ProviderLinks: links, ProviderCategory: category);
    }

    private CatalogCardData ModelCard(CatalogItem model, bool readOnly = false, InfoBar? previewError = null)
    {
        var providerId = ReplyIdentity.ProviderId(ChatTarget.Gateway, model);
        var brand = providerId is null ? null : ProviderDirectory.Find(providerId);
        var provider = brand?.Name ?? providerId;
        var kind = L.Text(CatalogModelLabelKey(ModelCapabilities.Type(model).Label));
        var tags = model.Tags.Where(tag => !string.IsNullOrWhiteSpace(tag)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var badges = tags.Where(ModelTagBadges.ContainsKey).Select(tag => ModelTagBadges[tag]).ToArray();
        var capabilities = string.Join(" · ", new[]
        {
            model.ContextWindow is int window ? $"{window:N0} context" : null,
            model.MaxTokens is int limit ? $"{limit:N0} output" : null,
            string.Join(" · ", tags.Select(tag => ModelTagBadges.TryGetValue(tag, out var badge) ? L.Text(badge.LabelKey) : tag))
        }.Where(value => !string.IsNullOrWhiteSpace(value)));
        var direct = !readOnly && _directModels.Any(item => item.Id == model.Id) && (ModelChatRoute.Target == ChatTarget.Direct
            || !GatewayChatModels.Any(item => item.Id == model.Id));
        return new(model.Name, model.Id, provider, model.Description, kind,
            string.Join(" · ", tags.Where(tag => !ModelTagBadges.ContainsKey(tag))), brand,
            async () => await ShowCatalogDetailsAsync(model.Name, model.Id, model.Description, kind, provider, capabilities),
            !readOnly && (ChatOptionsForGateway(model) || !direct && (model.SupportsOmnio() || model.SupportsGeminiLiveInteraction() || model.SupportsOpenAIRealtime() || model.SupportsAgentVoice() || model.SupportsOrbitali() || model.SupportsTelenow() || model.SupportsDb60() || model.SupportsPhonic() || model.SupportsSuisseSpeech() || model.SupportsLison() || model.SupportsAmphion()))
                ? () => StartCatalogChat(direct ? ChatTarget.Direct : ChatTarget.Gateway, model) : null,
            LaunchControl: previewError is not null && ModelCapabilities.Matches(model, "voice") ? () => ModelPreviewButton(model, previewError) : null,
            ModelLimits: new(model.ContextWindow, model.MaxTokens), ReadOnly: readOnly, ModelBadges: badges,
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

    private static readonly string[] WorldRegion = ["World"];
    private static IEnumerable<string> ProviderRegions(ProviderProfile provider) => provider.Regions is { Count: > 0 } regions ? regions : WorldRegion;

    private static string ProviderRegionName(string region) => region == "World" ? L.Text("ProviderRegionWorld") : region;
}

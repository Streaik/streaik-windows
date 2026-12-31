using System.Text.Json;
using FluentIcons.WinUI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Streaik.Client;
using Windows.ApplicationModel.DataTransfer;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    internal async Task RunProviderDetailsSmokeAsync(bool mapOnly = false)
    {
        await WaitFor(() => !_connecting && _models.Count > 0 && CanShowSettings);
        L.Use(UiLanguage.English);
        var catalog = _models;
        _models = [];
        _connecting = true;
        ShowPage("providers");
        var overviewTabs = VideoVisuals<NavigationView>(PageHost).Single(tab => AutomationProperties.GetName(tab) == "Provider availability");
        var providerSearch = VideoVisuals<TextBox>(PageHost).Single(input => AutomationProperties.GetName(input) == "Search providers");
        var country = VideoVisuals<ComboBox>(PageHost).Single(filter => AutomationProperties.GetName(filter) == "Country of origin");
        var region = VideoVisuals<ComboBox>(PageHost).Single(filter => AutomationProperties.GetName(filter) == "AI region");
        ItemsRepeater? repeater = null;
        await WaitFor(() => (repeater = VideoVisuals<ItemsRepeater>(PageHost).SingleOrDefault(view => view.ItemsSource is IEnumerable<CatalogCardData>)) is not null);
        var overviewCards = repeater!;
        var views = VideoVisuals<NavigationView>(PageHost).Single(view => AutomationProperties.GetName(view) == "Providers");
        var viewItems = views.MenuItems.OfType<NavigationViewItem>().ToArray();
        Check(views.PaneDisplayMode == NavigationViewPaneDisplayMode.LeftCompact && ReferenceEquals(views.SelectedItem, viewItems[0])
            && viewItems.All(item => item.Content is null && item.Icon != null)
            && viewItems.Select(ToolTipService.GetToolTip).SequenceEqual(new[] { "Cards", "Map" }), "Provider view tabs must be icon-only.");
        views.SelectedItem = viewItems[1];
        var map = (Viewbox)viewItems[1].Tag;
        await WaitFor(() => map.Child is Canvas && map.ActualWidth > 0);
        var shapes = ((Canvas)map.Child).Children.OfType<Microsoft.UI.Xaml.Shapes.Shape>().ToDictionary(shape => (string)shape.Tag);
        foreach (var group in ProviderDirectory.All.Where(p => !string.IsNullOrWhiteSpace(p.Country)).GroupBy(p => p.Country!))
        {
            var shape = shapes[group.Key];
            Check(shape.IsTabStop && shape.Visibility == Visibility.Visible && shape.Opacity > 0.13
                && Equals(ToolTipService.GetToolTip(shape), L.Text(group.Count() == 1 ? "ProviderMapOne" : "ProviderMapMany",
                    L.RegionName(group.Key), group.Count())), $"Map count mismatch for {group.Key}.");
        }
        Check(shapes["SG"] is Microsoft.UI.Xaml.Shapes.Ellipse && shapes["US"] is Microsoft.UI.Xaml.Shapes.Path,
            "Expected a Singapore marker and a native United States path.");
        L.Use("nl");
        overviewTabs.SelectedItem = overviewTabs.MenuItems[1];
        await WaitFor(() => shapes["SG"].Visibility == Visibility.Collapsed);
        var us = shapes["US"];
        Check(Equals(ToolTipService.GetToolTip(us), "Verenigde Staten: 0 providers"),
            $"Expected a localized empty Enabled tooltip, got {ToolTipService.GetToolTip(us)}.");
        Check(Math.Abs(us.Opacity - 0.13) < 0.001, $"Expected neutral land, got opacity {us.Opacity}.");
        L.Use(UiLanguage.English);
        overviewTabs.SelectedItem = overviewTabs.MenuItems[0];
        views.SelectedItem = viewItems[0];
        await WaitFor(() => overviewCards.IsLoaded);
        if (mapOnly) return;
        (string Key, string Label, Icon Icon)[] categories =
        [
            ("model_provider", "Model builder", Icon.BrainCircuit), ("gateway_router", "Gateway", Icon.ArrowRouting),
            ("inference_compute", "Compute", Icon.Desktop), ("media_voice", "Media", Icon.Mic),
            ("search_data", "Search", Icon.Search), ("app_tools", "Tools", Icon.Toolbox)
        ];
        var overviewItems = overviewTabs.MenuItems.OfType<NavigationViewItem>().ToArray();
        CheckProviderCounts(ProviderDirectory.All, 0);
        Check(overviewItems.Skip(2).Select(item => ((string)item.Tag, ((FluentIcon)item.Icon).Icon))
            .SequenceEqual(categories.Select(category => (category.Key, category.Icon))), "Provider categories must have a fixed order and distinct icons.");
        var modelBuilders = overviewItems[2];
        providerSearch.Text = "Pyrois";
        region.SelectedItem = region.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Tag, "World"));
        Check(ProviderDirectory.Find("pyrois") is { Regions: null or { Count: 0 } }, "Pyrois is the missing-region fixture.");
        await WaitFor(() => VideoVisuals<CatalogCard>(overviewCards).Any(card => card.DataContext is CatalogCardData { Id: "pyrois", Hint: "World" }
            && VideoVisuals<FluentIcon>(card).Any(icon => icon.Icon == Icon.Globe)));
        providerSearch.Text = "OpenAI";
        country.SelectedItem = country.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Tag, "US"));
        var matching = ProviderDirectory.Search("OpenAI").Where(provider => provider.Country == "US"
            && (provider.Regions is not { Count: > 0 } || provider.Regions.Contains("World"))).ToArray();
        CheckProviderCounts(matching, 0);

        overviewTabs.SelectedItem = modelBuilders;
        await WaitFor(() => ((IEnumerable<CatalogCardData>)overviewCards.ItemsSource).Select(card => card.Id)
            .SequenceEqual(matching.Where(provider => provider.Category == "model_provider").Select(provider => provider.Id)));
        var categoryCards = overviewCards.ItemsSource;
        _models = catalog.Where(model => ReplyIdentity.ProviderId(ChatTarget.Gateway, model) == "openai").ToArray();
        Check(_models.Count > 1, "The discovery fixture needs more than one model from the same provider.");
        _refreshProviderAvailability?.Invoke();
        CheckProviderCounts(matching, 1);
        Check(ReferenceEquals(overviewTabs.SelectedItem, modelBuilders) && ReferenceEquals(categoryCards, overviewCards.ItemsSource),
            "Discovery must update the inactive Enabled count without replacing the selected category grid.");
        overviewTabs.SelectedItem = overviewTabs.MenuItems[1];
        await WaitFor(() => ((IEnumerable<CatalogCardData>)overviewCards.ItemsSource).Select(card => card.Id).SequenceEqual(new[] { "openai" }));
        overviewTabs.SelectedItem = modelBuilders;
        providerSearch.Text = "provider-not-in-directory-fixture";
        await WaitFor(() => Equals(((NavigationViewItem)overviewTabs.MenuItems[0]).Content, "All (0)"));
        CheckProviderCounts([], 0);
        Check(ReferenceEquals(overviewTabs.SelectedItem, modelBuilders) && !((IEnumerable<CatalogCardData>)overviewCards.ItemsSource).Any(),
            "An empty category must stay selected and show no cards.");
        providerSearch.Text = "OpenAI";
        _models = [];
        _refreshProviderAvailability?.Invoke();

        Button? opener = null;
        await WaitFor(() => (opener = VideoVisuals<Button>(PageHost).FirstOrDefault(button => AutomationProperties.GetName(button) == "Details: OpenAI")) is not null);
        var openAiCard = VideoVisuals<CatalogCard>(overviewCards).Single(card => card.DataContext is CatalogCardData { Id: "openai" });
        Check(VideoVisuals<FluentIcon>(openAiCard).Any(icon => icon.Icon == ((FluentIcon)modelBuilders.Icon).Icon),
            "The card badge icon must match its category tab.");
        var docs = VideoVisuals<HyperlinkButton>(openAiCard).Single(link => AutomationProperties.GetName(link) == "Docs");
        L.Use("nl");
        _refreshProviderAvailability?.Invoke();
        Check(Equals(((NavigationViewItem)overviewTabs.MenuItems[1]).Content, "Ingeschakeld (0)")
            && AutomationProperties.GetName(overviewItems[4]) == "Rekenkracht (0)"
            && AutomationProperties.GetName(modelBuilders) == $"Modelontwikkelaar ({matching.Count(provider => provider.Category == "model_provider"):N0})"
            && VideoVisuals<TextBlock>(openAiCard).Any(text => text.Text == "Modelontwikkelaar")
            && AutomationProperties.GetName(docs) == "Documentatie" && Equals(ToolTipService.GetToolTip(docs), "Documentatie"),
            "The tabs, category badge and links should honor the UI language.");
        L.Use(UiLanguage.English);
        _refreshProviderAvailability?.Invoke();
        Invoke(opener!);
        await WaitFor(() => _settingsDialog is { IsLoaded: true });
        var dialog = _settingsDialog!;
        var body = (Grid)dialog.Content;
        var tabs = body.Children.OfType<NavigationView>().Single();
        var overview = (StackPanel)VideoVisuals<ScrollViewer>(body).Single(scroll => scroll.Content is StackPanel).Content;
        Check(Equals(dialog.Title, "OpenAI") && tabs.PaneDisplayMode == NavigationViewPaneDisplayMode.Top
            && tabs.MenuItems.Count == 1 && tabs.SelectedItem is NavigationViewItem { Content: "General" }
            && VideoVisuals<TextBlock>(body).Any(text => text.Text == L.Text("LoadingModels")),
            "Provider details did not open on General while loading.");
        Check(overview.Children[0] is RichTextBlock generalBadges && Badges(generalBadges)
                .Select(badge => badge.Child is Panel row ? row.Children.OfType<TextBlock>().Single().Text : ((TextBlock)badge.Child).Text)
                .SequenceEqual(new[] { "United States", L.Text("ProviderModelBuilder"), L.Text("ProviderRegionWorld") })
            && Badges(generalBadges).ElementAt(1).Child is Panel categoryBadge
            && categoryBadge.Children.OfType<FluentIcon>().Single().Icon == ((FluentIcon)modelBuilders.Icon).Icon
            && Badges(generalBadges).ElementAt(2).Child is Panel regionBadge && regionBadge.Children.OfType<FluentIcon>().Single().Icon == Icon.Globe
            && overview.Children[1] is TextBlock description && description.Text == ProviderDirectory.Find("openai")!.Description
            && overview.Children[2] is StackPanel links && links.Children.OfType<HyperlinkButton>().Any(link =>
                link.NavigateUri?.Scheme == Uri.UriSchemeHttps && AutomationProperties.GetName(link) == "Docs"
                && Equals(ToolTipService.GetToolTip(link), "Docs"))
            && !VideoVisuals<TextBlock>(overview).Any(text => text.Text == "openai"),
            "General must place the country, type, and region badges before the description and links, without the provider ID.");

        const string imageDescription = "Fixture image model description.";
        _models = catalog.Select(model => model.Id switch
        {
            Edition.ImageWinner => model with
            {
                Name = model.Id, Description = imageDescription,
                Pricing = JsonSerializer.SerializeToElement(new { input = "0.00000125", output = 0.000005m, cacheRead = 0.0000001m, cacheWrite = 0.0000002m })
            },
            Edition.VideoOther => model with { Pricing = JsonSerializer.SerializeToElement(new { output = 0m, cacheRead = 0.0000001m }) },
            _ => model
        }).ToArray();
        _connecting = false;
        _refreshProviderDetails?.Invoke();
        var entries = tabs.MenuItems.OfType<NavigationViewItem>().ToArray();
        Check(entries.Select(item => item.Content).SequenceEqual(new object[] {
            "General", "Language (2)", "Image (1)", "Decision (1)", "Realtime (2)", "Transcription (2)", "Video (1)"
        }) && ReferenceEquals(tabs.SelectedItem, entries[0]),
            $"Provider tabs did not update from the available catalog: {string.Join(", ", entries.Select(item => item.Content))}.");

        var scale = Shell.XamlRoot.RasterizationScale;
        var width = body.Width;
        AppWindow.Resize(new((int)(540 * scale), (int)(650 * scale)));
        await WaitFor(() => body.Width < width);
        tabs.SelectedItem = entries[2];
        await WaitFor(() => VideoVisuals<CatalogCard>(body).Any(card => card.DataContext is CatalogCardData { Id: Edition.ImageWinner }));
        var cards = VideoVisuals<ItemsRepeater>(body).Single(repeater => repeater.ItemsSource is IEnumerable<CatalogCardData>);
        var search = VideoVisuals<TextBox>(body).Single(input => AutomationProperties.GetName(input) == "Search models");
        Check(search.PlaceholderText == "Search..." && search.Header is null, "Model search must only show the standard placeholder.");
        var imageCard = VideoVisuals<CatalogCard>(cards).Single();
        var title = Edition.ImageWinner["openai/".Length..];
        var text = VideoVisuals<TextBlock>(imageCard).Select(block => block.Text).ToArray();
        Check(VisibleModels().Single() is { Id: Edition.ImageWinner, ReadOnly: true } && text.Contains(title)
            && text.Contains(imageDescription) && !text.Contains(Edition.ImageWinner),
            "Provider image card must show the short title and description, not the full ID or another provider’s models.");
        Check(PriceBadges(imageCard).SequenceEqual(new[] {
            (Icon.ArrowImport, "$1.25", L.Text("ModelInputPrice", "1.25")),
            (Icon.ArrowExport, "$5.00", L.Text("ModelOutputPrice", "5.00"))
        }), "Show distinct input and output price badges with readable amounts and units, without cache prices.");

        var copy = VideoVisuals<Button>(imageCard).Single();
        Check(AutomationProperties.GetName(copy) == L.Text("CopyModelID", Edition.ImageWinner), "The only action must be Copy model ID.");
        Invoke(copy);
        await WaitFor(() => !string.IsNullOrEmpty(AutomationProperties.GetItemStatus(copy)));
        Check(AutomationProperties.GetItemStatus(copy) == L.Text("Copied") && await Clipboard.GetContent().GetTextAsync() == Edition.ImageWinner,
            "Copy did not write the full model ID to the clipboard.");

        search.Text = "  OPENAI/GPT-IMAGE  ";
        await WaitFor(() => VisibleModels().SingleOrDefault()?.Id == Edition.ImageWinner);
        search.Text = "imagen-fixture";
        await WaitFor(() => VisibleModels().Length == 0);
        Check(VideoVisuals<TextBlock>(body).Any(block => block.Visibility == Visibility.Visible && block.Text == L.Text("NoModelsMatchTheseFilters")),
            "An unmatched search should show the empty state without leaking models from another provider.");
        _refreshProviderDetails?.Invoke();
        Check(tabs.SelectedItem is NavigationViewItem { Tag: "image" } && VisibleModels().Length == 0,
            "Refreshing should keep the selected tab and its current filter.");

        tabs.SelectedItem = tabs.MenuItems.OfType<NavigationViewItem>().Single(tab => Equals(tab.Tag, "video"));
        search.Text = "OTHER VIDEO";
        await WaitFor(() => VideoVisuals<CatalogCard>(cards).Any(card => card.DataContext is CatalogCardData { Id: Edition.VideoOther }));
        var videoCard = VideoVisuals<CatalogCard>(cards).Single();
        Check(VisibleModels().Single() is { Title: "Other Video" }
            && PriceBadges(videoCard).SequenceEqual(new[] { (Icon.ArrowExport, "$0.00", L.Text("ModelOutputPrice", "0.00")) }),
            "Searching by display name must work on other tabs; a zero price is available and missing input is not.");
        dialog.Hide();
        await WaitFor(() => _settingsDialog is null && _refreshProviderDetails is null);

        Invoke(opener!);
        await WaitFor(() => _settingsDialog is { IsLoaded: true });
        Check(((Grid)_settingsDialog!.Content).Children.OfType<NavigationView>().Single().SelectedItem
            is NavigationViewItem { Content: "General" }, "Reopening should reset to General.");
        _settingsDialog.Hide();
        await WaitFor(() => _settingsDialog is null);

        await WaitFor(() => VideoVisuals<Button>(overviewTabs).Any(button => button.Name == "TopNavOverflowButton" && button.ActualWidth > 0 && button.Visibility == Visibility.Visible));
        await CheckModelOverviewAsync();

        void CheckProviderCounts(IReadOnlyList<ProviderProfile> matches, int enabled)
        {
            string[] expected = [$"All ({matches.Count:N0})", $"Enabled ({enabled:N0})",
                .. categories.Select(category => $"{category.Label} ({matches.Count(provider => provider.Category == category.Key):N0})")];
            Check(overviewItems.Select(item => item.Content as string).SequenceEqual(expected)
                && overviewItems.Select(AutomationProperties.GetName).SequenceEqual(expected),
                $"Expected provider tabs {string.Join(", ", expected)}, got {string.Join(", ", overviewItems.Select(item => item.Content))}.");
        }

        CatalogCardData[] VisibleModels() => ((IEnumerable<CatalogCardData>)cards.ItemsSource).ToArray();

        static IEnumerable<Border> Badges(RichTextBlock row) => row.Blocks.OfType<Paragraph>()
            .SelectMany(paragraph => paragraph.Inlines.OfType<InlineUIContainer>()).Select(container => (Border)container.Child);

        static IEnumerable<(Icon, string, string)> PriceBadges(CatalogCard card) => VideoVisuals<RichTextBlock>(card).SelectMany(Badges)
            .Select(badge => (((Grid)badge.Child).Children.OfType<FluentIcons.WinUI.FluentIcon>().Single().Icon,
                ((Grid)badge.Child).Children.OfType<TextBlock>().Single().Text, ToolTipService.GetToolTip(badge) as string ?? ""))
            .Where(badge => badge.Icon is Icon.ArrowImport or Icon.ArrowExport);
    }

    private async Task CheckModelOverviewAsync()
    {
        (string Key, Icon Icon)[] categories =
        [
            ("all", Icon.Apps), ("agent", Icon.Bot), ("voice", Icon.Speaker2), ("language", Icon.Chat),
            ("image", Icon.ImageMultiple), ("decision", Icon.BranchFork), ("reranking", Icon.TextSortAscending), ("realtime", Icon.Pulse),
            ("speech", Icon.Mic), ("transcription", Icon.DocumentText), ("video", Icon.Video), ("embedding", Icon.GridDots),
            ("audio", Icon.Speaker2), ("other", Icon.Shapes),
        ];
        _models = categories.Skip(3).Where(category => category.Key != "realtime")
            .Select(category => new CatalogItem($"openai/test-{category.Key}", $"Fixture {category.Key}", null, [], category.Key) with
            {
                Tags = category.Key switch
                {
                    "audio" => ["voice", "Realtime", "video", "VIDEO"], "language" => ["agent", "steering"], _ => [],
                }
            }).ToArray();

        foreach (var (language, retrieval, realtime, video, steering) in new[]
        {
            (UiLanguage.English, "Retrieval", "Realtime", "Video", "Steering"),
            (UiLanguage.Dutch, "Opzoeken", "Realtime", "Video", "Sturen"),
            (UiLanguage.Spanish, "Recuperación", "Tiempo real", "Vídeo", "Control"),
        })
        {
            L.Use(language);
            ShowPage("models");
            var tabs = VideoVisuals<NavigationView>(PageHost).Single(tab => AutomationProperties.GetName(tab) == L.Text("ModelCapabilities"));
            var items = tabs.MenuItems.OfType<NavigationViewItem>().ToArray();
            await WaitFor(() => VideoVisuals<Button>(tabs).Any(button => button.Name == "TopNavOverflowButton" && button.ActualWidth > 0 && button.Visibility == Visibility.Visible));
            Check(items.Select(item => ((string)item.Tag, ((FluentIcon)item.Icon).Icon)).SequenceEqual(categories)
                && items.All(item => Equals(item.Content, AutomationProperties.GetName(item))),
                "Every model tab, including overflow, must have its glyph and accessible count.");
            var retrievalTab = items.Single(item => Equals(item.Tag, "embedding"));
            Check(Equals(retrievalTab.Content, $"{retrieval} (1)")
                && Equals(items.Single(item => Equals(item.Tag, "video")).Content, $"{video} (1)"),
                "Retrieval must be localized; video capability tags must not count as video models.");
            var audioCard = await SelectModelAsync("realtime", "openai/test-audio");
            Check(TagBadges(audioCard).SequenceEqual(new[] { (Icon.Speaker2, L.Text("Voice")), (Icon.Pulse, realtime), (Icon.Video, video) }),
                "Live audio must render independent, localized icon badges with no duplicate Video badge.");
            var agentCard = await SelectModelAsync("agent", "openai/test-language");
            Check(TagBadges(agentCard).SequenceEqual(new[] { (Icon.Bot, L.Text("Agent")), (Icon.ArrowRouting, steering) }),
                "Steering must have its own localized route badge.");
            var retrievalCard = await SelectModelAsync("embedding", "openai/test-embedding");
            Check(VideoVisuals<TextBlock>(retrievalCard).Any(text => text.Text == retrieval) && !TagBadges(retrievalCard).Any(),
                "The embedding model must show its localized type without any unadvertised capability badges.");

            async Task<CatalogCard> SelectModelAsync(string tab, string id)
            {
                tabs.SelectedItem = items.Single(item => Equals(item.Tag, tab));
                CatalogCard? card = null;
                await WaitFor(() => (card = VideoVisuals<CatalogCard>(PageHost).FirstOrDefault(candidate =>
                    candidate.DataContext is CatalogCardData data && data.Id == id && candidate.ActualHeight > 0)) is not null);
                return card!;
            }
        }

        static IEnumerable<(Icon, string)> TagBadges(CatalogCard card) => VideoVisuals<RichTextBlock>(card)
            .SelectMany(row => row.Blocks.OfType<Paragraph>()).SelectMany(paragraph => paragraph.Inlines.OfType<InlineUIContainer>())
            .Select(container => (Grid)((Border)container.Child).Child)
            .Select(badge => (badge.Children.OfType<FluentIcon>().Single().Icon, badge.Children.OfType<TextBlock>().Single().Text));
    }
}

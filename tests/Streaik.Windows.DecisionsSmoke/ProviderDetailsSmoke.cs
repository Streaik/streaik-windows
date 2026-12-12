using System.Text.Json;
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
    internal async Task RunProviderDetailsSmokeAsync()
    {
        await WaitFor(() => !_connecting && _models.Count > 0 && CanShowSettings);
        L.Use(UiLanguage.English);
        var catalog = _models;
        _models = [];
        _connecting = true;
        ShowPage("providers");
        VideoVisuals<TextBox>(PageHost).Single(input => AutomationProperties.GetName(input) == "Search providers").Text = "OpenAI";
        Button? opener = null;
        await WaitFor(() => (opener = VideoVisuals<Button>(PageHost).FirstOrDefault(button => AutomationProperties.GetName(button) == "Details: OpenAI")) is not null);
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
                .Select(badge => ((TextBlock)badge.Child).Text)
                .SequenceEqual(new[] { "United States", L.Text("ProviderModelBuilder"), L.Text("ProviderRegionWorld") })
            && overview.Children[1] is TextBlock description && description.Text == ProviderDirectory.Find("openai")!.Description
            && overview.Children[2] is StackPanel links && links.Children.OfType<HyperlinkButton>().Any(button => button.NavigateUri?.Scheme == Uri.UriSchemeHttps)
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

        CatalogCardData[] VisibleModels() => ((IEnumerable<CatalogCardData>)cards.ItemsSource).ToArray();

        static IEnumerable<Border> Badges(RichTextBlock row) => row.Blocks.OfType<Paragraph>()
            .SelectMany(paragraph => paragraph.Inlines.OfType<InlineUIContainer>()).Select(container => (Border)container.Child);

        static IEnumerable<(Icon, string, string)> PriceBadges(CatalogCard card) => VideoVisuals<RichTextBlock>(card).SelectMany(Badges)
            .Select(badge => (((Grid)badge.Child).Children.OfType<FluentIcons.WinUI.FluentIcon>().Single().Icon,
                ((Grid)badge.Child).Children.OfType<TextBlock>().Single().Text, ToolTipService.GetToolTip(badge) as string ?? ""));
    }
}

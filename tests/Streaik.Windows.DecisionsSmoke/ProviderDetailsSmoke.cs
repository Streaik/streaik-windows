using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;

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
        Check(Equals(dialog.Title, "OpenAI") && tabs.PaneDisplayMode == NavigationViewPaneDisplayMode.Top
            && tabs.MenuItems.Count == 1 && tabs.SelectedItem is NavigationViewItem { Content: "General" }
            && VideoVisuals<TextBlock>(body).Any(text => text.Text == L.Text("LoadingModels")),
            "Provider details did not open on General while loading.");
        Check(VideoVisuals<HyperlinkButton>(body).Any(button => button.NavigateUri?.Scheme == Uri.UriSchemeHttps),
            "General did not expose the provider’s public links.");

        _models = catalog;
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
        var model = ((IEnumerable<CatalogCardData>)cards.ItemsSource).Single();
        Check(model.Id == Edition.ImageWinner && model.ReadOnly && !VideoVisuals<Button>(cards).Any(),
            "Provider model tab leaked another provider’s model or displayed model actions.");
        _refreshProviderDetails?.Invoke();
        Check(tabs.SelectedItem is NavigationViewItem { Tag: "image" }, "Refreshing should keep an available model tab selected.");
        dialog.Hide();
        await WaitFor(() => _settingsDialog is null && _refreshProviderDetails is null);

        Invoke(opener!);
        await WaitFor(() => _settingsDialog is { IsLoaded: true });
        Check(((Grid)_settingsDialog!.Content).Children.OfType<NavigationView>().Single().SelectedItem
            is NavigationViewItem { Content: "General" }, "Reopening should reset to General.");
        _settingsDialog.Hide();
        await WaitFor(() => _settingsDialog is null);
    }
}

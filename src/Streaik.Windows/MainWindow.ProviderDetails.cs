using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private Action? _refreshProviderDetails;

    private async Task ShowProviderDetailsAsync(ProviderProfile provider, string? country, string? kind, string regions,
        IReadOnlyList<ProviderCardLink> links)
    {
        const string generalKey = "general";
        var status = BodyText("");
        status.Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"];
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);

        var general = new StackPanel { Spacing = 10 };
        foreach (var value in new[] { provider.Id, provider.Description,
            country is null ? null : $"{L.Text("CountryOfOrigin")}: {country}", kind, regions })
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            var text = BodyText(value);
            text.IsTextSelectionEnabled = true;
            general.Children.Add(text);
        }
        if (links.Count > 0)
        {
            var linkRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
            foreach (var link in links) linkRow.Children.Add(CatalogCard.ProviderLinkButton(link));
            general.Children.Add(linkRow);
        }
        general.Children.Add(status);

        var tabs = SectionNavigation(L.Text("ProviderDetails"));
        var generalTab = AddSection(tabs, L.Text("General"), generalKey);
        var generalScroll = SettingsScroll(general);
        var modelScroll = CatalogScroll(L.Text("Models"), CatalogCard.MeasureModelItemHeight(readOnly: true), out var cards, columns: 2);
        modelScroll.Padding = new(12, 10, 8, 6);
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

        // The per-type panel owns the model list; provider settings can be added here later.
        void ShowSelection()
        {
            var selected = SelectedFilter(tabs);
            var models = groups.FirstOrDefault(group => group.Key == selected).Models;
            if (models is null)
            {
                content.Content = generalScroll;
                return;
            }
            cards.ItemsSource = models.Select(model => ModelCard(model, readOnly: true)).ToArray();
            content.Content = modelScroll;
            modelScroll.ChangeView(null, 0, null, disableAnimation: true);
        }
    }
}

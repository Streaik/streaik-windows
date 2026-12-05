using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Streaik.Client;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private FrameworkElement BuildCardCatalog(string id, TextBlock heading)
    {
        var providers = id == "providers";
        var page = new Grid { Padding = new(20, 16, 20, 12), RowSpacing = 12 };
        for (var i = 0; i < 3; i++) page.RowDefinitions.Add(new() { Height = GridLength.Auto });
        page.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        var search = new TextBox { PlaceholderText = $"Search {id}" };
        AutomationProperties.SetName(search, $"Search {id}");
        var summary = BodyText("");
        summary.Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"];
        var cards = new ItemsRepeater
        {
            ItemTemplate = (DataTemplate)Shell.Resources["CatalogCardTemplate"],
            Layout = new UniformGridLayout
            {
                MinItemWidth = 280, MinItemHeight = 228, MinColumnSpacing = 12, MinRowSpacing = 12,
                MaximumRowsOrColumns = 3, ItemsStretch = UniformGridLayoutItemsStretch.Fill
            }
        };
        var scroll = new ScrollViewer
        {
            Content = cards, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, XYFocusKeyboardNavigation = XYFocusKeyboardNavigationMode.Enabled
        };
        AutomationProperties.SetName(scroll, $"{heading.Text} results");
        Add(heading, 0);
        Add(search, 1);
        Add(summary, 2);
        Add(scroll, 3);
        search.TextChanged += (_, _) => Update(resetScroll: true);
        Update(resetScroll: false);
        return CenterColumn(page, 1120);

        void Add(FrameworkElement element, int row)
        {
            Grid.SetRow(element, row);
            page.Children.Add(element);
        }

        void Update(bool resetScroll)
        {
            var query = search.Text.Trim();
            if (providers)
            {
                var matches = ProviderDirectory.Search(query);
                cards.ItemsSource = matches.Select(ProviderCard).ToArray();
                summary.Text = matches.Count == 0 ? "No providers match your search." : $"{matches.Count:N0} · Bundled directory";
            }
            else
            {
                var matches = _models.Where(model => model.Id.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || model.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
                cards.ItemsSource = matches.Select(ModelCard).ToArray();
                summary.Text = matches.Length > 0 ? $"{matches.Length:N0} · Discovered from your connection"
                    : _models.Count == 0 ? "No models discovered. Check your connection, account, or provider keys."
                    : "No models match your search.";
            }
            if (resetScroll) scroll.ChangeView(null, 0, null, disableAnimation: true);
        }
    }

    private CatalogCardData ProviderCard(ProviderProfile provider)
    {
        var country = CountryName(provider.Country);
        var kind = provider.Category switch
        {
            "model_provider" => "Model provider", "media_voice" => "Media & voice", "gateway_router" => "Gateway / router",
            "inference_compute" => "Inference & compute", "app_tools" => "Apps & tools", "search_data" => "Search & data",
            _ => "Provider"
        };
        var regions = string.Join(" · ", provider.Regions ?? []);
        return new(provider.Name, provider.Id, country, provider.Description, kind, regions, provider,
            async () => await ShowCatalogDetailsAsync(provider.Name, provider.Id, provider.Description, kind, country, regions));
    }

    private CatalogCardData ModelCard(CatalogItem model)
    {
        var providerId = ReplyIdentity.ProviderId(ChatTarget.Gateway, model);
        var brand = providerId is null ? null : ProviderDirectory.Find(providerId);
        var provider = brand?.Name ?? providerId;
        var kind = model.Type switch
        {
            "language" or "chat" or null or "" => "Language", "image" => "Image", "video" => "Video", "speech" => "Speech",
            "transcription" => "Transcription", "embedding" => "Embedding", "realtime" => "Realtime", _ => model.Type
        };
        var capabilities = string.Join(" · ", new[]
        {
            model.ContextWindow is int window ? $"{window:N0} context" : null,
            model.MaxTokens is int limit ? $"{limit:N0} output" : null
        }.Concat(model.Tags).Where(value => !string.IsNullOrWhiteSpace(value)));
        return new(model.Name, model.Id, provider, model.Description, kind, capabilities, brand,
            async () => await ShowCatalogDetailsAsync(model.Name, model.Id, model.Description, kind, provider, capabilities),
            ChatOptionsForGateway(model) ? () => StartCatalogChat(ChatTarget.Gateway, model) : null);
    }

    private Task ShowCatalogDetailsAsync(string title, string id, string? description, string kind, string? subtitle, string hint)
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
}

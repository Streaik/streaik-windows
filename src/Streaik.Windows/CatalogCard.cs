using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Streaik.Client;
using Windows.ApplicationModel.DataTransfer;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

internal sealed record CatalogCardData(string Title, string Id, string? Subtitle, string? Description,
    string? Kind, string Hint, ProviderProfile? Brand, Action ShowDetails, Action? StartChat = null, bool IconOnlyDetails = false,
    Action? Edit = null, Action? Delete = null, ModelTokenLimits? ModelLimits = null, Func<FrameworkElement>? LaunchControl = null,
    Action? HeaderDelete = null, Action? ExportZip = null, IReadOnlyList<CatalogCardLink>? ProviderLinks = null, bool ReadOnly = false,
    ModelTokenPrices? ModelPrices = null, CardFavorite? Favorite = null, PluginCardMetadata? Plugin = null,
    ProviderCategoryPresentation? ProviderCategory = null, bool VoiceTag = false, bool AgentTag = false);

internal sealed record ModelTokenLimits(int? ContextWindow, int? MaxTokens);
internal sealed record ModelTokenPrices(decimal? InputPerMillion, decimal? OutputPerMillion);
internal sealed record CatalogCardLink(Uri Uri, Icon Icon, string LabelKey);
internal sealed record ProviderCategoryPresentation(string Key, string LabelKey, Icon Icon);
internal sealed record PluginCardMetadata(int SkillCount, int ModelContextCount, IReadOnlyList<CatalogCardLink> Links);

// The repeater creates only cards near the viewport and rebinds their data context on reuse.
public sealed class CatalogCard : Grid
{
    internal const int CatalogItemWidth = 280;

    public CatalogCard() => DataContextChanged += (_, e) =>
    {
        Children.Clear();
        if (e.NewValue is CatalogCardData item) Children.Add(Build(item));
    };

    internal static double MeasureSkillItemHeight()
    {
        // UniformGridLayout gives every skill the same height. Measure the full card once per page,
        // including a wrapped title, three description lines, version metadata, and the local actions.
        static void NoAction() { }
        return MeasureItemHeight(new("Ag\nAg", "Version 1", null, "Ag\nAg\nAg", "Central", "Version 1", null,
            NoAction, IconOnlyDetails: true, Edit: NoAction, Delete: NoAction));
    }

    internal static double MeasureModelItemHeight(bool readOnly = false)
    {
        // Reserve the full description, token limits and, in provider details, the price and copy footer.
        static void NoAction() { }
        return MeasureItemHeight(new("Ag\nAg", "model-id", "Provider", "Ag\nAg\nAg", "Transcription", "tag", null,
            NoAction, NoAction, ModelLimits: new(int.MaxValue, int.MaxValue), ReadOnly: readOnly,
            ModelPrices: readOnly ? new(100m, 100m) : null, VoiceTag: true));
    }

    internal static double MeasurePluginItemHeight()
    {
        static void NoAction() { }
        // Reserve room when the two localized badges wrap at the minimum card width.
        return MeasureItemHeight(new("Ag\nAg", "", "1.0.0", "Ag\nAg\nAg", null, "", null,
            NoAction, IconOnlyDetails: true, Edit: NoAction, Delete: NoAction, ExportZip: NoAction,
            Plugin: new(int.MaxValue, int.MaxValue, [])));
    }

    internal static double MeasureProviderItemHeight(ProviderCategoryPresentation category)
    {
        // Reserve a wrapped title, country, ID, all three description lines, a badge, and the details action.
        static void NoAction() { }
        return MeasureItemHeight(new("Ag\nAg", "provider-id", "Country", "Ag\nAg\nAg", null, "Region", null,
            NoAction, IconOnlyDetails: true, ProviderLinks: [], ProviderCategory: category));
    }

    private static double MeasureItemHeight(CatalogCardData item)
    {
        var sample = Build(item);
        sample.Measure(new(CatalogItemWidth, double.PositiveInfinity));
        return Math.Ceiling(sample.DesiredSize.Height) + 4; // Allow for layout rounding in each row.
    }

    private static Border Build(CatalogCardData item)
    {
        var isModel = item.ModelLimits is not null;
        var isProvider = item.ProviderLinks is not null;
        var layout = new Grid { RowSpacing = 8 };
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });

        var header = new Grid { ColumnSpacing = 10 };
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        var mark = new Grid { Width = 42, Height = 42, VerticalAlignment = VerticalAlignment.Top };
        var glyph = StringInfo.GetNextTextElement(item.Title).ToUpper(CultureInfo.CurrentCulture);
        var fallback = Text(glyph, "BodyStrongTextBlockStyle", 1);
        fallback.HorizontalAlignment = HorizontalAlignment.Center;
        fallback.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetAccessibilityView(fallback, AccessibilityView.Raw);
        mark.Children.Add(fallback);
        if (item.Brand is { } brand)
            mark.Children.Add(new ProviderLogo(brand, visible => fallback.Visibility = visible ? Visibility.Collapsed : Visibility.Visible, 24, 0));
        header.Children.Add(new Border { Style = ResourceStyle("CatalogBadgeStyle"), Padding = new(0), Child = mark,
            VerticalAlignment = VerticalAlignment.Top });

        var identity = new StackPanel { Spacing = 2 };
        var name = Text(item.Title, "BodyStrongTextBlockStyle", 2);
        AutomationProperties.SetHeadingLevel(name, AutomationHeadingLevel.Level2);
        identity.Children.Add(name);
        if (item.Subtitle is { } subtitle) identity.Children.Add(Text(subtitle, "CaptionTextBlockStyle", 1));
        else if (!isModel && item.Id.Length > 0) identity.Children.Add(Text(item.Id, "CaptionTextBlockStyle", 1));
        Grid.SetColumn(identity, 1);
        header.Children.Add(identity);
        if (item.HeaderDelete is { } deleteFromHeader)
        {
            header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            var options = MainWindow.IconButton(L.Ref("AgentCardMoreActions", item.Title), Icon.MoreVertical);
            options.Width = 32;
            options.Height = 32;
            options.VerticalAlignment = VerticalAlignment.Top;
            var menu = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };
            var remove = new MenuFlyoutItem { Icon = MainWindow.FluentIconOf(Icon.Delete) }.Localize(MenuFlyoutItem.TextProperty, "Deletef6fdb");
            remove.Click += (_, _) => deleteFromHeader();
            menu.Items.Add(remove);
            options.Flyout = menu;
            Grid.SetColumn(options, 2);
            header.Children.Add(options);
        }
        if (item.Plugin is { } plugin)
        {
            header.RowSpacing = 6;
            header.RowDefinitions.Add(new() { Height = GridLength.Auto });
            header.RowDefinitions.Add(new() { Height = GridLength.Auto });
            var badges = BadgeRow(new[]
            {
                PluginCountBadge(Icon.BookOpen, plugin.SkillCount == 1 ? "PluginSkillCount" : "PluginSkillsCount", plugin.SkillCount),
                PluginCountBadge(MainWindow.ModelContextIcon, "PluginModelContextCount", plugin.ModelContextCount)
            });
            Grid.SetRow(badges, 1);
            Grid.SetColumnSpan(badges, header.ColumnDefinitions.Count);
            header.Children.Add(badges);
        }
        layout.Children.Add(header);

        var kind = item.ProviderCategory is { } category ? CategoryBadge(category, 176)
            : item.Kind is { Length: > 0 } label ? TextBadge(label) : null;
        if (kind?.Child is TextBlock badge) badge.MaxWidth = isProvider ? 176 : 120;
        var body = new StackPanel { Spacing = 6 };
        if (isModel)
        {
            if (kind is not null)
            {
                kind.HorizontalAlignment = HorizontalAlignment.Left;
                body.Children.Add(kind);
            }
        }
        else if (item.Subtitle is not null && item.Id.Length > 0) body.Children.Add(Text(item.Id, "CaptionTextBlockStyle", 1));
        if (!string.IsNullOrWhiteSpace(item.Description)) body.Children.Add(CardPreview.Text(item.Description));
        Grid.SetRow(body, 1);
        layout.Children.Add(body);

        var metadata = new Grid { ColumnSpacing = 8 };
        if (item.ModelLimits is { } limits)
        {
            if (limits.ContextWindow is int window) AddMetadata(TokenBadge(Icon.TextWordCount, L.Text("ContextWindow"), window), GridLength.Auto);
            if (limits.MaxTokens is int limit) AddMetadata(TokenBadge(Icon.ArrowRight, "Max output", limit), GridLength.Auto);
            if (item.VoiceTag) AddMetadata(IconBadge("Voice", Icon.Speaker2), GridLength.Auto);
            if (item.AgentTag) AddMetadata(IconBadge("Agent", Icon.Bot), GridLength.Auto);
            var badgeCount = metadata.Children.Count;
            if (badgeCount > 0) metadata.SizeChanged += (_, e) =>
            {
                // A single column can be narrower than MinItemWidth. Limit each badge so neither is pushed outside the card.
                var spacing = metadata.ColumnSpacing * (metadata.Children.Count - 1);
                var badgeWidth = Math.Max(0, Math.Floor((e.NewSize.Width - spacing) / badgeCount));
                for (var i = 0; i < badgeCount; i++) ((FrameworkElement)metadata.Children[i]).MaxWidth = badgeWidth;
            };
        }
        else if (kind is not null) AddMetadata(kind, GridLength.Auto);
        if (item.Hint.Length > 0)
            AddMetadata(isProvider ? RegionBadge(item.Hint) : Text(item.Hint, "CaptionTextBlockStyle", 1), new(1, GridUnitType.Star));
        if (metadata.Children.Count > 0)
        {
            Grid.SetRow(metadata, 2);
            layout.Children.Add(metadata);
        }
        else layout.RowDefinitions.RemoveAt(2);

        if (item.ReadOnly)
        {
            if (isModel)
            {
                var footer = ModelFooter(item);
                Grid.SetRow(footer, layout.RowDefinitions.Count - 1);
                layout.Children.Add(footer);
            }
            else layout.RowDefinitions.RemoveAt(layout.RowDefinitions.Count - 1);
            return new Border { Style = ResourceStyle("CatalogCardStyle"), Child = layout };
        }

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = isProvider ? 2 : item.Plugin is not null ? 4 : 8 };
        var details = isModel || item.IconOnlyDetails
            ? MainWindow.IconButton(L.Ref("Details", item.Title), Icon.Info, (_, _) => item.ShowDetails())
            : ActionButton(L.Text("Detailsdc3de"), item.Title, item.ShowDetails);
        if (isProvider) details.Width = 32;
        actions.Children.Add(details);
        if (item.ProviderLinks is { } providerLinks)
            foreach (var link in providerLinks) actions.Children.Add(ExternalLinkButton(link));
        if (item.StartChat is { } start) actions.Children.Add(MainWindow.IconButton(L.Ref("StartChat", item.Title), Icon.Chat, (_, _) => start()));
        if (item.LaunchControl is { } createLaunchControl) actions.Children.Add(createLaunchControl());
        if (isModel) actions.Children.Add(CopyModelIdButton(item.Id));
        if (item.Edit is { } edit) actions.Children.Add(MainWindow.IconButton(L.Ref("Edit", item.Title), Icon.Edit, (_, _) => edit()));
        if (item.ExportZip is { } export) actions.Children.Add(MainWindow.IconButton(L.Ref("DownloadPluginZip", item.Title), Icon.ArrowDownload, (_, _) => export()));
        if (item.Delete is { } delete) actions.Children.Add(MainWindow.IconButton(L.Ref("Delete", item.Title), Icon.Delete, (_, _) => delete()));
        if (item.Favorite is { } favorite) actions.Children.Add(FavoriteButtons.CreateCardToggle(item.Title, favorite));
        if (item.Plugin is { } pluginFooter)
        {
            // Fit all four actions and both optional links on the 280 px card.
            foreach (var button in actions.Children.OfType<Button>()) button.Width = 36;
            foreach (var link in pluginFooter.Links) actions.Children.Add(ExternalLinkButton(link));
        }
        Grid.SetRow(actions, layout.RowDefinitions.Count - 1);
        layout.Children.Add(actions);
        return new Border { Style = ResourceStyle("CatalogCardStyle"), Child = layout };

        void AddMetadata(FrameworkElement element, GridLength width)
        {
            element.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(element, metadata.ColumnDefinitions.Count);
            metadata.ColumnDefinitions.Add(new() { Width = width });
            metadata.Children.Add(element);
        }
    }

    internal static Border TextBadge(string label) => new()
    {
        Style = ResourceStyle("CatalogBadgeStyle"), Child = Text(label, "CaptionTextBlockStyle", 1)
    };

    internal static Border CategoryBadge(ProviderCategoryPresentation category, double maxLabelWidth = double.PositiveInfinity)
        => IconBadge(category.LabelKey, category.Icon, maxLabelWidth);

    internal static Border RegionBadge(string region)
    {
        var badge = IconBadge(region, Icon.Globe, localized: false);
        badge.HorizontalAlignment = HorizontalAlignment.Left;
        ToolTipService.SetToolTip(badge, $"{L.Text("AIRegion")}: {region}");
        return badge;
    }

    private static Border IconBadge(string labelKey, Icon glyph, double maxLabelWidth = double.PositiveInfinity, bool localized = true)
    {
        var content = new Grid { ColumnSpacing = 5 };
        content.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        var icon = new FluentIcons.WinUI.FluentIcon { Icon = glyph, FontSize = 14, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
        content.Children.Add(icon);
        var label = Text(localized ? "" : labelKey, "CaptionTextBlockStyle", 1);
        if (localized) label.Localize(TextBlock.TextProperty, labelKey);
        label.MaxWidth = maxLabelWidth;
        label.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(label, 1);
        content.Children.Add(label);
        return new Border { Style = ResourceStyle("CatalogBadgeStyle"), Child = content };
    }

    // Inline containers let badges keep their natural widths and wrap within the modal.
    internal static RichTextBlock BadgeRow(IEnumerable<Border> badges)
    {
        var row = new RichTextBlock { IsTextSelectionEnabled = false, TextWrapping = TextWrapping.Wrap };
        var paragraph = new Paragraph();
        foreach (var badge in badges)
        {
            if (paragraph.Inlines.Count > 0) paragraph.Inlines.Add(new Run { Text = " " });
            paragraph.Inlines.Add(new InlineUIContainer { Child = badge });
        }
        row.Blocks.Add(paragraph);
        return row;
    }

    private static Grid ModelFooter(CatalogCardData item)
    {
        var footer = new Grid { ColumnSpacing = 8 };
        footer.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var badges = new List<Border>(2);
        if (item.ModelPrices?.InputPerMillion is decimal input) badges.Add(PriceBadge(Icon.ArrowImport, "ModelInputPrice", input));
        if (item.ModelPrices?.OutputPerMillion is decimal output) badges.Add(PriceBadge(Icon.ArrowExport, "ModelOutputPrice", output));
        if (badges.Count > 0)
        {
            var pricing = BadgeRow(badges);
            pricing.VerticalAlignment = VerticalAlignment.Center;
            footer.Children.Add(pricing);
        }
        var copy = CopyModelIdButton(item.Id);
        Grid.SetColumn(copy, 1);
        footer.Children.Add(copy);
        return footer;
    }

    internal static HyperlinkButton ExternalLinkButton(CatalogCardLink link)
    {
        var button = new HyperlinkButton
        {
            NavigateUri = link.Uri, Content = MainWindow.FluentIconOf(link.Icon), Width = 32, Height = 36, Padding = new(0),
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center
        };
        return button.Localize(AutomationProperties.NameProperty, link.LabelKey).Localize(ToolTipService.ToolTipProperty, link.LabelKey);
    }

    private static Border TokenBadge(Icon icon, string label, int count)
        => IconBadge(icon, $"{count:N0}", $"{label}: {count:N0} tokens");

    private static Border PluginCountBadge(Icon icon, string key, int count)
    {
        var label = L.Text(key, count);
        return IconBadge(icon, label, label);
    }

    private static Border PriceBadge(Icon icon, string label, decimal price)
    {
        var amount = price.ToString("0.00##########################", CultureInfo.GetCultureInfo(L.Language));
        return IconBadge(icon, $"${amount}", L.Text(label, amount));
    }

    private static Border IconBadge(Icon icon, string value, string description)
    {
        var content = new Grid { ColumnSpacing = 4 };
        content.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        var graphic = new FluentIcons.WinUI.FluentIcon { Icon = icon, FontSize = 14, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAccessibilityView(graphic, AccessibilityView.Raw);
        content.Children.Add(graphic);
        var caption = Text(value, "CaptionTextBlockStyle", 1);
        caption.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(caption, description);
        Grid.SetColumn(caption, 1);
        content.Children.Add(caption);
        var badge = new Border { Style = ResourceStyle("CatalogBadgeStyle"), Child = content };
        ToolTipService.SetToolTip(badge, description);
        return badge;
    }

    private static Button CopyModelIdButton(string id)
    {
        var button = MainWindow.IconButton(L.Ref("CopyModelID", id), Icon.Copy);
        var tip = new TextBlock { Text = L.Text("CopyModelID", id), TextWrapping = TextWrapping.Wrap };
        ToolTipService.SetToolTip(button, tip);
        button.Click += (_, _) =>
        {
            try
            {
                var data = new DataPackage();
                data.SetText(id);
                Clipboard.SetContent(data);
                tip.Text = L.Text("CopyModelID", id);
                button.Localize(AutomationProperties.ItemStatusProperty, "Copied");
            }
            catch (Exception error) when (error is COMException or UnauthorizedAccessException)
            {
                tip.Text = $"{L.Text("CopyFailed")}\n{id}";
                button.Localize(AutomationProperties.ItemStatusProperty, "CopyFailed");
            }
        };
        return button;
    }

    private static Button ActionButton(string label, string title, Action action)
    {
        var button = new Button { Content = label };
        AutomationProperties.SetName(button, $"{label}: {title}");
        button.Click += (_, _) => action();
        return button;
    }

    private static Style ResourceStyle(string key) => (Style)Application.Current.Resources[key];

    private static TextBlock Text(string value, string style, int lines) => new()
    {
        Text = value, Style = ResourceStyle(style), TextWrapping = TextWrapping.Wrap,
        TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = lines
    };
}

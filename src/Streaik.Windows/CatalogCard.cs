using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

internal sealed record CatalogCardData(string Title, string Id, string? Subtitle, string? Description,
    string Kind, string Hint, ProviderProfile? Brand, Action ShowDetails, Action? StartChat = null, bool IconOnlyDetails = false,
    Action? Edit = null, Action? Delete = null);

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
        var sample = Build(new("Ag\nAg", "Version 1", null, "Ag\nAg\nAg", "Central", "Version 1", null,
            NoAction, IconOnlyDetails: true, Edit: NoAction, Delete: NoAction));
        sample.Measure(new(CatalogItemWidth, double.PositiveInfinity));
        return Math.Ceiling(sample.DesiredSize.Height) + 4; // Allow for layout rounding in each row.
    }

    private static Border Build(CatalogCardData item)
    {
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
        identity.Children.Add(Text(item.Subtitle ?? item.Id, "CaptionTextBlockStyle", 1));
        Grid.SetColumn(identity, 1);
        header.Children.Add(identity);
        layout.Children.Add(header);

        var body = new StackPanel { Spacing = 6 };
        if (item.Subtitle is not null) body.Children.Add(Text(item.Id, "CaptionTextBlockStyle", 1));
        if (!string.IsNullOrWhiteSpace(item.Description)) body.Children.Add(Text(item.Description, "BodyTextBlockStyle", 3));
        Grid.SetRow(body, 1);
        layout.Children.Add(body);

        var metadata = new Grid { ColumnSpacing = 8 };
        metadata.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        metadata.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        var badge = Text(item.Kind, "CaptionTextBlockStyle", 1);
        badge.MaxWidth = 120;
        metadata.Children.Add(new Border { Style = ResourceStyle("CatalogBadgeStyle"), Child = badge });
        if (item.Hint.Length > 0)
        {
            var hint = Text(item.Hint, "CaptionTextBlockStyle", 1);
            hint.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(hint, 1);
            metadata.Children.Add(hint);
        }
        Grid.SetRow(metadata, 2);
        layout.Children.Add(metadata);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(item.IconOnlyDetails
            ? MainWindow.IconButton($"Details: {item.Title}", Icon.Info, (_, _) => item.ShowDetails())
            : ActionButton("Details", item.Title, item.ShowDetails));
        if (item.StartChat is { } start) actions.Children.Add(ActionButton("Start chat", item.Title, start));
        if (item.Edit is { } edit) actions.Children.Add(MainWindow.IconButton($"Edit: {item.Title}", Icon.Edit, (_, _) => edit()));
        if (item.Delete is { } delete) actions.Children.Add(MainWindow.IconButton($"Delete: {item.Title}", Icon.Delete, (_, _) => delete()));
        Grid.SetRow(actions, 3);
        layout.Children.Add(actions);
        return new Border { Style = ResourceStyle("CatalogCardStyle"), Child = layout };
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

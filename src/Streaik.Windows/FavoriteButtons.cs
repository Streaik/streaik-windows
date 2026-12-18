using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.System;
using XamlPath = Microsoft.UI.Xaml.Shapes.Path;

namespace Streaik.Windows;

internal sealed record CardFavorite(bool Value, Action<bool> Set);
internal sealed record FavoriteItem(string Key, string Name, string Detail);

internal sealed class SelectionFavoriteButton : Grid
{
    private readonly string _labelKey;
    private readonly Func<string, bool> _contains;
    private readonly Action<string, bool> _set;
    private readonly ToggleButton _single = FavoriteButtons.CreateToggle();
    private readonly Button _multiple = new()
    {
        Width = 36, Height = 36, Padding = new(0), Style = (Style)Application.Current.Resources["SubtleButtonStyle"]
    };
    private readonly Flyout _menu = new() { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
    private FavoriteItem[] _items = [];
    private bool _refreshing;

    internal SelectionFavoriteButton(bool agents, Func<string, bool> contains, Action<string, bool> set)
    {
        _labelKey = agents ? "ManageAgentFavorites" : "ManageModelFavorites";
        _contains = contains;
        _set = set;
        VerticalAlignment = VerticalAlignment.Center;
        Children.Add(_single);
        Children.Add(_multiple);
        _single.Checked += ToggleSingle;
        _single.Unchecked += ToggleSingle;
        _multiple.Flyout = _menu;
        _multiple.KeyDown += (_, args) =>
        {
            if (args.Key != VirtualKey.Down) return;
            _menu.ShowAt(_multiple);
            args.Handled = true;
        };
        _menu.Opening += (_, _) => BuildMenu();
        _menu.Opened += (_, _) =>
        {
            if (_menu.Content is ScrollViewer { Content: StackPanel panel } && panel.Children.FirstOrDefault() is Control first)
                first.Focus(FocusState.Programmatic);
        };
        Refresh();
    }

    private void ToggleSingle(object sender, RoutedEventArgs args)
    {
        if (_refreshing || _items.Length != 1) return;
        _set(_items[0].Key, _single.IsChecked == true);
        Refresh();
    }

    internal void Update(IEnumerable<FavoriteItem> items)
    {
        var selected = items.DistinctBy(item => item.Key).ToArray();
        if (!_items.SequenceEqual(selected))
        {
            if (_menu.IsOpen) _menu.Hide();
            _items = selected;
        }
        Refresh();
    }

    private void Refresh()
    {
        var multiple = _items.Length > 1;
        _single.Visibility = multiple ? Visibility.Collapsed : Visibility.Visible;
        _multiple.Visibility = multiple ? Visibility.Visible : Visibility.Collapsed;
        if (!multiple)
        {
            var item = _items.FirstOrDefault();
            _single.IsEnabled = item is not null;
            _refreshing = true;
            try { FavoriteButtons.UpdateToggle(_single, item?.Name, item is not null && _contains(item.Key), L.Text(_labelKey)); }
            finally { _refreshing = false; }
            return;
        }

        var count = _items.Count(item => _contains(item.Key));
        var label = L.Text(_labelKey);
        AutomationProperties.SetName(_multiple, label);
        ToolTipService.SetToolTip(_multiple, label);
        AutomationProperties.SetHelpText(_multiple, L.Text(count == 0 ? "NoSelectedFavorites"
            : count == _items.Length ? "AllSelectedFavorites" : "SomeSelectedFavorites"));
        FavoriteButtons.SetStar(_multiple, count == 0 ? 0 : count == _items.Length ? 2 : 1);
    }

    private void BuildMenu()
    {
        var panel = new StackPanel { XYFocusKeyboardNavigation = XYFocusKeyboardNavigationMode.Enabled };
        var names = _items.ToLookup(item => item.Name, StringComparer.CurrentCultureIgnoreCase);
        foreach (var item in _items)
        {
            var label = names[item.Name].Count() > 1 ? $"{item.Name} · {item.Detail}" : item.Name;
            var check = new CheckBox
            {
                IsChecked = _contains(item.Key), MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch,
                Content = new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis }
            };
            AutomationProperties.SetName(check, label);
            check.Checked += Toggle;
            check.Unchecked += Toggle;
            panel.Children.Add(check);

            void Toggle(object sender, RoutedEventArgs args)
            {
                _set(item.Key, check.IsChecked == true);
                Refresh();
            }
        }
        var scroll = new ScrollViewer { Content = panel, MaxWidth = 300, MaxHeight = 320, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        AutomationProperties.SetName(scroll, L.Text(_labelKey));
        _menu.Content = scroll;
    }
}

internal static class FavoriteButtons
{
    internal static ToggleButton CreateToggle() => new()
    {
        Width = 36, Height = 36, Padding = new(0), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new(0)
    };

    internal static ToggleButton CreateCardToggle(string name, CardFavorite favorite)
    {
        var button = CreateToggle();
        UpdateToggle(button, name, favorite.Value);
        button.Checked += Toggle;
        button.Unchecked += Toggle;
        return button;

        void Toggle(object sender, RoutedEventArgs args)
        {
            var value = button.IsChecked == true;
            UpdateToggle(button, name, value);
            favorite.Set(value);
        }
    }

    internal static void UpdateToggle(ToggleButton button, string? name, bool value, string emptyLabel = "")
    {
        button.IsChecked = value;
        AutomationProperties.SetName(button, name is null ? emptyLabel : L.Text("FavoriteItem", name));
        ToolTipService.SetToolTip(button, name is null ? emptyLabel : L.Text(value ? "UnfavoriteItem" : "FavoriteItem", name));
        SetStar(button, value ? 2 : 0);
    }

    private static readonly Point[] Outline =
    [new(12, 2), new(15.1, 8.5), new(22.3, 9.5), new(17.1, 14.6), new(18.3, 21.7),
        new(12, 18.3), new(5.7, 21.7), new(6.9, 14.6), new(1.7, 9.5), new(8.9, 8.5)];

    internal static void SetStar(ContentControl target, int fill)
    {
        if (target.Content is Grid { Tag: int current } && current == fill) return;
        var icon = new Grid { Width = 18, Height = 18, Tag = fill, IsHitTestVisible = false };
        AutomationProperties.SetAccessibilityView(icon, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        var canvas = new Canvas { Width = 24, Height = 24 };
        var view = new Viewbox { Child = canvas };
        icon.Children.Add(view);
        if (fill == 1) canvas.Children.Add(Draw([Outline[0], .. Outline.Skip(5)], filled: true, stroked: false));
        canvas.Children.Add(Draw(Outline, filled: fill == 2, stroked: true));
        target.Content = icon;

        XamlPath Draw(Point[] points, bool filled, bool stroked)
        {
            var figure = new PathFigure { StartPoint = points[0], IsClosed = true, IsFilled = filled };
            foreach (var point in points.Skip(1)) figure.Segments.Add(new LineSegment { Point = point });
            var geometry = new PathGeometry();
            geometry.Figures.Add(figure);
            var path = new XamlPath { Data = geometry, StrokeThickness = 1.8, StrokeLineJoin = PenLineJoin.Round };
            if (filled) Bind(Shape.FillProperty);
            if (stroked) Bind(Shape.StrokeProperty);
            return path;

            void Bind(DependencyProperty property) => path.SetBinding(property, new Binding
            {
                Source = target, Path = new PropertyPath(nameof(Control.Foreground)), Mode = BindingMode.OneWay
            });
        }
    }
}

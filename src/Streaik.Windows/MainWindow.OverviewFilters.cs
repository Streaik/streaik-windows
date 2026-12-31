using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private static Grid OverviewFilters(TextBox search, Button download, params FrameworkElement[] filters)
    {
        const double filterWidth = 176;
        const double spacing = 8;
        var row = new Grid { ColumnSpacing = spacing, RowSpacing = spacing };
        search.MinWidth = 0;
        search.VerticalAlignment = VerticalAlignment.Bottom;
        row.Children.Add(search);
        foreach (var filter in filters)
        {
            filter.VerticalAlignment = VerticalAlignment.Bottom;
            row.Children.Add(filter);
        }

        download.VerticalAlignment = VerticalAlignment.Bottom;
        row.Children.Add(download);
        var stacked = false;
        Layout(false);
        row.SizeChanged += (_, e) =>
        {
            var narrow = e.NewSize.Width < 180 + download.Width + spacing + (filterWidth + spacing) * filters.Length;
            if (narrow != stacked) Layout(narrow);
        };
        return row;

        void Layout(bool narrow)
        {
            stacked = narrow;
            row.ColumnDefinitions.Clear();
            row.RowDefinitions.Clear();
            row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            row.RowDefinitions.Add(new() { Height = GridLength.Auto });
            for (var i = 0; i < filters.Length; i++)
            {
                if (narrow) row.RowDefinitions.Add(new() { Height = GridLength.Auto });
                else row.ColumnDefinitions.Add(new() { Width = new(filterWidth) });
                Grid.SetRow(filters[i], narrow ? i + 1 : 0);
                Grid.SetColumn(filters[i], narrow ? 0 : i + 1);
                Grid.SetColumnSpan(filters[i], narrow ? 2 : 1);
            }
            Grid.SetColumn(download, row.ColumnDefinitions.Count);
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        }
    }

    private static ComboBox OverviewFilter(string label, string all, IEnumerable<string> values, Func<string, string> display)
    {
        var box = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 0 }
            .Localize(ComboBox.HeaderProperty, label).Localize(AutomationProperties.NameProperty, label);
        box.Items.Add(new ComboBoxItem().Localize(ContentControl.ContentProperty, all));
        foreach (var value in values.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(display, StringComparer.CurrentCultureIgnoreCase))
            box.Items.Add(new ComboBoxItem { Tag = value, Content = display(value) });
        box.SelectedIndex = 0;
        return box;
    }

    private static string? OverviewFilterValue(ComboBox? filter) => (filter?.SelectedItem as ComboBoxItem)?.Tag as string;

    private sealed class OverviewMultiFilter
    {
        private readonly string _all;
        private readonly StackPanel _options = new();
        private readonly TextBlock _summary = new() { TextTrimming = TextTrimming.CharacterEllipsis };
        private readonly DropDownButton _button;
        private readonly Button _clear;
        private string[] _values = [];
        private readonly HashSet<string> _selected = new(StringComparer.Ordinal);

        public FrameworkElement Field { get; }
        public bool IsActive => _selected.Count != 0;
        public bool Contains(string? value) => value is not null && _selected.Contains(value.Trim());
        public event Action? Changed;

        public OverviewMultiFilter(string label, string all)
        {
            _all = all;
            var flyout = new Flyout
            {
                Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedLeft,
                Content = new ScrollViewer
                {
                    Content = _options, Width = 232, MaxHeight = 300, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
                }
            };
            _clear = new Button { HorizontalAlignment = HorizontalAlignment.Stretch }
                .Localize(ContentControl.ContentProperty, "ClearFilterSelection");
            _clear.Click += (_, _) =>
            {
                flyout.Hide();
                _selected.Clear();
                foreach (var check in _options.Children.OfType<CheckBox>()) check.IsChecked = false;
                RefreshSummary();
                Changed?.Invoke();
            };
            _button = new DropDownButton
            {
                Flyout = flyout, Content = _summary, HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 0
            }.Localize(AutomationProperties.NameProperty, label);
            var field = new StackPanel { Spacing = 4 };
            field.Children.Add(new TextBlock().Localize(TextBlock.TextProperty, label));
            field.Children.Add(_button);
            Field = field;
            RefreshSummary();
        }

        public void SetOptions(IEnumerable<string?> values)
        {
            var next = values.Select(value => value?.Trim()).OfType<string>().Where(value => value.Length != 0)
                .Union(_selected, StringComparer.Ordinal).OrderBy(value => value, StringComparer.CurrentCulture).ToArray();
            if (_values.SequenceEqual(next, StringComparer.Ordinal)) return;
            _values = next;
            _options.Children.Clear();
            _options.Children.Add(_clear);
            foreach (var value in next)
            {
                var check = new CheckBox
                {
                    Content = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap }, IsChecked = _selected.Contains(value)
                };
                AutomationProperties.SetName(check, value);
                check.Click += (_, _) =>
                {
                    if (check.IsChecked == true) _selected.Add(value);
                    else _selected.Remove(value);
                    RefreshSummary();
                    Changed?.Invoke();
                };
                _options.Children.Add(check);
            }
            RefreshSummary();
        }

        private void RefreshSummary()
        {
            _summary.Text = _selected.Count switch
            {
                0 => L.Text(_all), 1 => _selected.First(), _ => L.Text("FilterSelectedCount", _selected.Count)
            };
            AutomationProperties.SetHelpText(_button, _summary.Text);
            ToolTipService.SetToolTip(_button, _summary.Text);
            _button.IsEnabled = _values.Length > 0;
            _clear.IsEnabled = IsActive;
        }
    }
}

using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Charts;
using Microsoft.UI.Xaml.Media;
using Streaik.Client;
using static Streaik.Client.UsageFormatting;

namespace Streaik.Windows;

internal static class UsageVisuals
{
    internal sealed record Series(string Name, double[] Values);

    internal static TextBlock Label(string value) => new() { Text = value, TextWrapping = TextWrapping.Wrap };
    internal static string AgenticScore(double? score) => score is { } n
        ? ((n < 100 ? Math.Min(n, 99.9) : n) / 100).ToString("0.#%", CultureInfo.CurrentCulture) : "—";

    private static Border Card(UIElement content) => new()
    {
        Padding = new Thickness(10), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1),
        BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"], Child = content
    };

    internal static FrameworkElement Kpi(string key, string value)
    {
        var title = L.Text(key);
        var stack = new StackPanel { Spacing = 4 };
        stack.Children.Add(Label(title));
        var number = Label(value); number.FontSize = 23; number.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        stack.Children.Add(number);
        return Card(stack);
    }

    internal static Grid Layout(int minWidth, params FrameworkElement[] children)
    {
        var grid = new Grid { ColumnSpacing = 10, RowSpacing = 10 };
        int previous = 0;
        foreach (var child in children) grid.Children.Add(child);
        void Arrange(double width)
        {
            var columns = Math.Clamp((int)((width + grid.ColumnSpacing) / (minWidth + grid.ColumnSpacing)), 1, Math.Max(1, Math.Min(children.Length, 4)));
            if (previous == columns) return;
            previous = columns;
            grid.ColumnDefinitions.Clear(); grid.RowDefinitions.Clear();
            for (int i = 0; i < columns; i++) grid.ColumnDefinitions.Add(new());
            for (int i = 0; i < children.Length; i += columns) grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            for (int i = 0; i < children.Length; i++) { Grid.SetColumn(children[i], i % columns); Grid.SetRow(children[i], i / columns); }
        }
        Arrange(0);
        grid.SizeChanged += (_, e) => Arrange(e.NewSize.Width);
        return grid;
    }

    internal static FrameworkElement Plot(string titleKey, string[] labels, Series[] series, bool line = false, bool cost = false, bool showLegend = false)
    {
        var title = L.Text(titleKey);
        var stack = new StackPanel { Spacing = 8 };
        var heading = Label(title); heading.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        stack.Children.Add(heading);
        if (labels.Length == 0 || series.Length == 0 || series.Any(s => s.Values.Length != labels.Length || s.Values.Any(v => !double.IsFinite(v))))
        {
            stack.Children.Add(Label(L.Text("UsageNoData")));
            return Card(stack);
        }
        var chart = new Chart { Name = "UsageChart", Height = 282, MinWidth = 0, ShowLegend = showLegend || series.Length > 1, HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(chart, title);
        var category = new CategoryAxis();
        // The native linear axis does not expose a label formatter. Report exact plotted samples in the formatted readout below.
        var values = new LinearAxis { Minimum = 0, ShowTickLabels = !cost };
        chart.Axes.Add(category); chart.Axes.Add(values);
        foreach (var item in series)
        {
            CartesianSeries native = line ? new LineSeries { ShowDataMarkers = labels.Length == 1 } : new BarSeries { Orientation = BarOrientation.Vertical };
            native.Title = item.Name; native.XAxis = category; native.YAxis = values;
            native.XValues = new Samples { ItemsSource = labels.ToList() };
            native.YValues = new Samples { ItemsSource = item.Values.ToList() };
            chart.Series.Add(native);
        }
        NativeChartAppearance.Apply(chart);
        stack.Children.Add(chart);
        if (cost)
        {
            var readout = new Expander { HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            readout.Localize(Expander.HeaderProperty, "UsageChartData");
            readout.Content = Table(null, [L.Text("UsageCategory"), .. series.Select(s => s.Name)],
                labels.Select((label, i) => new[] { label }.Concat(series.Select(s => ReportedCost(s.Values[i]))).ToArray()).ToArray(),
                wide: series.Length > 3, localizedHeaders: true);
            stack.Children.Add(readout);
        }
        return Card(stack);
    }

    internal static FrameworkElement Bars(string key, IEnumerable<string> labels, IEnumerable<double> values, string? name = null, bool cost = false) =>
        Plot(key, labels.ToArray(), [new(name ?? L.Text(key), values.ToArray())], cost: cost);

    internal static FrameworkElement CostRanking(string key, (string Label, double Cost)[] rows)
    {
        var stack = new StackPanel { Spacing = 8 };
        var heading = Label(L.Text(key)); heading.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        stack.Children.Add(heading);
        if (rows.Length == 0) { stack.Children.Add(Label(L.Text("UsageNoData"))); return Card(stack); }
        var max = rows.Max(row => row.Cost);
        foreach (var (label, cost) in rows)
        {
            var item = new Grid { ColumnSpacing = 8, RowSpacing = 4 };
            item.ColumnDefinitions.Add(new()); item.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            item.RowDefinitions.Add(new() { Height = GridLength.Auto }); item.RowDefinitions.Add(new() { Height = GridLength.Auto });
            var amount = Label(ReportedCost(cost));
            AutomationProperties.SetName(amount, label + ": " + amount.Text);
            Grid.SetColumn(amount, 1);
            item.Children.Add(Label(label)); item.Children.Add(amount);
            var bar = new ProgressBar { Maximum = 1, Value = max > 0 ? cost / max : 0, HorizontalAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetAccessibilityView(bar, AccessibilityView.Raw);
            Grid.SetRow(bar, 1); Grid.SetColumnSpan(bar, 2);
            item.Children.Add(bar);
            stack.Children.Add(item);
        }
        return Card(stack);
    }

    internal static FrameworkElement Counts(string key, Dictionary<string, double> values, bool ordered = false)
    {
        var top = (ordered ? values.OrderBy(item => item.Key, StringComparer.Ordinal) : UsageAnalytics.Top(values)).ToArray();
        return Bars(key, top.Select(v => v.Key), top.Select(v => v.Value));
    }

    private static FrameworkElement Trend(string title, (string Day, double Sum, int N)[] days, bool average, bool cost = false)
    {
        static string Bucket(string day, int width) => width switch
        {
            7 or 4 => day[..width], 0 => "All", _ => day[..width].PadRight(4, '0') + "s"
        };
        var points = days.OrderBy(item => item.Day, StringComparer.Ordinal).ToArray();
        if (points.Length > 60)
            foreach (var width in new[] { 7, 4, 3, 2, 1, 0 })
            {
                points = days.GroupBy(item => Bucket(item.Day, width)).OrderBy(g => g.Key, StringComparer.Ordinal)
                    .Select(g => (Day: g.Key, Sum: g.Sum(d => d.Sum), N: g.Sum(d => d.N))).ToArray();
                if (points.Length <= 60) break;
            }
        return Plot(title, points.Select(p => p.Day).ToArray(), [new(L.Text(title), points.Select(p => average ? p.Sum / p.N : p.Sum).ToArray())], line: true, cost: cost);
    }

    internal static FrameworkElement Trend(string title, Dictionary<string, double> values, bool cost = false) => Trend(title, values.Select(v => (v.Key, v.Value, 1)).ToArray(), false, cost);

    internal static FrameworkElement MetricTrend(IEnumerable<UsageMessageFact> facts, bool firstToken)
    {
        var samples = facts.Select(f => (f.Day, Value: firstToken ? f.Ttft : f.Tps)).Where(p => p.Day is not null && p.Value is not null);
        return Trend(firstToken ? "UsageTimeToFirstToken" : "UsageTokensPerSecond", samples.GroupBy(p => p.Day!)
            .Select(g => (g.Key, g.Sum(s => s.Value!.Value), g.Count())).ToArray(), true);
    }

    internal static FrameworkElement Table(string? title, string[] columns, string[][] rows, bool wide = false, bool localizedHeaders = false)
    {
        var stack = new StackPanel { Spacing = 6 };
        if (title is not null) stack.Children.Add(Label(L.Text(title)));
        if (rows.Length == 0) { stack.Children.Add(Label(L.Text("UsageNoData"))); return Card(stack); }
        var headers = localizedHeaders ? columns : columns.Select(key => L.Text(key)).ToArray();
        var body = new StackPanel { Spacing = 4 };
        var previous = new Button().Localize(ContentControl.ContentProperty, "UsagePrevious");
        var next = new Button().Localize(ContentControl.ContentProperty, "UsageNext");
        var pageNumber = Label("");
        var pager = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        pager.Children.Add(previous); pager.Children.Add(pageNumber); pager.Children.Add(next);
        int page = 0, pages = (rows.Length + 14) / 15;
        var cells = new StackPanel { Spacing = 6, MinWidth = wide ? 670 : 0 };
        cells.Children.Add(Row(headers, header: true)); cells.Children.Add(body);
        if (wide) stack.Children.Add(new ScrollViewer { Content = cells, HorizontalScrollMode = ScrollMode.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled });
        else stack.Children.Add(cells);
        if (pages > 1) stack.Children.Add(pager);
        previous.Click += (_, _) => { if (page > 0) { page--; Update(); if (page == 0) next.Focus(FocusState.Programmatic); } };
        next.Click += (_, _) => { if (page < pages - 1) { page++; Update(); if (page == pages - 1) previous.Focus(FocusState.Programmatic); } };
        Update();
        return Card(stack);

        Grid Row(string[] cells, bool header = false)
        {
            var row = new Grid { ColumnSpacing = 8 };
            for (int i = 0; i < cells.Length; i++)
            {
                row.ColumnDefinitions.Add(new() { Width = new GridLength(i == 0 ? 1.6 : 1, GridUnitType.Star) });
                var cell = Label(cells[i]);
                if (header) cell.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
                else AutomationProperties.SetName(cell, headers[i] + ": " + cells[i]);
                Grid.SetColumn(cell, i); row.Children.Add(cell);
            }
            return row;
        }
        void Update()
        {
            body.Children.Clear();
            foreach (var row in rows.Skip(page * 15).Take(15)) body.Children.Add(Row(row));
            previous.IsEnabled = page > 0; next.IsEnabled = page < pages - 1;
            pageNumber.Text = $"{page + 1} / {pages}";
        }
    }
}

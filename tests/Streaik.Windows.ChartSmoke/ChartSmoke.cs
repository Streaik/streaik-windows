using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Charts;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Streaik.Client;
using System.Text.Json;

namespace Streaik.Windows;

/// <summary>Interactive Windows smoke test; uses the production chart renderer and XAML resources.</summary>
public partial class App : Application
{
    public App() => InitializeComponent();

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var window = new Window { Title = "Streaik native chart smoke test" };
        bool capturePixels = !Environment.GetCommandLineArgs().Contains("--layout-only", StringComparer.Ordinal);
        try
        {
            var fence = LocalPlugins.NativeChartInstructions[LocalPlugins.NativeChartInstructions.IndexOf("```winui-chart", StringComparison.Ordinal)..];
            var root = new Grid { Padding = new(20) };
            window.Content = root;
            window.Activate();
            foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
            foreach (var type in new[] { "BarSeries", "LineSeries" })
            {
                root.RequestedTheme = theme;
                var markdown = "**Before**\n\n" + fence.Replace("BarSeries", type, StringComparison.Ordinal) + "\n\n**After**";
                var formatted = ReplyMarkdown.Render(markdown) as StackPanel;
                Require(formatted is { Children.Count: 3 } && formatted.Children[0] is RichTextBlock && formatted.Children[2] is RichTextBlock,
                    "Chart did not preserve the surrounding Markdown blocks.");
                var panel = (StackPanel)formatted!.Children[1];
                var chart = (Chart)panel.Children[0];
                Require(chart.Series.Count == 1 && chart.Axes.Count == 2 && panel.Children[1] is Expander,
                    "Chart axes, series, or copyable source were lost.");
                root.Children.Clear();
                root.Children.Add(formatted);
                await Task.Delay(1000);
                Require(chart.ActualWidth > 60 && chart.ActualHeight > 60, $"{type} did not lay out in {theme} mode.");
                if (capturePixels) Require(ChartScreenCapture.CountPlotPixels(window, chart) > 100, $"{type} had no visible plotted data in {theme} mode.");
            }

            foreach (var invalid in new[] { "```winui-chart\n{broken}\n```", fence[..^3], fence.Replace("winui-chart", "json", StringComparison.Ordinal) })
                Require(ReplyMarkdown.Render(invalid) is RichTextBlock code && code.Blocks[0] is Paragraph { Inlines.Count: > 0 },
                    "An invalid, unclosed, or unrelated fence did not stay as code.");
            await CheckMarkdownTableAsync(root);
            await CheckUsageAsync(window, root, capturePixels);
            File.WriteAllText("chart-smoke-result.txt", $"Native chat and Usage charts {(capturePixels ? "plotted data" : "laid out (pixel capture disabled)")} in light and dark themes; Markdown tables, Usage tabs, Agentic, and media loading passed.");
            Environment.Exit(0);
        }
        catch (Exception error)
        {
            File.WriteAllText("chart-smoke-result.txt", error.ToString());
            Environment.Exit(1);
        }
    }

    private static async Task CheckMarkdownTableAsync(Grid root)
    {
        const string markdown = """
            A quick comparison:

            | Kenmerk | Anguilla | Antarctica |
            | :--- | :---: | ---: |
            | **Hoofdstad** | [The Valley](https://example.test/) | Geen |
            | Bevolking | 15.900 | Geen permanente bevolking; het aantal onderzoekers en medewerkers wisselt per seizoen. |
            | Valuta \| code | `XCD` | Geen officiële valuta |

            Antarctica is much larger.
            """;
        var formatted = ReplyMarkdown.Render(markdown) as StackPanel;
        Require(formatted is { Children.Count: 3 } && formatted.Children[0] is RichTextBlock
            && formatted.Children[1] is ScrollViewer { Content: Border { Child: Grid } } && formatted.Children[2] is RichTextBlock,
            "The comparison table did not render between its surrounding paragraphs.");
        var scroll = (ScrollViewer)formatted!.Children[1];
        var table = (Grid)((Border)scroll.Content).Child;
        Require(table.RowDefinitions.Count == 4 && table.ColumnDefinitions.Count == 3 && table.Children.Count == 12,
            "The table did not keep its rows and columns.");
        var header = (Border)table.Children[0];
        Require(TextAt(0).FontWeight.Weight == Microsoft.UI.Text.FontWeights.SemiBold.Weight
            && TextAt(0).TextAlignment == TextAlignment.Left && TextAt(4).TextAlignment == TextAlignment.Center
            && TextAt(8).TextAlignment == TextAlignment.Right && TextAt(3).IsTextSelectionEnabled,
            "Table header styling, column alignment, or selection was lost.");
        Require(InlinesAt(3).OfType<Bold>().Any() && InlinesAt(4).OfType<Hyperlink>().Single().NavigateUri.Host == "example.test"
            && string.Concat(InlinesAt(9).OfType<Run>().Select(run => run.Text)) == "Valuta | code"
            && InlinesAt(10).OfType<Run>().Single().FontFamily.Source == "Consolas", "The cells lost inline formatting or an escaped pipe.");

        root.Children.Clear();
        root.Children.Add(formatted);
        foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
        {
            root.RequestedTheme = theme;
            root.MaxWidth = 720;
            await Task.Delay(300);
            Require(header.Background is SolidColorBrush && header.BorderBrush is SolidColorBrush && TextAt(8).ActualHeight > TextAt(7).ActualHeight,
                $"Table styling or long-cell wrapping failed in {theme} mode.");

            root.MaxWidth = 240;
            await Task.Delay(300);
            Require(scroll.ViewportWidth <= 201 && scroll.ScrollableWidth > 0 && scroll.ScrollableHeight == 0
                && ((RichTextBlock)formatted.Children[2]).ActualWidth <= 201, $"The table widened the transcript in {theme} mode.");
            scroll.ChangeView(scroll.ScrollableWidth, null, null, disableAnimation: true);
            await Task.Delay(150);
            Require(scroll.HorizontalOffset > 0, $"The table could not scroll horizontally in {theme} mode.");
        }
        root.MaxWidth = double.PositiveInfinity;

        const string incomplete = "| Kenmerk | Anguilla |\n| nog | bezig |";
        Require(ReplyMarkdown.Render(incomplete) is RichTextBlock, "A paragraph without a separator became a table.");
        var oversized = "| A | B | C |\n| --- | --- | --- |\n" + string.Join("\n", Enumerable.Repeat("| 1 | 2 | 3 |", 172));
        Require(ReplyMarkdown.Render(oversized) is RichTextBlock fallback && fallback.Blocks[0] is Paragraph paragraph
            && paragraph.Inlines[0] is Run run && run.Text == oversized, "An oversized table did not preserve its original text.");

        RichTextBlock TextAt(int index) => (RichTextBlock)((Border)table.Children[index]).Child;
        InlineCollection InlinesAt(int index) => ((Paragraph)TextAt(index).Blocks[0]).Inlines;
    }

    private static async Task CheckUsageAsync(Window window, Grid root, bool capturePixels)
    {
        using var sample = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "usage.json")));
        var records = sample.RootElement.GetProperty("conversations").EnumerateArray().Select(record => record.Deserialize<Conversation>(PortableConversations.Json)!);
        var data = UsageAnalytics.Build(records);
        var groups = new NavigationView { PaneDisplayMode = NavigationViewPaneDisplayMode.Top, Height = 56, IsSettingsVisible = false };
        var sections = new NavigationView { PaneDisplayMode = NavigationViewPaneDisplayMode.Left, IsSettingsVisible = false };
        int mediaRequests = 0;
        var page = new UsagePage(new TextBlock { Text = L.Text("Usage") }, groups, sections, CancellationToken.None,
            _ => Task.FromResult(data), (kind, _) =>
            {
                mediaRequests++;
                return Task.FromResult(kind == ContentCollection.Videos ? new MediaUsage(3, 0, null, 1, 1, 1) : new MediaUsage(2, 1, .125));
            });
        root.Children.Clear(); root.Children.Add(page);
        foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
        {
            root.RequestedTheme = theme;
            await Task.Delay(1000);
            var chart = Descendants(page).OfType<Chart>().FirstOrDefault();
            Require(chart is not null && chart.Axes.Count == 2 && chart.Series.Count == 1 && chart.ActualWidth > 100,
                $"Usage summary did not lay out its native chart in {theme} mode.");
            if (capturePixels) Require(ChartScreenCapture.CountPlotPixels(window, chart!) > 100, $"Usage summary did not draw plotted data in {theme} mode.");
            var labels = Descendants(page).OfType<TextBlock>().Select(block => block.Text).ToArray();
            Require(labels.Contains("Agentic") && labels.Contains(UsageVisuals.AgenticScore(75)) && mediaRequests == 0, "Usage Summary KPI or lazy Media loading failed.");
        }
        root.MaxWidth = 570;
        sections.SelectedItem = sections.MenuItems[1];
        await Task.Delay(300);
        Require(Descendants(page).OfType<TextBlock>().Any(block => block.Text == L.Text("UsageConversationSizes")), "Vertical Usage navigation did not select Conversations.");
        groups.SelectedItem = groups.MenuItems[^1];
        await Task.Delay(300);
        Require(!sections.IsPaneVisible && mediaRequests == 4 && Descendants(page).OfType<TextBlock>().Any(block => block.Text == L.Text("UsageReportedCost")),
            "Media did not load from the selected tab without a vertical pane.");
        Require(!Descendants(page).OfType<TextBlock>().Any(block => block.Text == "Agentic"), "Conversation KPI leaked into Media.");
        root.MaxWidth = double.PositiveInfinity;
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject node)
    {
        yield return node;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            foreach (var child in Descendants(VisualTreeHelper.GetChild(node, i))) yield return child;
    }

    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}

// The smoke project links UsagePage without the app shell; it only needs the shell's icon factory.
internal static class MainWindow
{
    internal static FluentIcons.WinUI.FluentIcon FluentIconOf(FluentIcons.Common.Icon icon) => new() { Icon = icon, FontSize = 18 };
}

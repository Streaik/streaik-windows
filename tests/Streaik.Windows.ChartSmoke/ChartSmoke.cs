using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Charts;
using Microsoft.UI.Xaml.Documents;
using Streaik.Client;

namespace Streaik.Windows;

/// <summary>Interactive Windows smoke test; uses the production chart renderer and XAML resources.</summary>
public partial class App : Application
{
    public App() => InitializeComponent();

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var window = new Window { Title = "Streaik native chart smoke test" };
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
                Require(ChartScreenCapture.CountPlotPixels(window, chart) > 100, $"{type} had no visible plotted data in {theme} mode.");
            }

            foreach (var invalid in new[] { "```winui-chart\n{broken}\n```", fence[..^3], fence.Replace("winui-chart", "json", StringComparison.Ordinal) })
                Require(ReplyMarkdown.Render(invalid) is RichTextBlock code && code.Blocks[0] is Paragraph { Inlines.Count: > 0 },
                    "An invalid, unclosed, or unrelated fence did not stay as code.");
            File.WriteAllText("chart-smoke-result.txt", "Native bars and lines rendered in light and dark themes; valid source and code fallbacks passed.");
            Environment.Exit(0);
        }
        catch (Exception error)
        {
            File.WriteAllText("chart-smoke-result.txt", error.ToString());
            Environment.Exit(1);
        }
    }

    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}

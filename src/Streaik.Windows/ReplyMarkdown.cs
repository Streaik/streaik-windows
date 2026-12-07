using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Windows.UI.Text;
using MarkdownBlock = Markdig.Syntax.Block;
using MarkdownInline = Markdig.Syntax.Inlines.Inline;
using NativeInline = Microsoft.UI.Xaml.Documents.Inline;

namespace Streaik.Windows;

/// <summary>Renders a bounded subset of Markdown as selectable WinUI text, not HTML or remote media.</summary>
internal static class ReplyMarkdown
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().DisableHtml().Build();
    private static readonly FontFamily CodeFont = new("Consolas");

    public static FrameworkElement? Render(string source)
    {
        if (string.IsNullOrWhiteSpace(source) || source.Length > 48_000) return null;
        var document = Markdown.Parse(source, Pipeline);
        static RichTextBlock TextView() => new() { IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap, FontSize = 14 };
        var view = TextView();
        StackPanel? layout = null;
        var charts = 0;
        foreach (var block in document) RenderBlock(block, 0);
        if (layout is null) return view.Blocks.Count == 0 ? null : view;
        if (view.Blocks.Count > 0) layout.Children.Add(view);
        return layout;

        void RenderBlock(MarkdownBlock block, int depth, string? marker = null, bool quoted = false)
        {
            // Preserve deeply nested or unsupported content as text instead of expanding an arbitrarily deep visual tree.
            if (depth > 10)
            {
                AddParagraph(depth, marker, quoted).Inlines.Add(new Run { Text = Original(block) });
                return;
            }
            switch (block)
            {
                case ListBlock list:
                    if (marker is not null) AddParagraph(depth, marker, quoted);
                    var number = int.TryParse(list.OrderedStart, out var start) ? start : 1;
                    foreach (var item in list.OfType<ListItemBlock>())
                    {
                        var bullet = list.IsOrdered ? $"{number++}. " : "• ";
                        foreach (var child in item)
                        {
                            RenderBlock(child, depth + 1, bullet, quoted);
                            bullet = null;
                        }
                    }
                    break;
                case QuoteBlock quote:
                    if (marker is not null) AddParagraph(depth, marker, quoted);
                    foreach (var child in quote) RenderBlock(child, depth + 1, quoted: true);
                    break;
                case HeadingBlock heading:
                    var title = AddParagraph(depth, marker, quoted);
                    title.FontSize = heading.Level switch { 1 => 23, 2 => 19, _ => 16 };
                    title.FontWeight = FontWeights.SemiBold;
                    AddInlines(heading.Inline, title.Inlines);
                    break;
                case ParagraphBlock paragraph:
                    AddInlines(paragraph.Inline, AddParagraph(depth, marker, quoted).Inlines);
                    break;
                case FencedCodeBlock fence when charts < 8 && fence.Info == "winui-chart"
                    && string.IsNullOrWhiteSpace(fence.Arguments) && fence.ClosingFencedCharCount >= fence.OpeningFencedCharCount
                    && ChatChartJson.TryCreate(fence.Lines.ToString()) is { } chart:
                    charts++;
                    if (marker is not null) AddParagraph(depth, marker, quoted);
                    var panel = new StackPanel { Spacing = 4, Margin = new(Math.Min(depth, 4) * 14, 4, 0, 8) };
                    panel.Children.Add(chart);
                    panel.Children.Add(new Expander { Header = "Chart source", HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        Content = new TextBlock { Text = fence.Lines.ToString(), FontFamily = CodeFont, IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap } });
                    layout ??= new StackPanel();
                    if (view.Blocks.Count > 0) layout.Children.Add(view);
                    layout.Children.Add(panel);
                    view = TextView();
                    break;
                case CodeBlock code:
                    var pre = AddParagraph(depth + 1, marker, quoted);
                    pre.FontFamily = CodeFont;
                    pre.Inlines.Add(new Run { Text = code.Lines.ToString() });
                    break;
                case LinkReferenceDefinitionGroup:
                    break;
                default:
                    AddParagraph(depth, marker, quoted).Inlines.Add(new Run { Text = Original(block) });
                    break;
            }
        }

        Paragraph AddParagraph(int depth, string? marker, bool quoted)
        {
            var paragraph = new Paragraph { Margin = new(Math.Min(depth, 4) * 14, 0, 0, 6) };
            if (quoted) paragraph.FontStyle = FontStyle.Italic;
            if (marker is not null) paragraph.Inlines.Add(new Run { Text = marker });
            view.Blocks.Add(paragraph);
            return paragraph;
        }

        string Original(MarkdownObject part) => part.Span.Start >= 0 && part.Span.End >= part.Span.Start && part.Span.End < source.Length
            ? source[part.Span.Start..(part.Span.End + 1)] : "";

        void AddInlines(ContainerInline? container, InlineCollection destination, int depth = 0)
        {
            if (container is null) return;
            foreach (var inline in container)
            {
                if (depth > 10) destination.Add(new Run { Text = Original(inline) });
                else destination.Add(RenderInline(inline, depth));
            }
        }

        NativeInline RenderInline(MarkdownInline inline, int depth)
        {
            switch (inline)
            {
                case LiteralInline literal: return new Run { Text = literal.Content.ToString() };
                case HtmlEntityInline entity: return new Run { Text = entity.Transcoded.ToString() };
                case CodeInline code: return new Run { Text = code.Content, FontFamily = CodeFont };
                case LineBreakInline { IsHard: true }: return new LineBreak();
                case LineBreakInline: return new Run { Text = " " };
                case EmphasisInline emphasis:
                    Span styled = emphasis.DelimiterCount == 2 ? new Bold() : new Italic();
                    AddInlines(emphasis, styled.Inlines, depth + 1);
                    return styled;
                case LinkInline link:
                    // Image alt text only. Do not resolve the image URL or create an Image control.
                    Span label = !link.IsImage && WebLink(link.Url) is { } uri ? new Hyperlink { NavigateUri = uri } : new Span();
                    if (link.IsImage && link.FirstChild is null) label.Inlines.Add(new Run { Text = L.Text("Image") });
                    else AddInlines(link, label.Inlines, depth + 1);
                    return label;
                case AutolinkInline auto:
                    var text = new Run { Text = auto.Url };
                    if (WebLink(auto.Url) is not { } address) return text;
                    var hyperlink = new Hyperlink { NavigateUri = address };
                    hyperlink.Inlines.Add(text);
                    return hyperlink;
                default: return new Run { Text = Original(inline) };
            }
        }
    }

    private static Uri? WebLink(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps && uri.Host.Length != 0 && uri.UserInfo.Length == 0 ? uri : null;
}

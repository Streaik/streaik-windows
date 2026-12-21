using System.Text;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.VisualBasic.FileIO;
using Streaik.Client;
using Windows.Graphics.Imaging;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private sealed class ActivityCard
    {
        private readonly ContentControl _body = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, IsTabStop = false };
        private readonly ContentControl _icon = new() { IsTabStop = false, VerticalAlignment = VerticalAlignment.Top };
        private readonly TextBlock _title = BodyText("");
        private readonly TextBlock _status = Caption("");
        private readonly ContentControl _price = new() { IsTabStop = false, VerticalAlignment = VerticalAlignment.Center };
        private readonly ContentControl _approval = new() { IsTabStop = true, VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _count = Caption("");
        private readonly StackPanel _pager = new() { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Top };
        private readonly Button _previous;
        private readonly Button _next;
        private IReadOnlyList<ActivityPage> _pages = [];
        private ActivityPage? _displayed;
        private bool _settled;
        private bool _displayedSettled;
        private string? _tab;

        public int? SelectedPart { get; set; }
        public Border Root { get; }

        public ActivityCard()
        {
            var layout = new StackPanel { Spacing = 4 };
            var header = new Grid { ColumnSpacing = 6 };
            header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            _title.Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"];
            AutomationProperties.SetHeadingLevel(_title, AutomationHeadingLevel.Level3);
            labels.Children.Add(_title);
            var badges = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            _status.VerticalAlignment = VerticalAlignment.Center;
            var shield = FluentIconOf(Icon.ShieldCheckmark);
            shield.FontSize = 14;
            _approval.Content = new Border { Style = (Style)Application.Current.Resources["ChatBadgeStyle"], Child = shield };
            _approval.Localize(AutomationProperties.NameProperty, "ApprovalSignature");
            badges.Children.Add(_status);
            badges.Children.Add(_price);
            badges.Children.Add(_approval);
            labels.Children.Add(badges);
            _previous = IconButton(L.Ref("PreviousActivity"), Icon.ChevronLeft, (_, _) => Select(-1));
            _next = IconButton(L.Ref("NextActivity"), Icon.ChevronRight, (_, _) => Select(1));
            _count.VerticalAlignment = VerticalAlignment.Center;
            AutomationProperties.SetLiveSetting(_count, AutomationLiveSetting.Polite);
            _pager.Children.Add(_previous);
            _pager.Children.Add(_count);
            _pager.Children.Add(_next);
            Grid.SetColumn(labels, 1);
            Grid.SetColumn(_pager, 2);
            header.Children.Add(_icon);
            header.Children.Add(labels);
            header.Children.Add(_pager);
            layout.Children.Add(header);
            layout.Children.Add(_body);
            Root = new() { Style = (Style)Application.Current.Resources["ChatActivityRailStyle"], Child = layout };
            Root.Localize(AutomationProperties.NameProperty, "AssistantActivity");
        }

        public void Update(IReadOnlyList<ActivityPage> pages, bool settled)
        {
            _pages = pages;
            _settled = settled;
            ShowPage();
        }

        private int PageIndex()
        {
            if (SelectedPart is { } selected)
                for (var i = 0; i < _pages.Count; i++)
                    if (_pages[i].Index == selected) return i;
            return _pages.Count - 1;
        }

        private void Select(int offset)
        {
            var index = PageIndex() + offset;
            if (index < 0 || index >= _pages.Count) return;
            SelectedPart = _pages[index].Index;
            ShowPage();
            // If the clicked button just became disabled, keep focus in the pager.
            if (offset < 0 && !_previous.IsEnabled) _next.Focus(FocusState.Programmatic);
            if (offset > 0 && !_next.IsEnabled) _previous.Focus(FocusState.Programmatic);
        }

        private void ShowPage()
        {
            var index = PageIndex();
            var page = _pages[index];
            _count.Text = L.Text("N0OfN0", (index + 1), _pages.Count);
            _previous.IsEnabled = index > 0;
            _next.IsEnabled = index < _pages.Count - 1;
            _pager.Visibility = _pages.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            var formatReasoning = _settled && page.Reasoning is not null;
            if (page == _displayed && _displayedSettled == formatReasoning) return;
            if (_displayed?.Index != page.Index) _tab = null;
            if (_displayed is null || (_displayed.Reasoning is null) != (page.Reasoning is null))
                _icon.Content = FluentIconOf(page.Reasoning is null ? Icon.Wrench : Icon.BrainCircuit);
            _title.Text = page.Title;
            _status.Text = page.Status ?? "";
            _status.Visibility = page.Status is null ? Visibility.Collapsed : Visibility.Visible;
            if (_displayed?.Cost != page.Cost) _price.Content = page.Cost is { } cost ? CostBadge(cost, tool: true) : null;
            _price.Visibility = page.Cost is null ? Visibility.Collapsed : Visibility.Visible;
            if (_displayed?.ApprovalSignature != page.ApprovalSignature)
            {
                ToolTipService.SetToolTip(_approval, page.ApprovalSignature is { } signature
                    ? new TextBlock { Text = signature, TextWrapping = TextWrapping.Wrap, MaxWidth = 320 } : null);
                AutomationProperties.SetHelpText(_approval, page.ApprovalSignature ?? "");
            }
            _approval.Visibility = page.ApprovalSignature is null ? Visibility.Collapsed : Visibility.Visible;
            var previous = _displayed;
            _displayed = page;
            _displayedSettled = formatReasoning;

            if (page.Reasoning is { } reasoning)
            {
                if (!formatReasoning && previous?.Index == page.Index && _body.Content is TextBlock live) live.Text = reasoning;
                else _body.Content = (formatReasoning ? ReplyMarkdown.Render(reasoning) : null) ?? SelectableText(reasoning);
            }
            else if (previous?.Index != page.Index || previous.Error != page.Error
                || !previous.Input.Equals(page.Input) || !previous.Output.Equals(page.Output) || previous.Markdown != page.Markdown)
                _body.Content = ToolDetails(page, _tab, selected => _tab = selected);

            _body.Visibility = _body.Content is null ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private static TextBlock Caption(string text)
    {
        var label = BodyText(text);
        label.Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"];
        return label;
    }

    private static TextBlock SelectableText(string text)
    {
        var body = BodyText(text);
        body.IsTextSelectionEnabled = true;
        return body;
    }

    private static FrameworkElement? ToolDetails(ActivityPage page, string? selected, Action<string> select)
    {
        const string markdownKey = "file-markdown-preview";
        var audioKey = L.Text("Audio");
        var result = ToolOutputView.From(page.Output);
        var panels = new Dictionary<string, Func<FrameworkElement>>();
        if (page.Input.ValueKind != JsonValueKind.Undefined) panels.Add(L.Text("Input"), () => JsonViewer.ForValue(page.Input, "Tool input"));
        if (result.Structured.ValueKind != JsonValueKind.Undefined) panels.Add(L.Text("Structured"), () => JsonViewer.ForValue(result.Structured, "Structured tool output"));
        if (result.Csv.Count != 0) panels.Add("CSV", () => CsvPanel(result.Csv));
        if (result.Text.Count != 0) panels.Add(L.Text("Text"), () => JsonViewer.ForText(string.Join("\n\n", result.Text), "Tool result text"));
        if (result.Images.Count != 0) panels.Add(L.Text("Images"), () => ImagePanel(result.Images));
        if (result.Audio.Count != 0) panels.Add(audioKey, () => AudioPanel(result.Audio));
        if (result.Output.ValueKind != JsonValueKind.Undefined) panels.Add(L.Text("Output"), () => JsonViewer.ForValue(result.Output, L.Text("ToolOutput")));
        if (page.Markdown is { } markdown) panels.Add(markdownKey, () => ReplyMarkdown.Render(markdown.Text) ?? SelectableText(markdown.Text));

        if (page.Error is null && panels.Count == 0) return null;
        var layout = new StackPanel { Spacing = 4 };
        if (page.Error is { } error) layout.Children.Add(SelectableText(error));
        if (panels.Count == 0) return layout;

        var tabs = FilterTabs(L.Text("ToolDetails"), panels.Keys.Select(key => (key, key == markdownKey ? page.Markdown!.Name : key)));
        tabs.Height = 46;
        var show = selected is not null && panels.ContainsKey(selected) ? selected
            : page.Markdown is not null ? markdownKey : panels.ContainsKey(audioKey) ? audioKey : panels.ContainsKey("CSV") ? "CSV" : panels.Keys.First();
        tabs.SelectedItem = tabs.MenuItems.OfType<NavigationViewItem>().First(item => (string)item.Tag == show);
        var content = new ContentControl { IsTabStop = false, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var visited = new Dictionary<string, FrameworkElement>();
        tabs.SelectionChanged += (_, _) => Show();
        tabs.ItemInvoked += (_, args) =>
        {
            if (args.InvokedItemContainer is NavigationViewItem { Tag: string key }) select(key);
        };
        layout.Children.Add(tabs);
        layout.Children.Add(content);
        Show();
        return layout;

        void Show()
        {
            var key = SelectedFilter(tabs);
            if (!panels.TryGetValue(key, out var build)) return;
            if (!visited.TryGetValue(key, out var view)) visited[key] = view = build();
            if (!ReferenceEquals(content.Content, view)) content.Content = view;
        }
    }

    private static FrameworkElement AudioPanel(IReadOnlyList<ToolAudio> clips)
    {
        var panel = new StackPanel { Spacing = 6 };
        foreach (var clip in clips)
        {
            var element = SpeechPlayer(visible: true, height: 56);
            AutomationProperties.SetName(element, L.Text("Audio"));
            var error = Caption(L.Text("CouldNotOpenAttachment"));
            error.Visibility = Visibility.Collapsed;
            MediaPlayer? player = null;
            MediaSource? source = null;
            IRandomAccessStream? stream = null;
            element.Loaded += (_, _) =>
            {
                if (player is not null) return;
                try
                {
                    error.Visibility = Visibility.Collapsed;
                    stream = new MemoryStream(Convert.FromBase64String(clip.Base64), writable: false).AsRandomAccessStream();
                    source = MediaSource.CreateFromStream(stream, clip.MimeType);
                    player = new() { AutoPlay = false };
                    player.MediaFailed += (failed, _) => element.DispatcherQueue.TryEnqueue(() =>
                    {
                        if (ReferenceEquals(player, failed)) { Release(); error.Visibility = Visibility.Visible; }
                    });
                    player.Source = source;
                    element.SetMediaPlayer(player);
                }
                catch (Exception ex) when (ex is FormatException or ArgumentException or System.Runtime.InteropServices.COMException)
                { Release(); error.Visibility = Visibility.Visible; }
            };
            element.Unloaded += (_, _) => Release();
            panel.Children.Add(element);
            panel.Children.Add(error);

            void Release()
            {
                if (player is not null) element.SetMediaPlayer(null);
                player?.Dispose(); source?.Dispose(); stream?.Dispose();
                player = null; source = null; stream = null;
            }
        }
        return panel;
    }

    private static FrameworkElement CsvPanel(IReadOnlyList<ToolCsv> files)
    {
        if (files.Count == 1) return CsvPreview(files[0]);
        var panel = new StackPanel { Spacing = 4 };
        var picker = new ComboBox { ItemsSource = files.Select((file, i) => file.Name ?? $"attachment-{i + 1}.csv").ToArray(), SelectedIndex = 0 };
        picker.Localize(AutomationProperties.NameProperty, "CSVAttachment");
        var preview = new ContentControl { IsTabStop = false, HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = CsvPreview(files[0]) };
        picker.SelectionChanged += (_, _) => { if (picker.SelectedIndex >= 0) preview.Content = CsvPreview(files[picker.SelectedIndex]); };
        panel.Children.Add(picker);
        panel.Children.Add(preview);
        return panel;
    }

    private static FrameworkElement CsvPreview(ToolCsv file)
    {
        const int maxLength = 512 * 1024, maxRows = 24, maxColumns = 12;
        var source = file.Text;
        if (source is null && file.Base64 is { Length: <= maxLength } encoded)
        {
            try { source = Encoding.UTF8.GetString(DecodeBase64(encoded)); }
            catch (FormatException) { return Caption("This CSV attachment could not be decoded."); }
        }
        if (source is null || source.Length > maxLength) return Caption("This CSV attachment is too large to preview.");
        using var parser = new TextFieldParser(new StringReader(source)) { HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = false };
        parser.SetDelimiters(",");
        var table = new Grid { ColumnSpacing = 10, RowSpacing = 4, Padding = new(6) };
        var limited = false;
        try
        {
            while (!parser.EndOfData && table.RowDefinitions.Count < maxRows)
            {
                if (parser.ReadFields() is not { } row) break;
                var rowIndex = table.RowDefinitions.Count;
                table.RowDefinitions.Add(new() { Height = GridLength.Auto });
                limited |= row.Length > maxColumns;
                foreach (var (column, cell) in row.Take(maxColumns).Index())
                {
                    if (column == table.ColumnDefinitions.Count) table.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                    limited |= cell.Length > 120;
                    var label = SelectableText(cell.Length > 120 ? cell[..120] + "…" : cell);
                    if (rowIndex == 0) label.Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"];
                    Grid.SetRow(label, rowIndex);
                    Grid.SetColumn(label, column);
                    table.Children.Add(label);
                }
            }
            limited |= !parser.EndOfData;
        }
        catch (MalformedLineException) { return JsonViewer.PlainText(source, "CSV attachment"); }
        if (table.RowDefinitions.Count == 0) return Caption("This CSV attachment is empty.");
        var result = new StackPanel { Spacing = 2 };
        result.Children.Add(new ScrollViewer { Content = table, MaxHeight = 280, HorizontalScrollMode = ScrollMode.Enabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        if (limited) result.Children.Add(Caption("Preview shortened"));
        return result;
    }

    private static FrameworkElement ImagePanel(IReadOnlyList<ToolImage> images)
    {
        var panel = new StackPanel { Spacing = 6 };
        foreach (var (index, image) in images.Index())
        {
            var host = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, IsTabStop = false, Content = Caption("Loading image…") };
            panel.Children.Add(host);
            _ = LoadAsync(host, image, index);
        }
        return panel;

        static async Task LoadAsync(ContentControl host, ToolImage image, int index)
        {
            try
            {
                using var bytes = new MemoryStream(DecodeBase64(image.Base64));
                using var stream = bytes.AsRandomAccessStream();
                var decoder = await BitmapDecoder.CreateAsync(stream);
                if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0 || (long)decoder.PixelWidth * decoder.PixelHeight > 40_000_000)
                {
                    host.Content = Caption("This image is too large to preview.");
                    return;
                }
                stream.Seek(0);
                var bitmap = new BitmapImage();
                if (decoder.PixelWidth >= decoder.PixelHeight) bitmap.DecodePixelWidth = (int)Math.Min(decoder.PixelWidth, 840u);
                else bitmap.DecodePixelHeight = (int)Math.Min(decoder.PixelHeight, 840u);
                await bitmap.SetSourceAsync(stream);
                var preview = new Image { Source = bitmap, MaxHeight = 280, HorizontalAlignment = HorizontalAlignment.Left };
                AutomationProperties.SetName(preview, L.Text("MCPImageN0", (index + 1)));
                host.Content = preview;
            }
            catch (Exception error) when (error is FormatException or ArgumentException or InvalidOperationException
                or NotSupportedException or System.Runtime.InteropServices.COMException)
            { host.Content = Caption("This image could not be previewed."); }
        }
    }

    private static byte[] DecodeBase64(string data) => Convert.FromBase64String(data.PadRight((data.Length + 3) / 4 * 4, '='));
}

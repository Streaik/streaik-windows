using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Streaik.Client;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

internal sealed record DocumentCardData(LibraryDocument File, Func<Task> Open);
internal sealed record MemoryFileCardData(string Path);

public sealed class DocumentCard : UserControl
{
    public DocumentCard() => DataContextChanged += (_, args) => Content = args.NewValue switch
    {
        DocumentCardData item => Build(item.File.Name, item),
        MemoryFileCardData memory => Build(memory.Path),
        _ => null
    };

    private static FrameworkElement Build(string title, DocumentCardData? item = null)
    {
        var body = new Grid { Padding = new(12), ColumnSpacing = 8, RowSpacing = 4 };
        body.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        body.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        body.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        body.RowDefinitions.Add(new() { Height = GridLength.Auto });
        body.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var mark = MainWindow.FluentIconOf(Icon.Document);
        mark.VerticalAlignment = VerticalAlignment.Top;
        AutomationProperties.SetAccessibilityView(mark, AccessibilityView.Raw);
        body.Children.Add(mark);

        var description = new StackPanel { Spacing = 3 };
        var name = Line(title, "BodyStrongTextBlockStyle", 2);
        AutomationProperties.SetHeadingLevel(name, AutomationHeadingLevel.Level2);
        description.Children.Add(name);
        Grid.SetColumn(description, 1);
        Grid.SetColumnSpan(description, 2);
        body.Children.Add(description);

        if (item is null) description.Children.Add(Line(L.Text("Memory")));
        else AddDocumentDetails(body, description, item);

        var border = new Border { CornerRadius = new(8), BorderThickness = new(1), Child = body,
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"] };
        AutomationProperties.SetName(border, title);
        return border;
    }

    private static void AddDocumentDetails(Grid body, StackPanel description, DocumentCardData item)
    {
        var file = item.File;
        description.Children.Add(Line(L.Text(file.Source == DocumentSource.Output ? "Output" : "Input")));
        if (file.Source != DocumentSource.Upload)
            description.Children.Add(Line(string.IsNullOrWhiteSpace(file.ConversationTitle) ? L.Text("Conversation") : file.ConversationTitle));

        var media = Line(file.MediaType);
        media.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetRow(media, 2);
        Grid.SetColumnSpan(media, 2);
        body.Children.Add(media);
        var actionName = L.Text(file.WriteContent is not null ? "SaveDocumentAs" : "OpenDocument", file.Name);
        var action = new Button
        {
            Content = file.WriteContent is not null ? new SymbolIcon(Symbol.Download) : MainWindow.FluentIconOf(file.Link is not null ? Icon.Link : Icon.FolderOpen),
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"]
        };
        AutomationProperties.SetName(action, actionName);
        ToolTipService.SetToolTip(action, actionName);
        action.Click += async (_, _) => await item.Open();
        Grid.SetColumn(action, 2);
        Grid.SetRow(action, 2);
        body.Children.Add(action);
    }

    private static TextBlock Line(string value, string style = "CaptionTextBlockStyle", int maxLines = 1)
    {
        var text = new TextBlock { Text = value, Style = (Style)Application.Current.Resources[style], MaxLines = maxLines,
            TextWrapping = maxLines == 1 ? TextWrapping.NoWrap : TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis };
        ToolTipService.SetToolTip(text, value);
        return text;
    }
}

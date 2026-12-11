using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Streaik.Windows;

internal static class CardPreview
{
    public static TextBlock Text(string text) => new()
    {
        Text = text,
        Style = (Style)Application.Current.Resources["BodyTextBlockStyle"],
        TextWrapping = TextWrapping.Wrap,
        MaxLines = 3,
        TextTrimming = TextTrimming.CharacterEllipsis
    };
}

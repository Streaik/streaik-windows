using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Streaik.Client;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private async Task<bool> ShowToolApprovalAsync(ChatToolApproval request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!CanShowSettings || Shell.XamlRoot is not { } root)
            throw new ClientFailure("The tool approval dialog is unavailable. The tool was not approved.");

        var isResult = request.Result is not null;
        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(BodyText(request.Server is { Length: > 0 } server ? $"{request.Name} · {server}" : request.Name));
        content.Children.Add(BodyText(isResult ? "Allow this completed tool result to be sent to the model?" : "Allow the assistant to run this tool with the input below?"));
        content.Children.Add(JsonBlock("Input", request.Input));
        if (request.Result is { } result) content.Children.Add(JsonBlock("Result", result));

        var dialog = new ContentDialog
        {
            XamlRoot = root, RequestedTheme = Shell.RequestedTheme, Title = isResult ? "Review tool result" : "Approve tool call",
            PrimaryButtonText = isResult ? "Share result" : "Allow", CloseButtonText = "Decline", DefaultButton = ContentDialogButton.Close,
            Content = new ScrollViewer { Content = content, MaxHeight = 440, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
        };
        _settingsDialog = dialog;
        using var stop = token.Register(() => DispatcherQueue.TryEnqueue(() =>
        {
            if (ReferenceEquals(_settingsDialog, dialog)) dialog.Hide();
        }));
        try
        {
            var choice = await dialog.ShowAsync();
            token.ThrowIfCancellationRequested();
            return !_closed && choice == ContentDialogResult.Primary;
        }
        finally { if (ReferenceEquals(_settingsDialog, dialog)) _settingsDialog = null; }
    }

    private static TextBox JsonBlock(string label, JsonElement value) => new()
    {
        Header = label, AcceptsReturn = true, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
        FontFamily = new FontFamily("Consolas"), MaxHeight = 240, Text = JsonSerializer.Serialize(value, PortableConversations.Json)
    };
}

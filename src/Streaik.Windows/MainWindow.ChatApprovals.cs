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
        content.Children.Add(BodyText(isResult ? L.Text("AllowThisCompletedToolResultToBeSentToTheModel") : L.Text("AllowTheAssistantToRunThisToolWithTheInputBelow")));
        content.Children.Add(JsonBlock(L.Text("Input"), request.Input));
        if (request.Result is { } result) content.Children.Add(JsonBlock("Result", result));

        var dialog = new ContentDialog
        {
            XamlRoot = root, RequestedTheme = Shell.RequestedTheme, Title = isResult ? L.Text("ReviewToolResult") : L.Text("ApproveToolCall"),
            PrimaryButtonText = isResult ? L.Text("ShareResult") : L.Text("Allow"),  DefaultButton = ContentDialogButton.Close,
            Content = new ScrollViewer { Content = content, MaxHeight = 440, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
        }.Localize(ContentDialog.CloseButtonTextProperty, "Decline");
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

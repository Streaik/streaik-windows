using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Streaik.Client;
using Windows.System;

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

        var decline = new Button().Localize(ContentControl.ContentProperty, "Decline");
        var approve = ChatDecisionButton(isResult ? "ShareResult" : "Approve");
        var dialog = ChatDecisionDialog(root, isResult ? "ReviewToolResult" : "Tool", content, decline, approve);
        var approved = false;
        decline.Click += (_, _) => dialog.Hide();
        approve.Click += (_, _) => { approved = true; dialog.Hide(); };
        _settingsDialog = dialog;
        using var stop = token.Register(() => DispatcherQueue.TryEnqueue(() =>
        {
            if (ReferenceEquals(_settingsDialog, dialog)) dialog.Hide();
        }));
        try
        {
            await dialog.ShowAsync();
            token.ThrowIfCancellationRequested();
            return !_closed && approved;
        }
        finally { if (ReferenceEquals(_settingsDialog, dialog)) _settingsDialog = null; }
    }

    private static Button ChatDecisionButton(string label) => new Button
    {
        Style = (Style)Application.Current.Resources["AccentButtonStyle"]
    }.Localize(ContentControl.ContentProperty, label);

    private ContentDialog ChatDecisionDialog(XamlRoot root, string title, FrameworkElement content, params Button[] actions)
    {
        // WinUI places its primary action first. Use an explicit footer to match the web's visual and tab order.
        var layout = new Grid { RowSpacing = 16 };
        layout.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        layout.Children.Add(new ScrollViewer { Content = content, MaxHeight = 440, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var footer = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var action in actions) footer.Children.Add(action);
        Grid.SetRow(footer, 1);
        layout.Children.Add(footer);
        var dialog = new ContentDialog { XamlRoot = root, RequestedTheme = Shell.RequestedTheme, Content = layout }
            .Localize(ContentDialog.TitleProperty, title);
        var escape = new KeyboardAccelerator { Key = VirtualKey.Escape, ScopeOwner = dialog };
        escape.Invoked += (_, args) => { args.Handled = true; dialog.Hide(); };
        dialog.KeyboardAccelerators.Add(escape);
        return dialog;
    }

    private static TextBox JsonBlock(string label, JsonElement value) => new()
    {
        Header = label, AcceptsReturn = true, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
        FontFamily = new FontFamily("Consolas"), MaxHeight = 240, Text = JsonSerializer.Serialize(value, PortableConversations.Json)
    };
}

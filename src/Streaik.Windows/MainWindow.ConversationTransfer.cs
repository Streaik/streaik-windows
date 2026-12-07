using Microsoft.UI.Xaml;
using Streaik.Client;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private bool _transferring;

    private void SetHistoryTransferStatus(string message)
    {
        HistoryTransferStatus.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        HistoryTransferStatus.Text = message;
    }

    private async Task ExportConversationAsync(string profile, string id)
    {
        if (_transferring || !CanChangeConnection || _edition.Profile != profile) return;
        _transferring = true;
        try
        {
            if (_state.Find(profile, id) is not { } conversation) return;
            var picker = new FileSavePicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = "Conversation_" + string.Concat(conversation.Title.Select(c => char.IsAsciiLetterOrDigit(c) || c == '-' ? c : '_')) };
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            picker.FileTypeChoices.Add("Conversation JSON", new List<string> { ".json" });
            if (await picker.PickSaveFileAsync() is not { } file || _closed || _edition.Profile != profile) return;
            await FileIO.WriteTextAsync(file, PortableConversations.Write(conversation));
            if (!_closed) SetHistoryTransferStatus(L.Text("ConversationExported"));
        }
        catch (Exception e) when (IsTransferError(e)) { if (!_closed) SetHistoryTransferStatus(L.Text("WindowsCouldNotExportThisConversation")); }
        finally { _transferring = false; }
    }

    private static bool IsTransferError(Exception error) => error is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException;
}

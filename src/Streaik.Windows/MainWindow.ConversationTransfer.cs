using Streaik.Client;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private bool _transferring;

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
            if (!_closed) HistoryTransferStatus.Text = "Conversation exported.";
        }
        catch (Exception e) when (IsTransferError(e)) { if (!_closed) HistoryTransferStatus.Text = "Windows could not export this conversation."; }
        finally { _transferring = false; }
    }

    private static bool IsTransferError(Exception error) => error is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException;
}

using System.Text.Json;
using Microsoft.UI.Xaml;
using Streaik.Client;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private bool _transferring;

    private async void ImportConversations(object sender, RoutedEventArgs args)
    {
        if (_transferring || !CanChangeConnection || _edition.Profile is not { } profile) return;
        _transferring = true;
        HistoryImport.IsEnabled = false;
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            picker.FileTypeFilter.Add(".json");
            var files = await picker.PickMultipleFilesAsync();
            if (files.Count == 0 || _closed || _edition.Profile != profile || !CanChangeConnection) return;
            var (added, duplicate, invalid, failed) = (0, 0, 0, 0);
            foreach (var file in files)
            {
                try
                {
                    if ((await file.GetBasicPropertiesAsync()).Size > 64 * 1024 * 1024) { invalid++; continue; }
                    var json = await FileIO.ReadTextAsync(file);
                    if (_closed || _edition.Profile != profile || !CanChangeConnection) return;
                    var conversation = PortableConversations.Parse(json);
                    if (conversation.Id == _conversation.Id || !_state.Add(profile, conversation)) duplicate++;
                    else added++;
                }
                catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException) { invalid++; }
                catch (Exception e) when (IsTransferError(e)) { failed++; }
            }
            HistoryTransferStatus.Text = $"Imported {added}. Duplicates: {duplicate}. Invalid or too large: {invalid}. Failed: {failed}.";
            RefreshHistory();
        }
        catch (Exception e) when (IsTransferError(e)) { if (!_closed) HistoryTransferStatus.Text = "Windows could not import these conversations."; }
        finally
        {
            _transferring = false;
            if (!_closed) HistoryImport.IsEnabled = _edition.Profile is not null;
        }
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
            if (!_closed) HistoryTransferStatus.Text = "Conversation exported.";
        }
        catch (Exception e) when (IsTransferError(e)) { if (!_closed) HistoryTransferStatus.Text = "Windows could not export this conversation."; }
        finally { _transferring = false; if (!_closed) HistoryImport.IsEnabled = _edition.Profile is not null; }
    }

    private static bool IsTransferError(Exception error) => error is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException;
}

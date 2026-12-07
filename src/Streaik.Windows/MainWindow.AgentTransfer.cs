using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Streaik.Client;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private void ChangeAgentLibrary(string? profile, Func<AppAgentLibrary, AppAgentLibrary> change)
    {
        var library = profile is null ? _guestAgentLibrary = change(_guestAgentLibrary) : _state.ChangeAgentLibrary(profile, change);
        _effectiveAppAgents = library.Apply(_appAgentCatalog);
        _chatAgentSelection = null;
        CancelAppAgentRequests();
        RefreshChatControls();
        _refreshSettingsConnectionActions?.Invoke();
    }

    private async Task<IReadOnlyList<IStorageItem>> PickAgentFilesAsync()
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        picker.FileTypeFilter.Add(".json");
        return await picker.PickMultipleFilesAsync();
    }

    private static void WireAgentFileDrop(Grid surface, Func<bool> canImport, Func<Func<Task<IReadOnlyList<IStorageItem>>>, Task> import)
    {
        var outline = new Border { Style = (Style)Application.Current.Resources["AgentDropOutlineStyle"],
            IsHitTestVisible = false, Visibility = Visibility.Collapsed };
        surface.Children.Add(outline);
        surface.AllowDrop = true;
        surface.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        Task<bool>? validFiles = null;
        surface.AddHandler(UIElement.DragOverEvent, new DragEventHandler(DragOver), true);
        surface.AddHandler(UIElement.DropEvent, new DragEventHandler(Drop), true);
        surface.DragLeave += (_, _) => ClearHover();
        surface.Unloaded += (_, _) => ClearHover();

        void ClearHover()
        {
            validFiles = null;
            outline.Visibility = Visibility.Collapsed;
        }

        async void DragOver(object sender, DragEventArgs args)
        {
            if (!args.DataView.Contains(StandardDataFormats.StorageItems)) { ClearHover(); return; }
            args.Handled = true;
            args.AcceptedOperation = DataPackageOperation.None;
            if (!canImport()) { ClearHover(); return; }
            var deferral = args.GetDeferral();
            try
            {
                // Query filenames once per drag, not each time the pointer moves between cards.
                var validation = validFiles ??= IsAgentFileDragAsync(args.DataView);
                var valid = await validation;
                if (validFiles != validation || !valid || !canImport()) return;
                args.AcceptedOperation = DataPackageOperation.Copy;
                args.DragUIOverride.IsCaptionVisible = false;
                outline.Visibility = Visibility.Visible;
            }
            finally { deferral.Complete(); }
        }

        async void Drop(object sender, DragEventArgs args)
        {
            ClearHover();
            if (!args.DataView.Contains(StandardDataFormats.StorageItems)) return;
            args.Handled = true;
            var deferral = args.GetDeferral();
            try { await import(async () => await args.DataView.GetStorageItemsAsync()); }
            finally { deferral.Complete(); }
        }
    }

    private static async Task<bool> IsAgentFileDragAsync(DataPackageView data)
    {
        try { return ValidAgentFiles(await data.GetStorageItemsAsync()); }
        catch (Exception error) when (IsAgentFileFailure(error)) { return false; }
    }

    private static bool ValidAgentFiles(IReadOnlyList<IStorageItem> items) => items.Count is > 0 and <= AppAgentImport.CountLimit
        && items.All(item => item is StorageFile file && file.FileType.Equals(".json", StringComparison.OrdinalIgnoreCase));

    private static async Task<AppAgentDefinition[]> ReadAgentFilesAsync(IReadOnlyList<IStorageItem> items, CancellationToken token)
    {
        if (!ValidAgentFiles(items)) throw new ClientFailure(L.Text("AgentImportSelectFiles", AppAgentImport.CountLimit));
        var definitions = new List<AppAgentDefinition>(items.Count);
        long remaining = AppAgentImport.BatchByteLimit;
        foreach (var file in items.Cast<StorageFile>())
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var stream = await file.OpenStreamForReadAsync();
                var (definition, bytes) = await Task.Run(() => AppAgentImport.ReadAsync(stream, remaining, token), token);
                remaining -= bytes;
                definitions.Add(definition);
            }
            catch (InvalidDataException) { throw new ClientFailure(L.Text("AgentImportTooLarge")); }
            catch (Exception error) when (error is JsonException || IsAgentFileFailure(error))
            { throw new ClientFailure(L.Text("AgentImportInvalidFile", file.Name)); }
        }
        return definitions.ToArray();
    }

    private static bool IsAgentFileFailure(Exception error) => error is IOException or UnauthorizedAccessException or COMException;

    private async Task<bool> ConfirmDeleteLocalAgentAsync(AppAgentEntry entry, string? profile, Func<bool> canDelete)
    {
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(BodyText(L.Ref("DeleteLocalAgentConfirmation", entry.Definition.Name)));
        var status = BodyText("");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        SetStatusText(status, null);
        body.Children.Add(status);
        var deleted = false;
        await ShowSettingsDialogAsync(L.Text("DeleteLocalAgent"), SettingsScroll(body), 440, 100, dialog =>
        {
            dialog.PrimaryButtonText = L.Text("Deletef6fdb");
            dialog.CloseButtonText = L.Text("Cancel");
            dialog.DefaultButton = ContentDialogButton.Close;
            dialog.PrimaryButtonClick += (_, args) =>
            {
                if (!canDelete()) { args.Cancel = true; SetStatusText(status, L.Text("AgentProfileChanged")); return; }
                try
                {
                    ChangeAgentLibrary(profile, library => library.DeleteLocal(entry));
                    deleted = true;
                }
                catch (Exception error) when (error is ClientFailure or JsonException || IsAgentFileFailure(error))
                { args.Cancel = true; SetStatusText(status, L.Text("AgentDeleteFailed")); }
            };
        });
        return deleted;
    }
}

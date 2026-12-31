using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private Button CatalogDownload<T>(string filename, Func<T> snapshot, Func<Stream, T, CancellationToken, Task> write)
    {
        var button = IconButton(L.Ref("DownloadCatalog", filename), Icon.ArrowDownload);
        button.Height = 32;
        CancellationTokenSource? active = null;
        button.Unloaded += (_, _) => active?.Cancel();
        button.Click += async (_, _) =>
        {
            if (active is not null || _closed) return;
            using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            active = request;
            var token = request.Token;
            var profile = _edition.Profile;
            button.IsEnabled = false;
            try
            {
                var data = snapshot();
                var picker = new FileSavePicker { SuggestedStartLocation = PickerLocationId.Downloads, SuggestedFileName = Path.GetFileNameWithoutExtension(filename) };
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
                var extension = Path.GetExtension(filename);
                picker.FileTypeChoices.Add(extension[1..].ToUpperInvariant(), [extension]);
                if (await picker.PickSaveFileAsync() is not { } file || token.IsCancellationRequested || profile != _edition.Profile) return;
                // Stream large archives into a transaction. A failed or cancelled export
                // must not replace the destination with a partial ZIP.
                using var transaction = await file.OpenTransactedWriteAsync();
                using var output = transaction.Stream.AsStream();
                output.SetLength(0);
                await Task.Run(() => write(output, data, token), token);
                await output.FlushAsync(token);
                if (!token.IsCancellationRequested && profile == _edition.Profile) await transaction.CommitAsync();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception) { if (!token.IsCancellationRequested) SetStatus(L.Ref("CatalogDownloadFailed", filename)); }
            finally
            {
                active = null;
                if (!token.IsCancellationRequested && profile == _edition.Profile) button.IsEnabled = true;
            }
        };
        return button;
    }
}

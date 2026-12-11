using System.Runtime.InteropServices;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI.Core;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private sealed record ComposerFile(string Name, string FileType, string ContentType, Func<Task<long>> GetSizeAsync,
        Func<CancellationToken, Task<Stream>> OpenReadAsync)
    {
        public static ComposerFile FromStorage(StorageFile file) => new(file.Name, file.FileType, file.ContentType,
            async () => (long)Math.Min((await file.GetBasicPropertiesAsync()).Size, (ulong)long.MaxValue),
            async token => (await file.OpenReadAsync().AsTask(token)).AsStreamForRead());
    }

    private static void EnableComposerFilePaste(TextBox prompt, Func<Func<Task<IReadOnlyList<ComposerFile>>>, Task> load)
    {
        // The text control may only offer Paste for text data. Handle the shortcut here for files and bitmaps.
        prompt.PreviewKeyDown += async (_, args) =>
        {
            if (args.Key != VirtualKey.V || !Down(VirtualKey.Control) || Down(VirtualKey.Menu) || Down(VirtualKey.Shift)
                || prompt.IsReadOnly || GetComposerClipboard() is not { } clipboard) return;
            args.Handled = true;
            await load(() => ReadComposerClipboardFilesAsync(clipboard));
        };
        prompt.Paste += async (_, args) =>
        {
            if (prompt.IsReadOnly || GetComposerClipboard() is not { } clipboard) return;
            args.Handled = true;
            await load(() => ReadComposerClipboardFilesAsync(clipboard));
        };

        static bool Down(VirtualKey key) => InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);
    }

    private static DataPackageView? GetComposerClipboard()
    {
        try
        {
            var clipboard = Clipboard.GetContent();
            return HasComposerClipboardFiles(clipboard) ? clipboard : null;
        }
        catch (Exception error) when (error is COMException or UnauthorizedAccessException) { return null; }
    }

    private static bool HasComposerClipboardFiles(DataPackageView clipboard) =>
        clipboard.Contains(StandardDataFormats.StorageItems) || clipboard.Contains(StandardDataFormats.Bitmap);

    private static IReadOnlyList<ComposerFile> ComposerStorageFiles<T>(IReadOnlyList<T> items) where T : IStorageItem =>
        items.Select(item => item is StorageFile file ? ComposerFile.FromStorage(file)
            : throw new ClientFailure("Attach files, not folders.")).ToArray();

    private static async Task<IReadOnlyList<ComposerFile>> ReadComposerClipboardFilesAsync(DataPackageView clipboard)
    {
        if (clipboard.Contains(StandardDataFormats.StorageItems))
        {
            var items = await clipboard.GetStorageItemsAsync();
            if (items.Count > 0) return ComposerStorageFiles(items);
        }
        if (!clipboard.Contains(StandardDataFormats.Bitmap)) return [];

        var bitmap = await clipboard.GetBitmapAsync();
        using var source = await bitmap.OpenReadAsync();
        var decoder = await BitmapDecoder.CreateAsync(source);
        // Bound decoded memory before asking the codec to materialize the pixels.
        if ((ulong)decoder.PixelWidth * decoder.PixelHeight > 25_000_000)
            throw new ClientFailure("Choose a smaller clipboard image.");
        using var pixels = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight);
        using var png = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, png);
        encoder.SetSoftwareBitmap(pixels);
        await encoder.FlushAsync();
        var bytes = new byte[checked((int)png.Size)];
        png.Seek(0);
        using (var stream = png.AsStreamForRead()) await stream.ReadExactlyAsync(bytes);
        return new[] { new ComposerFile("clipboard-image.png", ".png", "image/png", () => Task.FromResult(bytes.LongLength),
            _ => Task.FromResult<Stream>(new MemoryStream(bytes, writable: false))) };
    }

    private static MenuFlyout BuildComposerAttachmentFlyout(Func<Task> addFile, Func<Task> addLink,
        Func<Task>? showModelContext = null, Func<bool>? canAddFile = null)
    {
        var menu = new MenuFlyout();
        var file = AddItem(L.Text("File"), Icon.Document, addFile);
        if (canAddFile is not null) menu.Opening += (_, _) => file.IsEnabled = canAddFile();
        AddItem(L.Text("AddLink"), Icon.Link, addLink);
        if (showModelContext is not null) AddItem(L.Text("ModelContext"), ModelContextIcon, showModelContext);
        return menu;

        MenuFlyoutItem AddItem(string label, Icon icon, Func<Task> action)
        {
            var item = new MenuFlyoutItem { Text = label, Icon = FluentIconOf(icon) };
            item.Click += async (_, _) => await action();
            menu.Items.Add(item);
            return item;
        }
    }
}

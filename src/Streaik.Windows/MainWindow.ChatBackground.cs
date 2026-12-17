using System.Runtime.InteropServices;
using FluentIcons.Common;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private const int MaxChatBackgroundBytes = 20 * 1024 * 1024;
    private static readonly string[] ChatBackgroundExtensions = [".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp"];
    private readonly string _chatBackgroundPath;
    private Border _chatBackdrop = null!;
    private BitmapImage? _chatBackgroundImage;
    private bool _chatBackgroundBusy = true;
    private event Action? ChatBackgroundChanged;

    private FrameworkElement BuildChatBackgroundSettings()
    {
        var panel = new StackPanel { Spacing = 8 };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var preview = new Border { Width = 32, Height = 32, CornerRadius = new(4), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAccessibilityView(preview, AccessibilityView.Raw);
        var choose = new Button().Localize(ContentControl.ContentProperty, "ChooseImage");
        var change = new Button().Localize(ContentControl.ContentProperty, "ChatBackgroundChange")
            .Localize(AutomationProperties.NameProperty, "ChatBackgroundChangeName");
        var clear = IconButton(L.Ref("ChatBackgroundClear"), Icon.Delete);
        actions.Children.Add(preview);
        actions.Children.Add(choose);
        actions.Children.Add(change);
        actions.Children.Add(clear);
        panel.Children.Add(PreferenceCard("Background", actions));

        var slider = new Slider { Minimum = 0, Maximum = 100, StepFrequency = 1, SmallChange = 1, LargeChange = 10,
                Value = _preferences.ChatBackgroundOpacity, MinWidth = 104, IsThumbToolTipEnabled = false }
            .Localize(AutomationProperties.NameProperty, "ChatBackgroundOpacity");
        var percent = new TextBlock { Text = $"{slider.Value:0}%", MinWidth = 38, TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center };
        var opacityActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        opacityActions.Children.Add(slider);
        opacityActions.Children.Add(percent);
        var opacity = PreferenceCard("ChatBackgroundOpacity", opacityActions);
        panel.Children.Add(opacity);
        var issue = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false };
        panel.Children.Add(issue);

        void Refresh()
        {
            var hasImage = _chatBackgroundImage is not null;
            preview.Background = _chatBackgroundImage is { } image ? BackgroundBrush(image) : null;
            preview.Visibility = change.Visibility = clear.Visibility = opacity.Visibility = hasImage ? Visibility.Visible : Visibility.Collapsed;
            choose.Visibility = hasImage ? Visibility.Collapsed : Visibility.Visible;
            choose.IsEnabled = change.IsEnabled = clear.IsEnabled = !_chatBackgroundBusy;
        }

        async Task UpdateAsync(bool remove)
        {
            if (_chatBackgroundBusy) return;
            _chatBackgroundBusy = true;
            ChatBackgroundChanged?.Invoke();
            try
            {
                if (remove)
                {
                    issue.IsOpen = false;
                    File.Delete(_chatBackgroundPath);
                    ShowChatBackground(null);
                }
                else if (await ImagePicker(extensions: ChatBackgroundExtensions).PickSingleFileAsync() is { } file && !_closed)
                {
                    issue.IsOpen = false;
                    if (!ChatBackgroundExtensions.Contains(file.FileType, StringComparer.OrdinalIgnoreCase)) throw new InvalidDataException();
                    using var original = await file.OpenReadAsync();
                    if (original.Size is 0 or > MaxChatBackgroundBytes) throw new InvalidDataException();
                    using var input = original.AsStreamForRead();
                    var bytes = new byte[(int)original.Size];
                    await input.ReadExactlyAsync(bytes);
                    using var copy = new MemoryStream(bytes, writable: false).AsRandomAccessStream();
                    var image = await DecodeChatBackgroundAsync(copy);
                    if (_closed) return;
                    await SaveChatBackgroundAsync(bytes);
                    if (!_closed) ShowChatBackground(image);
                }
            }
            catch (Exception error) when (error is InvalidDataException or COMException or ArgumentException)
            {
                issue.Localize(InfoBar.MessageProperty, "ChatBackgroundInvalid");
                issue.IsOpen = true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                issue.Localize(InfoBar.MessageProperty, "ChatBackgroundSaveFailed");
                issue.IsOpen = true;
            }
            finally
            {
                _chatBackgroundBusy = false;
                ChatBackgroundChanged?.Invoke();
            }
        }

        choose.Click += async (_, _) => await UpdateAsync(false);
        change.Click += async (_, _) => await UpdateAsync(false);
        clear.Click += async (_, _) => await UpdateAsync(true);
        slider.ValueChanged += (_, args) =>
        {
            var value = (int)Math.Round(args.NewValue);
            _chatBackdrop.Opacity = value / 100d;
            percent.Text = $"{value}%";
            _preferences.ChatBackgroundOpacity = value;
            SavePreferences();
        };
        panel.Loaded += (_, _) => { ChatBackgroundChanged += Refresh; Refresh(); };
        panel.Unloaded += (_, _) => ChatBackgroundChanged -= Refresh;
        Refresh();
        return panel;
    }

    private async Task RestoreChatBackgroundAsync()
    {
        try
        {
            if (!File.Exists(_chatBackgroundPath)) return;
            using var stream = File.OpenRead(_chatBackgroundPath).AsRandomAccessStream();
            var image = await DecodeChatBackgroundAsync(stream);
            if (!_closed) ShowChatBackground(image);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or COMException or ArgumentException)
        { /* Leave the chat unchanged if the saved image cannot be loaded. */ }
        finally
        {
            _chatBackgroundBusy = false;
            ChatBackgroundChanged?.Invoke();
        }
    }

    private async Task SaveChatBackgroundAsync(byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_chatBackgroundPath)!);
        var pending = $"{_chatBackgroundPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllBytesAsync(pending, bytes);
            File.Move(pending, _chatBackgroundPath, overwrite: true);
        }
        finally
        {
            try { File.Delete(pending); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static async Task<BitmapImage> DecodeChatBackgroundAsync(IRandomAccessStream stream)
    {
        if (stream.Size is 0 or > MaxChatBackgroundBytes) throw new InvalidDataException();
        var image = new BitmapImage();
        await image.SetSourceAsync(stream);
        if (image.PixelWidth == 0 || image.PixelHeight == 0) throw new InvalidDataException();
        return image;
    }

    private void ShowChatBackground(BitmapImage? image)
    {
        _chatBackgroundImage = image;
        _chatBackdrop.Background = image is null ? null : BackgroundBrush(image);
    }

    private static ImageBrush BackgroundBrush(BitmapImage image) => new() { ImageSource = image, Stretch = Stretch.UniformToFill };
}

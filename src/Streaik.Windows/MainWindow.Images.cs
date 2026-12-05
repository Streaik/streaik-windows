using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Streaik.Client;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI.Core;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private const int MaxImageReferences = 16;
    private ImagePreferences _imagePreferences = new();
    private string _imagePrompt = "";
    private CatalogItem? _imageModel;
    private string? _imageModelOverride;
    private readonly List<ImageReference> _imageReferences = [];
    private ImageFile? _imageMask;
    private ImageFile? _imageMarkup;
    private readonly List<ImageResult> _imageResults = [];
    private readonly List<string> _imageWarnings = [];
    private CancellationTokenSource? _imageRun;
    private bool _generating => _imageRun is not null;
    private string? _imageStatus;
    private string? _imageError;
    private Action? _refreshImagePage;
    private Action? _refreshImageReferences;
    private Action? _refreshImageResults;

    private sealed record ImageResult(GeneratedImage Image, string Model, ImageSource? Thumbnail);

    private void LoadImagePreferences()
    {
        _imagePreferences = new();
        if (_edition.Profile is not { } profile) return;
        try { _imagePreferences = _state.ReadImagePreferences(profile); }
        catch (IOException) { _imageError = "Windows could not read your image settings."; }
        catch (UnauthorizedAccessException) { _imageError = "Windows could not read your image settings."; }
    }

    private void SaveImagePreferences()
    {
        if (_edition.Profile is not { } profile) return;
        try { _state.SaveImagePreferences(profile, _imagePreferences); }
        catch (IOException) { _imageError = "Windows could not save your image settings. They apply for this session."; }
        catch (UnauthorizedAccessException) { _imageError = "Windows could not save your image settings. They apply for this session."; }
    }

    private void ResetImagesForProfile()
    {
        _imageModel = null;
        _imageModelOverride = null;
        _imagePrompt = "";
        _imageReferences.Clear();
        _imageMask = _imageMarkup = null;
        _imageResults.Clear();
        _imageWarnings.Clear();
        _imageStatus = _imageError = null;
        LoadImagePreferences();
    }

    private void SelectImageRoute(ImageRoute route)
    {
        if (_page != "images" || !CanChangeConnection || _edition.Gateway is null || _imagePreferences.Route == route) return;
        _imageError = _imageStatus = null;
        _imagePreferences = _imagePreferences with { Route = route };
        SaveImagePreferences();
        _refreshImagePage?.Invoke();
    }

    private ImageDraft CurrentImageDraft(string? prompt = null) => new(prompt ?? _imagePrompt, _imageReferences.ToArray(), _imageMask, _imageMarkup);
    private bool CanEditImageDraft => !_closed && _page == "images" && !_connecting && !_generating;
    private bool CanAddImageReferences => CanEditImageDraft && _imagePreferences.Route != ImageRoute.Generations && _imageReferences.Count < MaxImageReferences;

    private Grid BuildImagesPage(TextBlock heading)
    {
        var options = _models.Where(model => model.Type == "image").ToArray();
        var assigned = ResolveAppAgent(AppAgentRole.Image);
        var defaultModel = AppAgentCatalog.PickModel(assigned, options);
        var manualModel = options.FirstOrDefault(model => model.Id == _imageModelOverride);
        _imageModelOverride = manualModel?.Id;
        _imageModel = manualModel ?? defaultModel ?? options.FirstOrDefault();

        var page = new Grid();
        page.RowDefinitions.Add(new() { Height = GridLength.Auto });
        page.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        var model = new DropDownButton { Margin = new(12, 8, 12, 8), HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetName(model, "Select image model");
        var resetModel = new Button { Content = "Use app default" };
        Place(page, model, 0);

        var panel = new StackPanel { Padding = new(22, 16, 22, 24), Spacing = 12 };
        panel.Children.Add(heading);
        var attachments = new StackPanel { Spacing = 4 };
        var removeButtons = new List<Button>();
        panel.Children.Add(attachments);
        var prompt = new TextBox { PlaceholderText = "Describe a new image", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            MinHeight = 70, MaxHeight = 170, Text = _imagePrompt };
        AutomationProperties.SetName(prompt, "Image prompt");
        AutomationProperties.SetHelpText(prompt, "Enter generates images. Shift+Enter starts a new line.");
        var composing = false;
        prompt.TextCompositionStarted += (_, _) => composing = true;
        prompt.TextCompositionEnded += (_, _) => composing = false;
        prompt.LostFocus += (_, _) => composing = false;
        panel.Children.Add(prompt);

        var toolbar = new Grid();
        var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        var add = IconButton("Add attachments", Icon.Add);
        var addMenu = new MenuFlyout();
        var files = new MenuFlyoutItem { Text = "Add image files…" };
        files.Click += async (_, _) => await AddImageFilesAsync();
        var link = new MenuFlyoutItem { Text = "Add image link…" };
        link.Click += async (_, _) => await AddImageLinkAsync();
        addMenu.Items.Add(files);
        addMenu.Items.Add(link);
        add.Flyout = addMenu;
        left.Children.Add(add);
        var settings = IconButton("Image settings", Icon.Settings, async (_, _) => await ShowImageSettingsAsync());
        left.Children.Add(settings);
        toolbar.Children.Add(left);
        var send = IconButton("Generate images", Icon.Send, async (_, _) => await SendAsync());
        send.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        send.HorizontalAlignment = HorizontalAlignment.Right;
        var stop = IconButton("Stop image generation", Icon.Stop);
        stop.HorizontalAlignment = HorizontalAlignment.Right;
        toolbar.Children.Add(send);
        toolbar.Children.Add(stop);
        panel.Children.Add(toolbar);
        prompt.PreviewKeyDown += async (_, args) =>
        {
            if (args.Key != VirtualKey.Enter || composing || InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down)) return;
            args.Handled = true;
            if (send.IsEnabled) await SendAsync();
        };

        var notice = new InfoBar { IsClosable = false };
        panel.Children.Add(notice);
        var progress = new ProgressBar { IsIndeterminate = true };
        AutomationProperties.SetName(progress, "Generating images");
        panel.Children.Add(progress);
        var status = Caption("");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        panel.Children.Add(status);
        var warnings = new InfoBar { IsClosable = false, Severity = InfoBarSeverity.Warning };
        panel.Children.Add(warnings);

        var gallery = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, ItemWidth = 186, ItemHeight = 174,
            HorizontalAlignment = HorizontalAlignment.Left };
        panel.Children.Add(SettingsHeading("My images"));
        var empty = Caption("Generated images appear here for this session.");
        panel.Children.Add(empty);
        panel.Children.Add(gallery);
        Place(page, CenterColumn(new ScrollViewer { Content = panel, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, 940), 1);
        resetModel.Click += (_, _) => SelectModel(null);
        model.Flyout = CatalogPicker("Search image models", () => options, SelectModel, resetModel);
        prompt.TextChanged += (_, _) =>
        {
            if (_generating) return;
            _imagePrompt = prompt.Text;
            _imageError = null;
            Update();
        };
        stop.Click += (_, _) => { _imageRun?.Cancel(); Update(); };
        _refreshImagePage = Update;
        _refreshImageReferences = RenderAttachments;
        _refreshImageResults = RenderGallery;
        RenderAttachments();
        RenderGallery();
        return page;

        void SelectModel(CatalogItem? selection)
        {
            if (!CanChangeConnection || _page != "images") return;
            _imageModelOverride = selection?.Id;
            _imageModel = selection ?? defaultModel ?? options.FirstOrDefault();
            _imageError = _imageStatus = null;
            Update();
        }

        void Update()
        {
            var route = _imagePreferences.Route;
            var issue = ImageRoutes.Issue(route, _imageModel?.Id, CurrentImageDraft(), _imagePreferences.Settings);
            var available = _edition.Gateway is not null && !_connecting;
            model.Content = _imageModel?.Name ?? "Select image model";
            ToolTipService.SetToolTip(model, $"/{route.Path()} · Change in Account → Route");
            model.IsEnabled = CanChangeConnection && available && options.Length > 0;
            resetModel.IsEnabled = model.IsEnabled && _imageModelOverride is not null;
            foreach (var remove in removeButtons) remove.IsEnabled = CanEditImageDraft;
            prompt.IsReadOnly = !CanEditImageDraft;
            // Synchronize the active textbox after success, including after a rebuild.
            if (prompt.Text != _imagePrompt) prompt.Text = _imagePrompt;
            add.IsEnabled = CanAddImageReferences;
            settings.IsEnabled = CanEditImageDraft;
            send.IsEnabled = CanChangeConnection && available && _imageModel is not null && issue is null && !string.IsNullOrWhiteSpace(_imagePrompt);
            send.Visibility = _generating ? Visibility.Collapsed : Visibility.Visible;
            stop.Visibility = _generating ? Visibility.Visible : Visibility.Collapsed;
            stop.IsEnabled = _imageRun?.IsCancellationRequested != true;
            progress.Visibility = _generating ? Visibility.Visible : Visibility.Collapsed;
            var message = _imageError ?? (_connecting ? "Connecting to the Gateway…" : !available ? "Connect to a Gateway to generate images."
                : _imageModel is null ? "No image models are available. Connect an image-capable provider." : issue);
            notice.Message = message ?? "";
            notice.Severity = _imageError is null ? InfoBarSeverity.Informational : InfoBarSeverity.Error;
            notice.IsOpen = message is not null;
            status.Text = _imageStatus ?? "";
            status.Visibility = _imageStatus is null ? Visibility.Collapsed : Visibility.Visible;
            warnings.Message = string.Join("\n", _imageWarnings);
            warnings.IsOpen = _imageWarnings.Count > 0;
        }

        void RenderAttachments()
        {
            attachments.Children.Clear();
            removeButtons.Clear();
            attachments.Visibility = _imageReferences.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            foreach (var reference in _imageReferences)
            {
                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                var name = Caption(reference.Name);
                name.MaxLines = 1;
                name.TextTrimming = TextTrimming.CharacterEllipsis;
                name.VerticalAlignment = VerticalAlignment.Center;
                ToolTipService.SetToolTip(name, reference.Name);
                row.Children.Add(name);
                var remove = IconButton($"Remove {reference.Name}", Icon.Dismiss, (_, _) =>
                {
                    if (!CanEditImageDraft) return;
                    _imageReferences.Remove(reference);
                    _imageError = null;
                    RenderAttachments();
                    prompt.Focus(FocusState.Programmatic);
                });
                Grid.SetColumn(remove, 1);
                row.Children.Add(remove);
                removeButtons.Add(remove);
                attachments.Children.Add(row);
            }
            Update();
        }

        void RenderGallery()
        {
            gallery.Children.Clear();
            empty.Visibility = _imageResults.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            foreach (var result in _imageResults)
            {
                var tile = new StackPanel { Spacing = 6, Width = 154 };
                if (result.Thumbnail is { } thumbnail)
                    tile.Children.Add(new Image { Source = thumbnail, Height = 112, Stretch = Stretch.Uniform });
                else tile.Children.Add(new TextBlock { Text = "Preview unavailable", Height = 112, TextWrapping = TextWrapping.Wrap });
                var label = Caption(result.Model);
                label.MaxLines = 1;
                label.TextTrimming = TextTrimming.CharacterEllipsis;
                tile.Children.Add(label);
                var open = new Button { Content = tile, Margin = new(0, 0, 8, 8), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
                AutomationProperties.SetName(open, $"Open generated image preview · {result.Model}");
                open.Click += async (_, _) => await PreviewImageAsync(result);
                gallery.Children.Add(open);
            }
        }

        async Task SendAsync()
        {
            var instructions = _imageModelOverride is null && _imageModel?.Id == defaultModel?.Id ? assigned?.Definition.Instructions : null;
            await GenerateImagesAsync(instructions);
        }
    }

    private async Task GenerateImagesAsync(string? instructions)
    {
        if (!CanChangeConnection || !CanEditImageDraft || _edition.Gateway is not { } gateway || _imageModel is not { } model
            || string.IsNullOrWhiteSpace(_imagePrompt)) return;
        var (route, settings) = (_imagePreferences.Route, _imagePreferences.Settings);
        var draft = CurrentImageDraft(string.IsNullOrWhiteSpace(instructions) ? _imagePrompt.Trim() : $"{instructions}\n\n{_imagePrompt.Trim()}");
        if (ImageRoutes.Issue(route, model.Id, draft, settings) is not null) return;

        using var run = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _imageRun = run;
        _imageError = null;
        _imageWarnings.Clear();
        var count = settings.Count(route);
        var finished = 0;
        _imageStatus = count == 1 ? "Generating image…" : $"Generating images (0 of {count})…";
        RefreshImageRun();
        try
        {
            foreach (var batch in ImageRoutes.Batches(route, model.Id, settings))
            {
                var reply = await gateway.GenerateImagesAsync(route, model, draft, settings, batch, run.Token);
                run.Token.ThrowIfCancellationRequested();
                // Keep completed batches even if another batch fails or is stopped.
                var results = new List<ImageResult>();
                foreach (var image in reply.Images)
                    results.Add(new(image, reply.ModelId, await LoadImageSourceAsync(image, 320)));
                foreach (var warning in reply.Warnings)
                    if (_imageWarnings.Count < 10 && !_imageWarnings.Contains(warning)) _imageWarnings.Add(warning);
                if (_closed) return;
                _imageResults.InsertRange(0, results);
                TrimImageResults();
                finished += results.Count;
                _imageStatus = $"Generated {finished} of {count} requested images…";
                _refreshImageResults?.Invoke();
                _refreshImagePage?.Invoke();
                run.Token.ThrowIfCancellationRequested();
            }
            _imagePrompt = "";
            _imageReferences.Clear();
            _imageStatus = finished == 1 ? "Image generated." : $"{finished} images generated.";
            _refreshImageReferences?.Invoke();
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested) { _imageStatus = "Image generation stopped."; }
        catch (Exception error) when (!_closed) { _imageError = Problem(error); _imageStatus = null; }
        catch (Exception) when (_closed) { }
        finally
        {
            _imageRun = null;
            if (!_closed) RefreshImageRun();
        }
    }

    private void RefreshImageRun()
    {
        _refreshImagePage?.Invoke();
        RefreshChatControls();
        _refreshSettingsConnectionActions?.Invoke();
    }

    private void TrimImageResults()
    {
        long bytes = 0;
        for (var index = 0; index < _imageResults.Count; index++)
        {
            bytes += _imageResults[index].Image.Bytes.Length;
            if (index < 40 && bytes <= 128L * 1024 * 1024) continue;
            _imageResults.RemoveRange(index, _imageResults.Count - index);
            return;
        }
    }

    private async Task AddImageFilesAsync()
    {
        if (!CanAddImageReferences) return;
        var profile = _edition.Profile;
        try
        {
            var selected = await ImagePicker().PickMultipleFilesAsync();
            if (!CanAddImageReferences || _edition.Profile != profile || selected.Count == 0) return;
            if (_imageReferences.Count + selected.Count > MaxImageReferences) throw new ClientFailure($"Add up to {MaxImageReferences} reference images.");
            var size = _imageReferences.OfType<ImageFile>().Sum(file => file.Bytes.Length);
            var pending = new List<ImageFile>();
            foreach (var file in selected)
            {
                var image = await ReadImageFileAsync(file, ImageRoutes.InputLimit - size);
                size += image.Bytes.Length;
                pending.Add(image);
            }
            if (!CanAddImageReferences || _edition.Profile != profile || _imageReferences.Count + pending.Count > MaxImageReferences) return;
            _imageReferences.AddRange(pending);
            _imageError = null;
            _refreshImageReferences?.Invoke();
        }
        catch (Exception error) when (!_closed && _edition.Profile == profile) { _imageError = Problem(error); _refreshImagePage?.Invoke(); }
        catch (Exception) when (_closed || _edition.Profile != profile) { }
    }

    private async Task AddImageLinkAsync()
    {
        if (!CanAddImageReferences || !CanShowSettings || Shell.XamlRoot is not { } root) return;
        var profile = _edition.Profile;
        var url = new TextBox { Header = "URL", PlaceholderText = "https://example.com/image.png", MaxLength = 4096 };
        var note = Caption("");
        AutomationProperties.SetLiveSetting(note, AutomationLiveSetting.Polite);
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(url);
        body.Children.Add(note);
        var dialog = new ContentDialog { XamlRoot = root, RequestedTheme = Shell.RequestedTheme, Title = "Add image link", Content = body,
            PrimaryButtonText = "Add", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary };
        ImageLink? reference = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            args.Cancel = !ImageLink.TryParse(url.Text, out reference);
            if (args.Cancel) note.Text = "Enter an HTTP or HTTPS URL without credentials.";
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || reference is null || !CanAddImageReferences || _edition.Profile != profile) return;
        _imageReferences.Add(reference);
        _imageError = null;
        _refreshImageReferences?.Invoke();
    }

    private static readonly Dictionary<string, string> ImageMediaTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".webp"] = "image/webp",
        [".gif"] = "image/gif", [".bmp"] = "image/bmp", [".avif"] = "image/avif", [".svg"] = "image/svg+xml"
    };

    private FileOpenPicker ImagePicker(bool pngOnly = false)
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary, ViewMode = PickerViewMode.Thumbnail };
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        if (pngOnly) picker.FileTypeFilter.Add(".png");
        else foreach (var extension in ImageMediaTypes.Keys) picker.FileTypeFilter.Add(extension);
        return picker;
    }

    private static async Task<ImageFile> ReadImageFileAsync(StorageFile file, int remaining = ImageRoutes.FileLimit)
    {
        if (!ImageMediaTypes.TryGetValue(file.FileType, out var type)) throw new ClientFailure("Choose an image file.");
        using var stream = await file.OpenStreamForReadAsync();
        if (stream.Length is <= 0 or > ImageRoutes.FileLimit) throw new ClientFailure("Choose a nonempty image file up to 20 MB.");
        if (stream.Length > remaining) throw new ClientFailure("Image attachments must total 40 MB or less.");
        var bytes = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(bytes);
        return new(file.Name, type, bytes);
    }

    private static async Task<ImageSource?> LoadImageSourceAsync(GeneratedImage image, int width)
    {
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(image.Bytes.AsBuffer());
            stream.Seek(0);
            if (image.Extension == ".svg")
            {
                var vector = new SvgImageSource { RasterizePixelWidth = width };
                return await vector.SetSourceAsync(stream) == SvgImageSourceLoadStatus.Success ? vector : null;
            }
            var bitmap = new BitmapImage { DecodePixelWidth = width, AutoPlay = false };
            await bitmap.SetSourceAsync(stream);
            return bitmap;
        }
        catch (ArgumentException) { return null; }
        catch (IOException) { return null; }
        catch (System.Runtime.InteropServices.COMException) { return null; }
    }

    private async Task PreviewImageAsync(ImageResult result)
    {
        if (!CanShowSettings) return;
        var profile = _edition.Profile;
        var preview = await LoadImageSourceAsync(result.Image, 1600);
        if (_closed || _page != "images" || _edition.Profile != profile) return;
        FrameworkElement body = preview is null ? BodyText("Windows can save this image but couldn’t preview it.")
            : new Image { Source = preview, Stretch = Stretch.Uniform };
        if (preview is BitmapImage bitmap) bitmap.AutoPlay = true;
        AutomationProperties.SetName(body, $"Generated image · {result.Model}");
        var save = false;
        await ShowSettingsDialogAsync("Image preview", body, 720, preview is null ? 80 : 570, dialog =>
        {
            dialog.PrimaryButtonText = "Save image…";
            dialog.PrimaryButtonClick += (_, _) => save = true;
        });
        if (save && !_closed && _edition.Profile == profile) await SaveImageAsync(result.Image);
    }

    private async Task SaveImageAsync(GeneratedImage image)
    {
        try
        {
            var picker = new FileSavePicker { SuggestedFileName = "streaik-image", SuggestedStartLocation = PickerLocationId.PicturesLibrary };
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            picker.FileTypeChoices.Add($"{image.Extension[1..].ToUpperInvariant()} image", new List<string> { image.Extension });
            if (await picker.PickSaveFileAsync() is { } file) await FileIO.WriteBytesAsync(file, image.Bytes);
        }
        catch (Exception error) when (!_closed) { _imageError = Problem(error); _refreshImagePage?.Invoke(); }
        catch (Exception) when (_closed) { }
    }
}

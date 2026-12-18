using System.Collections.ObjectModel;
using System.Text.Json;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Streaik.Client;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI.Core;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private const int MaxImageReferences = 16;
    private ImagePreferences _imagePreferences = new();
    private string _imagePrompt = "";
    // Null inherits the app default; an explicit empty selection stays empty.
    private List<string>? _imageModelSelection;
    private readonly List<ImageReference> _imageReferences = [];
    private ImageFile? _imageMask;
    private ImageFile? _imageMarkup;
    private readonly ObservableCollection<ImageGalleryItem> _imageGallery = [];
    private readonly List<string> _imageWarnings = [];
    private IImageLibrary? _imageLibrary;
    private bool _loadingImageLibrary;
    private string? _imageLibraryError;
    private int _pendingImageCount;
    private CancellationTokenSource? _imageRun;
    private bool _generating => _imageRun is not null;
    private string? _imageStatus;
    private string? _imageError;
    private Action? _refreshImagePage;
    private Action? _refreshImageReferences;
    private bool _loadingImageReferences;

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
        _imageRun?.Cancel();
        _pendingImageCount = 0;
        _imageModelSelection = null;
        _imagePrompt = "";
        _imageReferences.Clear();
        _imageMask = _imageMarkup = null;
        _imageLibrary = null;
        _loadingImageLibrary = false;
        _imageLibraryError = null;
        _imageGallery.Clear();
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
    private bool CanEditImageDraft => !_closed && _page == "images" && !_connecting && !_generating && !ComposerDictating("images");
    private bool CanAddImageReferences => CanEditImageDraft && !_loadingImageReferences && _imagePreferences.Route != ImageRoute.Generations
        && _imageReferences.Count < MaxImageReferences;
    private IEnumerable<CatalogItem> ImageModels => _models.Where(model => model.Type == "image");

    private CatalogItem[] ImageModelChoices()
    {
        var multiple = SelectorFor(AppAgentRole.SelectModel) is not null;
        if (_imageModelSelection is { } selected) return PickedItems(ImageModels, selected, multiple);
        var defaults = ResolveAppAgent(AppAgentRole.Image)?.Definition.ConfiguredModels
            .Where(model => model.Type != "decision").Select(model => model.Id).Distinct(StringComparer.Ordinal).ToArray() ?? [];
        var choices = PickedItems(ImageModels, defaults, multiple);
        return choices.Length != 0 ? choices : ImageModels.FirstOrDefault() is { } fallback ? [fallback] : [];
    }

    private Grid BuildImagesPage(TextBlock heading)
    {
        var page = new Grid();
        page.RowDefinitions.Add(new() { Height = GridLength.Auto });
        page.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        var modelCaption = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis };
        var model = new DropDownButton { MaxWidth = 310, Content = modelCaption };
        model.Localize(AutomationProperties.NameProperty, "SelectImageModel");
        var favorite = BuildSelectionFavoriteButton();
        var clearModel = IconButton(L.Ref("ClearImageModelSelection"), Icon.Dismiss);
        clearModel.VerticalAlignment = VerticalAlignment.Center;
        var pickerBar = FavoritePickerRow(model, favorite, clearModel);
        pickerBar.Margin = new(12, 8, 12, 8);
        Place(page, pickerBar, 0);

        var panel = new StackPanel { Padding = new(0, 16, 0, 12), Spacing = 12 };
        panel.Children.Add(heading);
        var attachments = new StackPanel { Spacing = 4 };
        var removeButtons = new List<Button>();
        panel.Children.Add(attachments);
        var prompt = new TextBox {  AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            MinHeight = 70, MaxHeight = 170, Text = _imagePrompt }.Localize(TextBox.PlaceholderTextProperty, "DescribeANewImage");
        prompt.Localize(AutomationProperties.NameProperty, "ImagePrompt");
        prompt.Localize(AutomationProperties.HelpTextProperty, "EnterGeneratesImagesShiftEnterStartsANewLine");
        var composing = false;
        prompt.TextCompositionStarted += (_, _) => composing = true;
        prompt.TextCompositionEnded += (_, _) => composing = false;
        prompt.LostFocus += (_, _) => composing = false;
        EnableComposerFilePaste(prompt, LoadImageFilesAsync);
        panel.Children.Add(prompt);

        var toolbar = new Grid();
        var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        var add = IconButton(L.Ref("AddAttachments"), Icon.Add);
        add.Flyout = BuildComposerAttachmentFlyout(AddImageFilesAsync, AddImageLinkAsync);
        left.Children.Add(add);
        var settings = IconButton(L.Ref("ImageSettings"), Icon.Settings, async (_, _) => await ShowImageSettingsAsync());
        left.Children.Add(settings);
        toolbar.Children.Add(left);
        var right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 4 };
        var dictate = BuildComposerDictation("images", prompt, () => CanEditImageDraft && !_loadingImageReferences && CanChangeConnection,
            text => { _imagePrompt = text; _imageError = null; }, error => _imageError = error.ToString());
        right.Children.Add(dictate);
        var send = IconButton(L.Ref("GenerateImages"), Icon.Send, async (_, _) => await GenerateImagesAsync());
        send.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        var stop = IconButton(L.Ref("StopImageGeneration"), Icon.Stop);
        right.Children.Add(send);
        right.Children.Add(stop);
        toolbar.Children.Add(right);
        panel.Children.Add(toolbar);
        prompt.PreviewKeyDown += async (_, args) =>
        {
            if (args.Key != VirtualKey.Enter || composing || InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down)) return;
            args.Handled = true;
            if (send.IsEnabled) await GenerateImagesAsync();
        };

        var notice = new InfoBar { IsClosable = false };
        panel.Children.Add(notice);
        var status = Caption("");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        panel.Children.Add(status);
        var warnings = new InfoBar { IsClosable = false, Severity = InfoBarSeverity.Warning };
        panel.Children.Add(warnings);

        var folder = IconButton(L.Ref("OpenImagesFolder"), Icon.FolderOpen, async (_, _) => await OpenImageFolderAsync());
        folder.HorizontalAlignment = HorizontalAlignment.Right;
        folder.Margin = new(0, 12, 0, 0);
        panel.Children.Add(folder);
        var libraryNotice = new InfoBar { IsClosable = false, Severity = InfoBarSeverity.Warning };
        var libraryStatus = Caption("");
        AutomationProperties.SetLiveSetting(libraryStatus, AutomationLiveSetting.Polite);
        panel.Children.Add(libraryNotice);
        panel.Children.Add(libraryStatus);

        // The GridView owns the scroll viewport so only realized tiles load thumbnails.
        var gallery = new GridView
        {
            Margin = new(22, 0, 22, 8),
            Header = panel, ItemsSource = _imageGallery, SelectionMode = ListViewSelectionMode.None, IsItemClickEnabled = true,
            ItemTemplate = (DataTemplate)Shell.Resources["ImageGalleryTileTemplate"],
            ItemsPanel = (ItemsPanelTemplate)Shell.Resources["ImageGalleryPanel"]
        };
        gallery.Localize(AutomationProperties.NameProperty, "MyImages");
        ScrollViewer.SetHorizontalScrollMode(gallery, ScrollMode.Disabled);
        ScrollViewer.SetHorizontalScrollBarVisibility(gallery, ScrollBarVisibility.Disabled);
        gallery.ContainerContentChanging += (_, args) =>
        {
            if (args.InRecycleQueue || args.Item is not ImageGalleryItem item) return;
            args.ItemContainer.IsEnabled = !item.Pending;
            AutomationProperties.SetName(args.ItemContainer, item.Pending ? L.Text("GeneratingImage") : L.Text("OpenGeneratedImagePreview", item.Model));
        };
        gallery.ItemClick += async (_, args) =>
        {
            if (args.ClickedItem is ImageGalleryItem { Pending: false } item) await PreviewImageAsync(item);
        };
        Place(page, CenterColumn(gallery, 940), 1);
        clearModel.Click += (_, _) => ClearSelection();
        model.Flyout = ChatPicker(L.Text("SearchImageModels"), () => ImageModels, () => SelectorFor(AppAgentRole.SelectModel) is not null,
            () => ImageModelChoices().Select(item => item.Id).ToArray(), (removed, added, multiple) =>
            {
                if (!CanChangeConnection || _page != "images") return;
                var previous = ImageModelChoices().Select(item => item.Id).ToArray();
                _imageModelSelection ??= [];
                ChangeCandidates(_imageModelSelection, previous, removed, added, multiple);
                _imageError = _imageStatus = null;
                Update();
            }, ModelProviderType.Image);
        prompt.TextChanged += (_, _) =>
        {
            if (_generating || ComposerDictating(prompt) || _imagePrompt == prompt.Text) return;
            _imagePrompt = prompt.Text;
            _imageError = null;
            Update();
        };
        stop.Click += (_, _) => { _imageRun?.Cancel(); Update(); };
        _refreshImagePage = Update;
        _refreshImageReferences = RenderAttachments;
        if (_imageLibrary is null && _edition.Profile is { } profile)
        {
            _imageLibrary = _centralContent is { } content && _contentMedia is { } cache && _contentLifetime is { } life
                ? new CentralImageLibrary(content, cache, life.Token) : _state.ImageLibrary(profile);
            _ = LoadImageLibraryAsync(_imageLibrary, profile);
        }
        RenderAttachments();
        return page;

        void ClearSelection()
        {
            if (!CanChangeConnection || _page != "images") return;
            if (model.Flyout.IsOpen) model.Flyout.Hide();
            _imageModelSelection = [];
            _imageError = _imageStatus = null;
            model.Focus(FocusState.Programmatic);
            Update();
        }

        void Update()
        {
            var route = _imagePreferences.Route;
            var choices = ImageModelChoices();
            RefreshModelFavorites(favorite, choices);
            var (candidates, issue) = ImageModelSelection.Eligible(choices, route, CurrentImageDraft(), _imagePreferences.Settings);
            var hasModels = ImageModels.Any();
            var available = _edition.Gateway is not null && !_connecting;
            var caption = ModelPickerCaption(choices, L.Text("SelectImageModel"), ModelProviderType.Image, ImageModels);
            modelCaption.Text = caption;
            AutomationProperties.SetHelpText(model, caption);
            ToolTipService.SetToolTip(model, $"{caption}\n/{route.Path()} · Change in Account → Route");
            model.IsEnabled = CanChangeConnection && available && hasModels;
            clearModel.Visibility = choices.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            clearModel.IsEnabled = model.IsEnabled;
            foreach (var remove in removeButtons) remove.IsEnabled = CanEditImageDraft && !_loadingImageReferences;
            prompt.IsReadOnly = !CanEditImageDraft;
            // Synchronize the active textbox after success, including after a rebuild.
            if (!ComposerDictating(prompt) && prompt.Text != _imagePrompt) prompt.Text = _imagePrompt;
            UpdateComposerDictation(dictate, prompt, CanEditImageDraft && !_loadingImageReferences && CanChangeConnection);
            add.IsEnabled = CanAddImageReferences;
            settings.IsEnabled = CanEditImageDraft && !_loadingImageReferences;
            send.IsEnabled = CanEditImageDraft && !_loadingImageReferences && CanChangeConnection && available && _imageLibrary is not null && !_loadingImageLibrary
                && candidates.Length > 0 && !string.IsNullOrWhiteSpace(_imagePrompt);
            send.Visibility = _generating ? Visibility.Collapsed : Visibility.Visible;
            stop.Visibility = _generating ? Visibility.Visible : Visibility.Collapsed;
            stop.IsEnabled = _imageRun?.IsCancellationRequested != true;
            folder.Visibility = _imageGallery.Any(item => item.Saved is not null) ? Visibility.Visible : Visibility.Collapsed;
            folder.Visibility = _centralContent is null ? Visibility.Visible : Visibility.Collapsed;
            folder.IsEnabled = _imageLibrary?.LocalFolder is not null && !_connecting;
            libraryNotice.Message = _imageLibraryError ?? "";
            libraryNotice.IsOpen = _imageLibraryError is not null;
            libraryStatus.Text = _loadingImageLibrary ? L.Text("LoadingSavedImages") : _edition.Profile is null ? L.Text("SignInToViewYourSavedImages") : "";
            libraryStatus.Visibility = libraryStatus.Text.Length > 0 && _imageGallery.Count == 0 && _imageLibraryError is null
                ? Visibility.Visible : Visibility.Collapsed;
            var message = _imageError ?? (_connecting ? "Connecting to the Gateway…" : !available ? "Connect to a Gateway to generate images."
                : !hasModels ? "No image models are available. Connect an image-capable provider." : issue);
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
                var remove = IconButton(L.Ref("Remove", reference.Name), Icon.Dismiss, (_, _) =>
                {
                    if (!CanEditImageDraft || _loadingImageReferences) return;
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
    }

    private async Task GenerateImagesAsync()
    {
        if (!CanChangeConnection || !CanEditImageDraft || _loadingImageReferences || _edition.Gateway is not { } gateway
            || _imageLibrary is not { } library || _loadingImageLibrary || string.IsNullOrWhiteSpace(_imagePrompt)) return;
        var (route, settings) = (_imagePreferences.Route, _imagePreferences.Settings);
        var draft = CurrentImageDraft(_imagePrompt.Trim());
        var (candidates, _) = ImageModelSelection.Eligible(ImageModelChoices(), route, draft, settings);
        if (candidates.Length == 0) return;
        var selector = candidates.Length > 1 ? SelectorFor(AppAgentRole.SelectModel) : null;
        var endpoint = _preferences.DecisionEndpoint;

        using var run = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _imageRun = run;
        _imageError = null;
        _imageWarnings.Clear();
        var count = settings.Count(route);
        _imageStatus = selector is not null ? ChoosingModel : null;
        RefreshImageRun();
        try
        {
            var model = candidates[0];
            if (selector is not null)
            {
                var decision = ImageModelSelection.Request(endpoint, selector.Model, selector.Instructions, candidates, route, draft, settings);
                var answer = await gateway.DecideAsync(decision, run.Token);
                model = candidates.First(candidate => candidate.Id == answer.Choice);
            }
            run.Token.ThrowIfCancellationRequested();

            _imageStatus = count == 1 ? "Generating image…" : "Generating images…";
            _pendingImageCount = count;
            for (var i = 0; i < count; i++) _imageGallery.Insert(0, new());
            RefreshImageRun();
            foreach (var batch in ImageRoutes.Batches(route, model.Id, settings))
            {
                run.Token.ThrowIfCancellationRequested();
                var reply = await gateway.GenerateImagesAsync(route, model, draft, settings, batch, run.Token);
                foreach (var warning in reply.Warnings)
                    if (_imageWarnings.Count < 10 && !_imageWarnings.Contains(warning)) _imageWarnings.Add(warning);
                IReadOnlyList<LibraryImage> saved;
                try { saved = await library.SaveAsync(reply, model.Id, route, draft); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    if (CurrentLibrary())
                    {
                        RemovePendingImages(_pendingImageCount);
                        // Keep the latest failed write available to preview/export without retaining unbounded image bytes.
                        for (var i = _imageGallery.Count - 1; i >= 0; i--)
                            if (_imageGallery[i].Unsaved is not null) _imageGallery.RemoveAt(i);
                        var details = JsonSerializer.SerializeToElement(reply.Response);
                        for (var i = 0; i < reply.Images.Count; i++)
                            _imageGallery.Insert(i, new(Unsaved: reply.Images[i], UnsavedModel: reply.ModelId, UnsavedResponse: details));
                        _imageError = error is ContentStorageFailure ? error.Message : "Windows could not save the generated images to My images. Open a preview to save a copy.";
                        _imageStatus = null;
                    }
                    return;
                }
                if (!CurrentLibrary()) return;
                RemovePendingImages(batch);
                var index = _pendingImageCount;
                if (saved.Count > 0)
                    while (index < _imageGallery.Count && (_imageGallery[index].Saved is not { } previous || previous.CreatedAt > saved[0].CreatedAt)) index++;
                foreach (var image in saved) _imageGallery.Insert(index++, new(image));
                run.Token.ThrowIfCancellationRequested();
            }
            _imagePrompt = "";
            _imageReferences.Clear();
            _imageStatus = null;
            _refreshImageReferences?.Invoke();
        }
        catch (OperationCanceledException) { if (CurrentLibrary()) _imageStatus = "Image generation stopped."; }
        catch (Exception error) when (!_closed) { _imageError = Problem(error); _imageStatus = null; }
        catch (Exception) when (_closed) { }
        finally
        {
            _imageRun = null;
            if (CurrentLibrary())
            {
                RemovePendingImages(_pendingImageCount);
                RefreshImageRun();
            }
        }

        bool CurrentLibrary() => !_closed && ReferenceEquals(library, _imageLibrary);
    }

    private void RefreshImageRun()
    {
        _refreshImagePage?.Invoke();
        RefreshChatControls();
        _refreshSettingsConnectionActions?.Invoke();
    }

    private void RemovePendingImages(int count)
    {
        for (var i = 0; i < count && _pendingImageCount > 0; i++, _pendingImageCount--)
            _imageGallery.RemoveAt(0);
    }

    private async Task LoadImageLibraryAsync(IImageLibrary library, string profile)
    {
        bool Current() => !_closed && ReferenceEquals(_imageLibrary, library) && _edition.Profile == profile;
        _loadingImageLibrary = true;
        try
        {
            var images = await Task.Run(() => library.ListAsync(_lifetime.Token), _lifetime.Token);
            if (Current()) foreach (var image in images) _imageGallery.Add(new(image));
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { if (Current()) _imageLibraryError = error is ContentStorageFailure ? error.Message : "Windows could not load your saved images."; }
        finally
        {
            if (Current())
            {
                _loadingImageLibrary = false;
                _refreshImagePage?.Invoke();
            }
        }
    }

    private async Task OpenImageFolderAsync()
    {
        if (_closed || _connecting || _page != "images" || _imageLibrary?.LocalFolder is not { } path) return;
        var profile = _edition.Profile;
        bool Current() => !_closed && !_connecting && _page == "images" && _edition.Profile == profile;
        try
        {
            Directory.CreateDirectory(path);
            var folder = await StorageFolder.GetFolderFromPathAsync(path);
            if (Current() && !await Launcher.LaunchFolderAsync(folder)) throw new IOException();
        }
        catch (Exception)
        {
            if (!Current()) return;
            _imageError = "Windows could not open the images folder.";
            _refreshImagePage?.Invoke();
        }
    }

    private Task AddImageFilesAsync() => LoadImageFilesAsync(async () => ComposerStorageFiles(await ImagePicker().PickMultipleFilesAsync()));

    private async Task LoadImageFilesAsync(Func<Task<IReadOnlyList<ComposerFile>>> select)
    {
        if (!CanEditImageDraft || _loadingImageReferences || _imagePreferences.Route == ImageRoute.Generations) return;
        var profile = _edition.Profile;
        var route = _imagePreferences.Route;
        _loadingImageReferences = true;
        _refreshImagePage?.Invoke();
        bool Current() => CanEditImageDraft && _edition.Profile == profile && _imagePreferences.Route == route;
        try
        {
            var selected = await select();
            if (!Current() || selected.Count == 0) return;
            if (_imageReferences.Count + selected.Count > MaxImageReferences) throw new ClientFailure($"Add up to {MaxImageReferences} reference images.");
            var size = _imageReferences.OfType<ImageFile>().Sum(file => file.Bytes.Length);
            var pending = new List<ImageFile>();
            foreach (var file in selected)
            {
                var image = await ReadImageFileAsync(file, ImageRoutes.InputLimit - size);
                if (!Current()) return;
                size += image.Bytes.Length;
                pending.Add(image);
            }
            _imageReferences.AddRange(pending);
            _imageError = null;
        }
        catch (Exception error) { if (Current()) _imageError = Problem(error); }
        finally { _loadingImageReferences = false; _refreshImageReferences?.Invoke(); }
    }

    private async Task AddImageLinkAsync()
    {
        if (!CanAddImageReferences || !CanShowSettings || Shell.XamlRoot is not { } root) return;
        var profile = _edition.Profile;
        var url = new TextBox {  PlaceholderText = "https://example.com/image.png", MaxLength = 4096 }.Localize(TextBox.HeaderProperty, "URL");
        var note = Caption("");
        AutomationProperties.SetLiveSetting(note, AutomationLiveSetting.Polite);
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(url);
        body.Children.Add(note);
        var dialog = new ContentDialog { XamlRoot = root, RequestedTheme = Shell.RequestedTheme,  Content = body,
              DefaultButton = ContentDialogButton.Primary }.Localize(ContentDialog.CloseButtonTextProperty, "Cancel").Localize(ContentDialog.PrimaryButtonTextProperty, "Add").Localize(ContentDialog.TitleProperty, "AddLink");
        ImageLink? reference = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            args.Cancel = !ImageLink.TryParse(url.Text, out reference);
            if (args.Cancel) note.Text = L.Text("EnterAnHTTPOrHTTPSURLWithoutCredentials");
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

    private FileOpenPicker ImagePicker(bool pngOnly = false, IEnumerable<string>? extensions = null)
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary, ViewMode = PickerViewMode.Thumbnail };
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        if (pngOnly) picker.FileTypeFilter.Add(".png");
        else foreach (var extension in extensions ?? ImageMediaTypes.Keys) picker.FileTypeFilter.Add(extension);
        return picker;
    }

    private static Task<ImageFile> ReadImageFileAsync(StorageFile file) => ReadImageFileAsync(ComposerFile.FromStorage(file), ImageRoutes.FileLimit);

    private static async Task<ImageFile> ReadImageFileAsync(ComposerFile file, int remaining)
    {
        if (!ImageMediaTypes.TryGetValue(file.FileType, out var type)) throw new ClientFailure("Choose an image file.");
        using var stream = await file.OpenReadAsync(CancellationToken.None);
        if (stream.Length is <= 0 or > ImageRoutes.FileLimit) throw new ClientFailure("Choose a nonempty image file up to 20 MB.");
        if (stream.Length > remaining) throw new ClientFailure("Image attachments must total 40 MB or less.");
        var bytes = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(bytes);
        return new(file.Name, type, bytes);
    }

    private async Task PreviewImageAsync(ImageGalleryItem item)
    {
        if (!CanShowSettings) return;
        var profile = _edition.Profile;
        var preview = await item.LoadSourceAsync(1600, autoplay: true);
        JsonElement result;
        try
        {
            result = item.Saved is { } saved && _imageLibrary is { } library
                ? (await library.ReadResponseAsync(saved, _lifetime.Token)) ?? default : item.UnsavedResponse;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }
        if (!CanShowSettings || _page != "images" || _edition.Profile != profile) return;
        FrameworkElement body = preview is null ? BodyText(L.Ref("WindowsCouldntPreviewThisImage"))
            : new Image { Source = preview, Stretch = Stretch.Uniform, MaxHeight = 440 };
        AutomationProperties.SetName(body, L.Text("GeneratedImage", item.Model));
        var save = false;
        var mime = ImageMediaTypes.GetValueOrDefault(item.Extension, "image/png");
        await ShowMediaDetailsAsync(L.Text("ImagePreview"), item.Model, item.Saved?.CreatedAt, null,
            result, [(mime, body)], preview is null ? 270 : 570, dialog =>
        {
            dialog.PrimaryButtonText = L.Text("MediaDownload");
            dialog.PrimaryButtonClick += (_, _) => save = true;
        });
        if (save && !_closed && _edition.Profile == profile) await SaveImageAsync(item);
    }

    private async Task SaveImageAsync(ImageGalleryItem item)
    {
        var profile = _edition.Profile;
        try
        {
            var picker = new FileSavePicker { SuggestedFileName = "streaik-image", SuggestedStartLocation = PickerLocationId.PicturesLibrary };
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            picker.FileTypeChoices.Add($"{item.Extension[1..].ToUpperInvariant()} image", new List<string> { item.Extension });
            if (await picker.PickSaveFileAsync() is not { } file || _closed || _edition.Profile != profile) return;
            if (item.Unsaved is { } image) await FileIO.WriteBytesAsync(file, image.Bytes);
            else if (item.Saved is { } saved && !string.Equals(file.Path, saved.Path, StringComparison.OrdinalIgnoreCase))
                await (await StorageFile.GetFileFromPathAsync(saved.Path)).CopyAndReplaceAsync(file);
        }
        catch (Exception error) when (!_closed) { _imageError = Problem(error); _refreshImagePage?.Invoke(); }
        catch (Exception) when (_closed) { }
    }
}

using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI.Core;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private const int MaxVideoReferences = 16;
    private string _videoPrompt = "";
    private List<string>? _videoModelSelection;
    private readonly List<VideoReference> _videoReferences = [];
    private VideoFile? _firstVideoFrame, _lastVideoFrame;
    private Action? _refreshVideoPage, _refreshVideoReferences;
    private bool _pickingVideoMedia;

    private IEnumerable<CatalogItem> VideoModels => _models.Where(model => model.Type == "video" && ChatDecisions.QualifiedProvider(model.Id) is not null);
    private bool CanEditVideoDraft => !_closed && _page == "videos" && !_connecting && _videoSubmit is null;
    private bool CanAddVideoMedia => CanEditVideoDraft && !_pickingVideoMedia && _videoReferences.Count < MaxVideoReferences;
    private bool CanSendVideo => CanEditVideoDraft && !_pickingVideoMedia && _videoSession is not null && _edition.Gateway is not null && !_loadingVideos
        && !string.IsNullOrWhiteSpace(_videoPrompt) && VideoModelChoices().Length > 0 && CurrentVideoDraft().MediaBytes <= VideoDraft.ByteLimit;

    private VideoDraft CurrentVideoDraft() => new(_videoPrompt.Trim(), _videoReferences.ToArray(), _firstVideoFrame, _lastVideoFrame);

    private CatalogItem[] VideoModelChoices()
    {
        var multiple = SelectorFor(AppAgentRole.SelectModel) is not null;
        if (_videoModelSelection is { } selected) return PickedItems(VideoModels, selected, multiple);
        var defaults = ResolveAppAgent(AppAgentRole.Video)?.Definition.ConfiguredModels
            .Where(model => model.Type != "decision").Select(model => model.Id).Distinct(StringComparer.Ordinal).ToArray() ?? [];
        var choices = PickedItems(VideoModels, defaults, multiple);
        return choices.Length != 0 ? choices : VideoModels.FirstOrDefault() is { } fallback ? [fallback] : [];
    }

    private Grid BuildVideosPage(TextBlock heading)
    {
        var page = new Grid();
        page.RowDefinitions.Add(new() { Height = GridLength.Auto });
        page.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        var pickerBar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new(12, 8, 12, 8), Spacing = 4 };
        var modelCaption = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis };
        var model = new DropDownButton { MaxWidth = 310, Content = modelCaption };
        AutomationProperties.SetName(model, "Select video model");
        var resetModel = new Button { Content = "Use app default" };
        var clearModel = IconButton("Clear video model selection", Icon.Dismiss);
        pickerBar.Children.Add(model);
        pickerBar.Children.Add(clearModel);
        Place(page, pickerBar, 0);

        var panel = new StackPanel { Padding = new(0, 16, 0, 12), Spacing = 12 };
        panel.Children.Add(heading);
        var attachments = new StackPanel { Spacing = 4 };
        panel.Children.Add(attachments);
        var prompt = new TextBox { PlaceholderText = "Describe a new video", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            MinHeight = 70, MaxHeight = 170, Text = _videoPrompt };
        AutomationProperties.SetName(prompt, "Video prompt");
        AutomationProperties.SetHelpText(prompt, "Enter generates a video. Shift+Enter starts a new line.");
        var composing = false;
        prompt.TextCompositionStarted += (_, _) => composing = true;
        prompt.TextCompositionEnded += (_, _) => composing = false;
        prompt.LostFocus += (_, _) => composing = false;
        panel.Children.Add(prompt);

        var toolbar = new Grid();
        var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        var add = IconButton("Add video attachments", Icon.Add);
        var menu = new MenuFlyout();
        var files = new MenuFlyoutItem { Text = "Add image, video, or audio files…" };
        files.Click += async (_, _) => await AddVideoFilesAsync();
        var link = new MenuFlyoutItem { Text = "Add media link…" };
        link.Click += async (_, _) => await AddVideoLinkAsync();
        menu.Items.Add(files);
        menu.Items.Add(link);
        add.Flyout = menu;
        left.Children.Add(add);
        var settings = IconButton("Video settings", Icon.Settings, async (_, _) => await ShowVideoSettingsAsync());
        left.Children.Add(settings);
        toolbar.Children.Add(left);
        var send = IconButton("Generate video", Icon.Send, async (_, _) => await SubmitVideoAsync());
        send.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        send.HorizontalAlignment = HorizontalAlignment.Right;
        toolbar.Children.Add(send);
        panel.Children.Add(toolbar);
        prompt.PreviewKeyDown += async (_, args) =>
        {
            if (args.Key != VirtualKey.Enter || composing || InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down)) return;
            args.Handled = true;
            if (send.IsEnabled) await SubmitVideoAsync();
        };
        var notice = new InfoBar { IsClosable = false, Severity = InfoBarSeverity.Error };
        var storage = new InfoBar { IsClosable = false, Severity = InfoBarSeverity.Warning };
        panel.Children.Add(notice);
        panel.Children.Add(storage);
        var status = Caption("");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        panel.Children.Add(status);
        var title = SettingsHeading("My videos");
        title.Margin = new(0, 12, 0, 0);
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level2);
        panel.Children.Add(title);
        var libraryStatus = Caption("");
        AutomationProperties.SetLiveSetting(libraryStatus, AutomationLiveSetting.Polite);
        panel.Children.Add(libraryStatus);
        var gallery = new ListView
        {
            Margin = new(22, 0, 22, 8), Header = panel, ItemsSource = _videoGallery, SelectionMode = ListViewSelectionMode.None,
            ItemTemplate = (DataTemplate)Shell.Resources["VideoTileTemplate"],
            ItemContainerStyle = new Style(typeof(ListViewItem))
        };
        gallery.ItemContainerStyle.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        gallery.ItemContainerStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(0, 0, 0, 12)));
        AutomationProperties.SetLabeledBy(gallery, title);
        Place(page, CenterColumn(gallery, 940), 1);

        clearModel.Click += (_, _) => SetSelection([]);
        resetModel.Click += (_, _) => SetSelection(null);
        model.Flyout = ChatPicker("Search video models", () => VideoModels, () => SelectorFor(AppAgentRole.SelectModel) is not null,
            () => VideoModelChoices().Select(item => item.Id).ToArray(), (removed, added, multiple) =>
            {
                if (!CanEditVideoDraft) return;
                var previous = VideoModelChoices().Select(item => item.Id).ToArray();
                _videoModelSelection ??= [];
                ChangeCandidates(_videoModelSelection, previous, removed, added, multiple);
                _videoError = null;
                Update();
            }, resetModel, ModelProviderType.Video);
        prompt.TextChanged += (_, _) =>
        {
            if (!CanEditVideoDraft || _videoPrompt == prompt.Text) return;
            _videoPrompt = prompt.Text;
            _videoError = null;
            Update();
        };
        _refreshVideoPage = Update;
        _refreshVideoReferences = RenderAttachments;
        RenderAttachments();
        return page;

        void SetSelection(List<string>? selection)
        {
            if (!CanEditVideoDraft) return;
            if (model.Flyout.IsOpen) model.Flyout.Hide();
            _videoModelSelection = selection;
            _videoError = null;
            model.Focus(FocusState.Programmatic);
            Update();
        }

        void Update()
        {
            var choices = VideoModelChoices();
            modelCaption.Text = choices.Length == 0 ? "Select video model" : string.Join(", ", choices.Select(ModelPickerPresentation.Label));
            AutomationProperties.SetHelpText(model, modelCaption.Text);
            ToolTipService.SetToolTip(model, modelCaption.Text);
            model.IsEnabled = CanEditVideoDraft && VideoModels.Any();
            resetModel.IsEnabled = CanEditVideoDraft && _videoModelSelection is not null;
            clearModel.Visibility = choices.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            clearModel.IsEnabled = model.IsEnabled;
            prompt.IsReadOnly = !CanEditVideoDraft;
            if (prompt.Text != _videoPrompt) prompt.Text = _videoPrompt;
            add.IsEnabled = CanAddVideoMedia;
            settings.IsEnabled = CanEditVideoDraft && !_pickingVideoMedia;
            send.IsEnabled = CanSendVideo;
            attachments.IsHitTestVisible = CanEditVideoDraft && !_pickingVideoMedia;
            foreach (var remove in attachments.Children.OfType<Grid>().SelectMany(row => row.Children.OfType<Button>()))
                remove.IsEnabled = CanEditVideoDraft && !_pickingVideoMedia;
            ShowNotice(notice, _videoError);
            ShowNotice(storage, _videoStorageError);
            status.Text = _connecting ? "Connecting…" : _edition.Gateway is null ? "Connect to a Streaik gateway to generate videos."
                : !VideoModels.Any() ? "No video models are available." : "";
            status.Visibility = status.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            libraryStatus.Text = _loadingVideos ? "Loading videos…" : "No videos yet.";
            libraryStatus.Visibility = _loadingVideos || _videoGallery.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        void RenderAttachments()
        {
            attachments.Children.Clear();
            foreach (var reference in _videoReferences)
                AddRow(reference.Name, () => _videoReferences.Remove(reference));
            if (_firstVideoFrame is { } first) AddRow($"First frame · {first.Name}", () => _firstVideoFrame = null);
            if (_lastVideoFrame is { } last) AddRow($"Last frame · {last.Name}", () => _lastVideoFrame = null);
            attachments.Visibility = attachments.Children.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            Update();
        }

        void AddRow(string label, Action removeItem)
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            var name = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            ToolTipService.SetToolTip(name, label);
            row.Children.Add(name);
            var remove = IconButton($"Remove {label}", Icon.Dismiss, (_, _) =>
            {
                if (!CanEditVideoDraft || _pickingVideoMedia) return;
                removeItem();
                _videoError = null;
                RenderAttachments();
            });
            Grid.SetColumn(remove, 1);
            row.Children.Add(remove);
            attachments.Children.Add(row);
        }
    }

    private static void ShowNotice(InfoBar bar, string? message)
    {
        bar.Message = message ?? "";
        bar.IsOpen = !string.IsNullOrEmpty(message);
    }

    private static readonly Dictionary<string, string> VideoMediaTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".mp4"] = "video/mp4", [".webm"] = "video/webm", [".mov"] = "video/quicktime", [".avi"] = "video/x-msvideo",
        [".mkv"] = "video/x-matroska", [".mpeg"] = "video/mpeg", [".m4v"] = "video/mp4",
        [".mp3"] = "audio/mpeg", [".wav"] = "audio/wav", [".m4a"] = "audio/mp4", [".aac"] = "audio/aac",
        [".ogg"] = "audio/ogg", [".flac"] = "audio/flac", [".opus"] = "audio/opus"
    };

    private async Task AddVideoFilesAsync()
    {
        if (!CanAddVideoMedia) return;
        var session = _videoSession;
        _pickingVideoMedia = true;
        _refreshVideoPage?.Invoke();
        bool Current() => CanEditVideoDraft && ReferenceEquals(session, _videoSession);
        try
        {
            var picker = ImagePicker();
            foreach (var extension in VideoMediaTypes.Keys) picker.FileTypeFilter.Add(extension);
            var files = await picker.PickMultipleFilesAsync();
            if (!Current() || files.Count == 0) return;
            if (files.Count + _videoReferences.Count > MaxVideoReferences) throw new ClientFailure($"Add up to {MaxVideoReferences} references.");
            var remaining = VideoDraft.ByteLimit - CurrentVideoDraft().MediaBytes;
            var selected = new List<VideoFile>();
            foreach (var file in files)
            {
                var media = await ReadVideoFileAsync(file, remaining);
                if (!Current()) return;
                remaining -= media.Bytes.LongLength;
                selected.Add(media);
            }
            _videoReferences.AddRange(selected);
            _videoError = null;
        }
        catch (Exception error) { if (Current()) _videoError = Problem(error); }
        finally { _pickingVideoMedia = false; _refreshVideoReferences?.Invoke(); }
    }

    private async Task AddVideoLinkAsync()
    {
        if (!CanAddVideoMedia || !CanShowSettings) return;
        var session = _videoSession;
        var body = new StackPanel { Spacing = 8 };
        var url = new TextBox { Header = "Media URL", PlaceholderText = "https://example.com/reference.mp4", MaxLength = 4096 };
        var note = new InfoBar { IsClosable = false, Severity = InfoBarSeverity.Error };
        body.Children.Add(url);
        body.Children.Add(note);
        VideoLink? reference = null;
        await ShowSettingsDialogAsync("Add media link", body, 480, 160, dialog =>
        {
            dialog.PrimaryButtonText = "Add";
            dialog.CloseButtonText = "Cancel";
            dialog.PrimaryButtonClick += (_, args) =>
            {
                reference = VideoLink.Parse(url.Text);
                args.Cancel = reference is null;
                ShowNotice(note, args.Cancel ? "Enter an HTTP or HTTPS URL without credentials." : null);
            };
        });
        if (reference is null || !CanAddVideoMedia || !ReferenceEquals(session, _videoSession)) return;
        _videoReferences.Add(reference);
        _videoError = null;
        _refreshVideoReferences?.Invoke();
    }

    private static async Task<VideoFile> ReadVideoFileAsync(StorageFile file, long remaining)
    {
        if (!ImageMediaTypes.TryGetValue(file.FileType, out var type) && !VideoMediaTypes.TryGetValue(file.FileType, out type))
            throw new ClientFailure("Choose a supported image, video, or audio file.");
        using var stream = await file.OpenStreamForReadAsync();
        if (stream.Length <= 0) throw new ClientFailure("Choose a nonempty media file.");
        if (stream.Length > remaining) throw new ClientFailure("Add up to 10 MB of files per video request, including frames.");
        var bytes = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(bytes);
        return new(file.Name, type, bytes);
    }
}

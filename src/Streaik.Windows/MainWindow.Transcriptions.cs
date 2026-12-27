using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Streaik.Client;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private TranscriptionSettings _transcriptionSettings = new();
    private readonly List<StorageFile> _transcriptionFiles = [];
    private readonly List<CompletedTranscription> _transcriptions = [];
    private ITranscriptionLibrary? _transcriptionLibrary;
    private CancellationTokenSource? _transcriptionRun;
    private CancellationTokenSource? _transcriptionDictationStop;
    private bool _loadingTranscriptions, _pickingTranscriptionFiles;
    private int _transcriptionsPageVersion;
    private string? _transcriptionError, _transcriptionPreview, _streamingTranscriptionPreview;
    private bool _streamingTranscriptionUpload;
    private Action? _refreshTranscriptionPage, _renderTranscriptionFiles, _renderTranscriptions;

    private IEnumerable<CatalogItem> TranscriptionCatalog => _models.Where(model => _transcriptionSettings.Route.SupportsFile(model) || model.SupportsRealtime());
    private IEnumerable<CatalogItem> TranscriptionModels => VisiblePickerModels(TranscriptionCatalog);
    private bool CanEditTranscriptions => !_closed && _page == "transcriptions" && !_connecting && _transcriptionRun is null && !_pickingTranscriptionFiles;
    private bool CurrentTranscriptionsPage(int version) => !_closed && _page == "transcriptions" && _transcriptionsPageVersion == version;

    private CatalogItem? TranscriptionChoice()
    {
        var hiddenSelection = false;
        if (_transcriptionSettings.Model is { } selection)
        {
            hiddenSelection = ModelSelection.WithoutHiddenVoiceChoices(TranscriptionCatalog, new[] { selection }, _preferences.ShowVoiceModels) is not null;
            if (!hiddenSelection) return TranscriptionModels.FirstOrDefault(model => model.Id == selection);
        }
        var choices = ProviderFilters.VisibleChoices(ModelProviderType.Transcription, TranscriptionModels, []);
        var model = choices.FirstOrDefault(model => _transcriptionSettings.Route.SupportsFile(model)) ?? choices.FirstOrDefault();
        if (hiddenSelection) _transcriptionSettings = _transcriptionSettings with { Model = model?.Id ?? "" };
        return model;
    }

    private void ResetTranscriptionsForProfile()
    {
        _transcriptionSettings = new();
        _transcriptionFiles.Clear();
        _transcriptions.Clear();
        _transcriptionLibrary = null;
        _transcriptionError = null;
        _loadingTranscriptions = false;
        if (_edition.Profile is not { } profile) return;
        try { _transcriptionSettings = _state.ReadTranscriptionSettings(profile); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { _transcriptionError = L.Text("ReadLocalSettingsFailed"); }
    }

    private void SaveTranscriptionSettings()
    {
        if (_edition.Profile is not { } profile) return;
        try { _state.SaveTranscriptionSettings(profile, _transcriptionSettings); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { _transcriptionError = L.Text("SaveLocalSettingsFailed"); }
    }

    private void SelectTranscriptionRoute(TranscriptionRoute route)
    {
        if (!CanEditTranscriptions || !CanChangeConnection || _edition.Gateway is null || route == _transcriptionSettings.Route) return;
        _transcriptionError = null;
        _transcriptionSettings = _transcriptionSettings with { Route = route };
        SaveTranscriptionSettings();
        _refreshTranscriptionPage?.Invoke();
    }

    private void LeaveTranscriptionsPage()
    {
        _transcriptionsPageVersion++;
        _transcriptionRun?.Cancel();
        _pickingTranscriptionFiles = false;
        _transcriptionPreview = _streamingTranscriptionPreview = null;
        _refreshTranscriptionPage = _renderTranscriptionFiles = _renderTranscriptions = null;
    }

    private Grid BuildTranscriptionsPage(TextBlock heading)
    {
        var page = new Grid();
        page.RowDefinitions.Add(new() { Height = GridLength.Auto });
        page.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        var version = _transcriptionsPageVersion;
        var modelCaption = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis };
        var picker = new DropDownButton { MaxWidth = 310, Content = modelCaption }.Localize(AutomationProperties.NameProperty, "SelectTranscriptionModel");
        var favorite = BuildSelectionFavoriteButton();
        var clear = IconButton(L.Ref("ClearTranscriptionModelSelection"), Icon.Dismiss);
        var pickerBar = FavoritePickerRow(picker, favorite, clear);
        pickerBar.Margin = new(12, 8, 12, 8);
        Place(page, pickerBar, 0);

        var panel = new StackPanel { Padding = new(22, 16, 22, 20), Spacing = 12 };
        panel.Children.Add(heading);
        var dropZone = new StackPanel { Spacing = 6 };
        var hint = Caption("").Localize(TextBlock.TextProperty, "ChooseOrDropAudioFiles");
        var files = new StackPanel { Spacing = 4 };
        var removeButtons = new List<Button>();
        dropZone.Children.Add(hint);
        dropZone.Children.Add(files);
        var composer = TranscriptionCard(dropZone);
        composer.MinHeight = 70;
        composer.AllowDrop = true;
        panel.Children.Add(composer);
        composer.DragOver += (_, args) =>
        {
            if (!args.DataView.Contains(StandardDataFormats.StorageItems)) return;
            args.AcceptedOperation = CanEditTranscriptions ? DataPackageOperation.Copy : DataPackageOperation.None;
            args.Handled = true;
        };
        composer.Drop += async (_, args) =>
        {
            if (!CanEditTranscriptions || !args.DataView.Contains(StandardDataFormats.StorageItems)) return;
            args.Handled = true;
            var defer = args.GetDeferral();
            try { await StageTranscriptionFilesAsync(async () => await args.DataView.GetStorageItemsAsync(), version); }
            finally { defer.Complete(); }
        };

        var toolbar = new Grid();
        var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        var add = IconButton(L.Ref("AddAttachments"), Icon.Add, async (_, _) => await StageTranscriptionFilesAsync(async () =>
        {
            var dialog = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.MusicLibrary };
            WinRT.Interop.InitializeWithWindow.Initialize(dialog, WinRT.Interop.WindowNative.GetWindowHandle(this));
            foreach (var extension in TranscriptionAudioFiles.Extensions) dialog.FileTypeFilter.Add(extension);
            return (await dialog.PickMultipleFilesAsync()).Cast<IStorageItem>().ToArray();
        }, version));
        var settings = IconButton(L.Ref("TranscriptionSettings"), Icon.Settings);
        left.Children.Add(add);
        left.Children.Add(settings);
        toolbar.Children.Add(left);
        var right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 4 };
        var dictate = IconButton(L.Ref("Dictate"), Icon.Mic);
        dictate.Name = "TranscriptionDictate";
        var realtime = IconButton(L.Ref("TranscriptionRealtime"), Icon.Timer);
        var send = IconButton(L.Ref("SendMessage"), Icon.Send);
        send.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        var stop = IconButton(L.Ref("StopTranscription"), Icon.Stop);
        var muteIcon = FluentIconOf(Icon.Mic);
        var mute = new ToggleButton { Content = muteIcon, Width = 42, Height = 36, Padding = new(0) }
            .Localize(AutomationProperties.NameProperty, "MuteTranscriptionMicrophone")
            .Localize(ToolTipService.ToolTipProperty, "ToggleTranscriptionMicrophone");
        right.Children.Add(dictate);
        right.Children.Add(realtime);
        right.Children.Add(send);
        right.Children.Add(mute);
        right.Children.Add(stop);
        toolbar.Children.Add(right);
        panel.Children.Add(toolbar);

        var busy = new ProgressRing { Width = 22, Height = 22, HorizontalAlignment = HorizontalAlignment.Left }
            .Localize(AutomationProperties.NameProperty, "TranscribingAudio");
        panel.Children.Add(busy);
        var error = new InfoBar { IsClosable = true, Severity = InfoBarSeverity.Error };
        error.Closed += (_, args) => { if (args.Reason == InfoBarCloseReason.CloseButton) _transcriptionError = null; };
        panel.Children.Add(error);
        var preview = BodyText("");
        preview.IsTextSelectionEnabled = true;
        panel.Children.Add(preview);

        var completed = new StackPanel { Spacing = 10 };
        var search = new TextBox().Localize(TextBox.PlaceholderTextProperty, "Search6d7a3")
            .Localize(AutomationProperties.NameProperty, "SearchTranscriptions");
        var cards = new Grid { RowSpacing = 10, ColumnSpacing = 10 };
        completed.Children.Add(search);
        completed.Children.Add(cards);
        var tabs = SectionNavigation("").Localize(AutomationProperties.NameProperty, "Transcriptions");
        var streamingPreview = BodyText("");
        streamingPreview.IsTextSelectionEnabled = true;
        var completedTab = new NavigationViewItem { Tag = completed, Icon = FluentIconOf(Icon.Checkmark) }.Localize(ContentControl.ContentProperty, "CompletedTranscriptions");
        var realtimeTab = new NavigationViewItem { Tag = streamingPreview, Icon = FluentIconOf(Icon.Pulse), IsEnabled = false }
            .Localize(ContentControl.ContentProperty, "TranscriptionStreaming");
        tabs.MenuItems.Add(completedTab);
        tabs.MenuItems.Add(realtimeTab);
        settings.Click += async (_, _) => await ShowTranscriptionSettingsAsync(ReferenceEquals(tabs.SelectedItem, realtimeTab));
        panel.Children.Add(tabs);
        panel.Children.Add(SectionContent(tabs));
        Place(page, CenterColumn(new ScrollViewer { Content = panel, HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalContentAlignment = HorizontalAlignment.Stretch }, 940), 1);

        var columns = 1;
        completed.SizeChanged += (_, args) =>
        {
            var count = LibraryCardColumns(args.NewSize.Width);
            if (count != columns) { columns = count; ArrangeLibraryCards(cards, columns); }
        };
        search.TextChanged += (_, _) => RenderCards();
        send.Click += async (_, _) => await RunTranscriptionAsync(streaming => tabs.SelectedItem = streaming ? realtimeTab : completedTab);
        dictate.Click += async (_, _) => await ToggleTranscriptionDictationAsync(version, () => tabs.SelectedItem = completedTab);
        realtime.Click += async (_, _) => await RunRealtimeTranscriptionAsync(version, () => tabs.SelectedItem = realtimeTab);
        mute.Click += (_, _) =>
        {
            if (CurrentTranscriptionsPage(version) && _realtimeMicrophone is { } mic && _realtimeStop is { IsCancellationRequested: false })
                mic.IsMuted = mute.IsChecked == true;
            Update();
        };
        stop.Click += (_, _) => { (_realtimeStop ?? _transcriptionRun)?.Cancel(); Update(); };
        picker.Flyout = ChatPicker(L.Text("SearchTranscriptionModels"), () => TranscriptionModels, () => false,
            () => TranscriptionChoice() is { } choice ? [choice.Id] : [], (_, added, _) =>
            {
                if (added.FirstOrDefault() is { } id) SelectModel(id);
            }, ModelProviderType.Transcription);
        clear.Click += (_, _) => { picker.Flyout.Hide(); SelectModel(""); picker.Focus(FocusState.Programmatic); };

        _refreshTranscriptionPage = Update;
        _renderTranscriptionFiles = RenderFiles;
        _renderTranscriptions = RenderCards;
        RenderFiles();
        RenderCards();
        if (_transcriptionLibrary is null && _edition.Profile is { } profile)
        {
            _transcriptionLibrary = _centralContent is { } content && _contentLifetime is { } life
                ? new CentralTranscriptionLibrary(content, life.Token) : _state.TranscriptionLibrary(profile);
            _ = LoadTranscriptionsAsync(_transcriptionLibrary);
        }
        Update();
        return page;

        void SelectModel(string id)
        {
            if (!CanChangeConnection || !CanEditTranscriptions) return;
            _transcriptionError = null;
            _transcriptionSettings = _transcriptionSettings with { Model = id };
            SaveTranscriptionSettings();
            Update();
        }

        void Update()
        {
            var choice = TranscriptionChoice();
            RefreshModelFavorites(favorite, choice is null ? Array.Empty<CatalogItem>() : new[] { choice });
            var available = _edition.Gateway is not null;
            var running = _transcriptionRun is not null;
            var recording = _transcriptionDictationStop is not null && _transcriptionRun is { IsCancellationRequested: false };
            var supportsFile = choice is not null && _transcriptionSettings.Route.SupportsFile(choice);
            modelCaption.Text = choice is null ? L.Text("SelectTranscriptionModel") : ModelPickerPresentation.Label(choice);
            ToolTipService.SetToolTip(picker, choice?.SupportsRealtime() == true && !supportsFile
                ? modelCaption.Text : $"{modelCaption.Text}\n/{_transcriptionSettings.Route.Path()}");
            picker.IsEnabled = CanChangeConnection && CanEditTranscriptions && available && TranscriptionModels.Any();
            clear.IsEnabled = picker.IsEnabled;
            clear.Visibility = choice is null ? Visibility.Collapsed : Visibility.Visible;
            add.IsEnabled = CanEditTranscriptions;
            foreach (var button in removeButtons) button.IsEnabled = CanEditTranscriptions;
            settings.IsEnabled = CanEditTranscriptions && choice is not null &&
                (supportsFile && _transcriptionSettings.Route == TranscriptionRoute.ApiTranscriptions
                    || ProviderDirectory.Form(choice, "transcription", "/" + _transcriptionSettings.Route.Path()) is not null
                    || HasRealtimeTranscriptionSettings(choice));
            SetDictationButton(dictate, recording);
            dictate.IsEnabled = recording ? _transcriptionDictationStop?.IsCancellationRequested == false : CanRecordTranscription(choice);
            realtime.IsEnabled = CanStartRealtimeTranscription(choice);
            send.IsEnabled = CanChangeConnection && CanEditTranscriptions && available && supportsFile && !_loadingTranscriptions
                && _transcriptionLibrary is not null && _transcriptionFiles.Count > 0;
            send.Visibility = running ? Visibility.Collapsed : Visibility.Visible;
            stop.Visibility = running && !recording ? Visibility.Visible : Visibility.Collapsed;
            stop.IsEnabled = _transcriptionRun is { IsCancellationRequested: false }
                && (_realtimeStop is null || _realtimeStop is { IsCancellationRequested: false } && _realtimeMicrophone is not null);
            mute.Visibility = _realtimeStop is not null ? Visibility.Visible : Visibility.Collapsed;
            mute.IsEnabled = stop.IsEnabled && _realtimeMicrophone is not null;
            mute.IsChecked = _realtimeMicrophone?.IsMuted == true;
            muteIcon.Icon = mute.IsChecked == true ? Icon.MicOff : Icon.Mic;
            busy.IsActive = _realtimeStop is null && !recording && (running || _loadingTranscriptions);
            busy.Visibility = busy.IsActive ? Visibility.Visible : Visibility.Collapsed;
            error.Message = _transcriptionError ?? "";
            error.IsOpen = _transcriptionError is not null;
            preview.Text = _transcriptionPreview ?? "";
            preview.Visibility = preview.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            streamingPreview.Text = _streamingTranscriptionPreview ?? "";
            var hasPreview = !string.IsNullOrWhiteSpace(streamingPreview.Text);
            streamingPreview.Visibility = hasPreview ? Visibility.Visible : Visibility.Collapsed;
            var streamingAvailable = _realtimeStop is not null || _streamingTranscriptionUpload || hasPreview;
            if (!streamingAvailable && ReferenceEquals(tabs.SelectedItem, realtimeTab)) tabs.SelectedItem = completedTab;
            realtimeTab.IsEnabled = streamingAvailable;
        }

        void RenderFiles()
        {
            files.Children.Clear();
            removeButtons.Clear();
            hint.Visibility = _transcriptionFiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            files.Visibility = _transcriptionFiles.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            foreach (var file in _transcriptionFiles)
            {
                var item = new Grid { ColumnSpacing = 6 };
                item.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
                item.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                var label = new TextBlock { Text = file.Name, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
                ToolTipService.SetToolTip(label, file.Name);
                var remove = IconButton(L.Ref("RemoveTranscriptionFile", file.Name), Icon.Dismiss, (_, _) =>
                {
                    if (!CanEditTranscriptions) return;
                    _transcriptionFiles.Remove(file);
                    _transcriptionError = null;
                    RenderFiles();
                });
                Grid.SetColumn(remove, 1);
                removeButtons.Add(remove);
                item.Children.Add(label);
                item.Children.Add(remove);
                files.Children.Add(item);
            }
            Update();
        }

        void RenderCards()
        {
            cards.Children.Clear();
            var query = search.Text.Trim();
            search.Visibility = _transcriptions.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            foreach (var entry in _transcriptions.OrderByDescending(item => item.Timestamp))
                if (query.Length == 0 || entry.Transcript.Text.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                    || entry.Model.Contains(query, StringComparison.OrdinalIgnoreCase) || entry.SourceName.Contains(query, StringComparison.CurrentCultureIgnoreCase))
                    cards.Children.Add(BuildTranscriptionCard(entry, version));
            ArrangeLibraryCards(cards, columns);
        }
    }

    private static int LibraryCardColumns(double width) => width >= 620 ? 2 : 1;

    private static void ArrangeLibraryCards(Grid cards, int columns)
    {
        cards.ColumnDefinitions.Clear();
        cards.RowDefinitions.Clear();
        for (var i = 0; i < columns; i++) cards.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        for (var i = 0; i < cards.Children.Count; i++)
        {
            if (i % columns == 0) cards.RowDefinitions.Add(new() { Height = GridLength.Auto });
            if (cards.Children[i] is not FrameworkElement card) continue;
            Grid.SetRow(card, i / columns);
            Grid.SetColumn(card, i % columns);
        }
    }

    private async Task LoadTranscriptionsAsync(ITranscriptionLibrary library)
    {
        _loadingTranscriptions = true;
        bool Current() => !_closed && ReferenceEquals(_transcriptionLibrary, library);
        try
        {
            var entries = await Task.Run(() => library.ListAsync(_lifetime.Token), _lifetime.Token);
            if (Current()) _transcriptions.AddRange(entries);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { if (Current()) _transcriptionError = error is ContentStorageFailure ? error.Message : L.Text("LoadTranscriptionsFailed"); }
        catch (OperationCanceledException) { }
        finally
        {
            if (Current()) { _loadingTranscriptions = false; _renderTranscriptions?.Invoke(); _refreshTranscriptionPage?.Invoke(); }
        }
    }

    private async Task StageTranscriptionFilesAsync(Func<Task<IReadOnlyList<IStorageItem>>> pick, int version)
    {
        if (!CurrentTranscriptionsPage(version) || !CanEditTranscriptions) return;
        _pickingTranscriptionFiles = true;
        _refreshTranscriptionPage?.Invoke();
        try
        {
            var items = await pick();
            if (!CurrentTranscriptionsPage(version) || _connecting || items.Count == 0) return;
            _transcriptionError = null;
            foreach (var item in items)
            {
                if (item is not StorageFile file || TranscriptionAudioFiles.MediaType(file.Name, file.ContentType) is null)
                    _transcriptionError = L.Text("ChooseAnAudioFile");
                else
                {
                    var size = (await file.GetBasicPropertiesAsync()).Size;
                    if (!CurrentTranscriptionsPage(version) || _connecting) return;
                    if (size == 0) _transcriptionError = L.Text("ChooseAnAudioFile");
                    else if (_transcriptionSettings.Split.Enabled && size > TranscriptionSplitPreferences.MaxInputBytes)
                        _transcriptionError = L.Text("SplitTranscriptionFileTooLarge");
                    else if (!_transcriptionSettings.Split.Enabled && size > (ulong)_transcriptionSettings.Route.UploadLimit())
                        _transcriptionError = L.Text("TranscriptionFileTooLarge");
                    else if (!_transcriptionFiles.Any(current => current.IsEqual(file))) _transcriptionFiles.Add(file);
                }
            }
        }
        catch (Exception) { if (CurrentTranscriptionsPage(version)) _transcriptionError = L.Text("OpenTranscriptionFilesFailed"); }
        finally
        {
            if (CurrentTranscriptionsPage(version)) { _pickingTranscriptionFiles = false; _renderTranscriptionFiles?.Invoke(); }
        }
    }

    private bool CanRecordTranscription(CatalogItem? model) => CanChangeConnection && CanEditTranscriptions && _composerDictation is null
        && _edition.Gateway is not null && _transcriptionLibrary is not null && !_loadingTranscriptions
        && Dictation.CanRecordFile(_transcriptionSettings.Route, model);

    private async Task ToggleTranscriptionDictationAsync(int version, Action showCompleted)
    {
        if (!CurrentTranscriptionsPage(version)) return;
        if (_transcriptionDictationStop is { } recording) { recording.Cancel(); _refreshTranscriptionPage?.Invoke(); return; }
        if (TranscriptionChoice() is not { } model || !CanRecordTranscription(model)
            || _edition.Gateway is not { } gateway || _transcriptionLibrary is not { } library) return;

        var settings = _transcriptionSettings with { Route = Dictation.RecordingRoute(_transcriptionSettings.Route) };
        using var run = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        using var stop = new CancellationTokenSource();
        _transcriptionRun = run;
        _transcriptionDictationStop = stop;
        _transcriptionError = _transcriptionPreview = null;
        _refreshTranscriptionPage?.Invoke();
        try
        {
            var audio = await MicrophoneRecording.RecordAsync(_createDictationMicrophone(), settings.Route.UploadLimit(), stop.Token, run.Token);
            if (!Current() || audio.IsEmpty) return;
            _transcriptionDictationStop = null;
            _refreshTranscriptionPage?.Invoke();
            var transcript = await Task.Run(() => gateway.TranscribeAsync(model, MicrophoneRecording.FileName, audio, settings, run.Token,
                contentType: MicrophoneRecording.MediaType), run.Token);
            if (!Current() || string.IsNullOrWhiteSpace(transcript.Text)) return;
            var entry = new CompletedTranscription(Guid.NewGuid(), model.Id, L.Text("MicrophoneTranscription"), DateTimeOffset.UtcNow, transcript);
            try { await Task.Run(() => library.SaveAsync(entry, run.Token), run.Token); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { if (Current()) _transcriptionError = error is ContentStorageFailure ? error.Message : L.Text("SaveTranscriptionFailed"); }
            if (_closed || !ReferenceEquals(library, _transcriptionLibrary)) return;
            _transcriptions.Add(entry);
            _renderTranscriptions?.Invoke();
            if (Current()) showCompleted();
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested) { }
        catch (Exception error) when (IsDictationFailure(error))
        {
            if (Current()) _transcriptionError = error is ClientFailure ? error.Message : L.Text("MicrophoneTranscriptionFailed");
        }
        finally
        {
            _transcriptionDictationStop = _transcriptionRun = null;
            RefreshDictationControls();
        }

        bool Current() => CurrentTranscriptionsPage(version) && !run.IsCancellationRequested && ReferenceEquals(library, _transcriptionLibrary)
            && ReferenceEquals(gateway, _edition.Gateway);
    }

    private async Task RunTranscriptionAsync(Action<bool> selectResults)
    {
        if (!CanEditTranscriptions || !CanChangeConnection || _loadingTranscriptions || _transcriptionLibrary is not { } library
            || _edition.Gateway is not { } gateway || TranscriptionChoice() is not { } model || _transcriptionFiles.Count == 0
            || !_transcriptionSettings.Route.SupportsFile(model)) return;
        var settings = _transcriptionSettings;
        var version = _transcriptionsPageVersion;
        using var run = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _transcriptionRun = run;
        var streaming = _streamingTranscriptionUpload = settings.Route == TranscriptionRoute.ApiStream;
        _transcriptionError = _transcriptionPreview = null;
        if (streaming) _streamingTranscriptionPreview = null;
        _refreshTranscriptionPage?.Invoke();
        selectResults(streaming);
        try
        {
            foreach (var file in _transcriptionFiles.ToArray())
            {
                run.Token.ThrowIfCancellationRequested();
                _transcriptionPreview = null;
                if (streaming) _streamingTranscriptionPreview = null;
                _refreshTranscriptionPage?.Invoke();
                try
                {
                    var preview = new Progress<string>(text =>
                    {
                        if (!CurrentTranscriptionsPage(version) || run.IsCancellationRequested || !_transcriptionFiles.Contains(file)) return;
                        if (streaming) _streamingTranscriptionPreview = text;
                        else _transcriptionPreview = text;
                        _refreshTranscriptionPage?.Invoke();
                    });
                    var transcript = await Task.Run(() => TranscribeFileAsync(file, model, settings, gateway, preview, run.Token), run.Token);
                    run.Token.ThrowIfCancellationRequested();
                    if (!CurrentTranscriptionsPage(version)) return;
                    if (streaming) _streamingTranscriptionPreview = transcript.Text;
                    var entry = new CompletedTranscription(Guid.NewGuid(), model.Id, file.Name, DateTimeOffset.UtcNow, transcript);
                    try { await Task.Run(() => library.SaveAsync(entry, run.Token), run.Token); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    { if (CurrentTranscriptionsPage(version)) _transcriptionError = error is ContentStorageFailure ? error.Message : L.Text("SaveTranscriptionFailed"); }
                    if (!ReferenceEquals(library, _transcriptionLibrary) || _closed) return;
                    _transcriptions.Add(entry);
                    _transcriptionFiles.Remove(file);
                    _transcriptionPreview = null;
                    _renderTranscriptionFiles?.Invoke();
                    _renderTranscriptions?.Invoke();
                }
                catch (ClientFailure error) { Report(file, error.Message); }
                catch (SplitAudioTooLongException) { Report(file, L.Text("SplitTranscriptionAudioTooLong")); }
                catch (InvalidDataException) { Report(file, L.Text("SplitTranscriptionFormatUnsupported")); }
                catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or HttpRequestException or System.Runtime.InteropServices.COMException)
                { Report(file, L.Text("TranscriptionFailed")); }
            }
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested) { }
        finally
        {
            _transcriptionRun = null;
            _streamingTranscriptionUpload = false;
            _transcriptionPreview = null;
            RefreshDictationControls();
        }

        void Report(StorageFile file, string message)
        {
            if (CurrentTranscriptionsPage(version)) _transcriptionError = $"{file.Name}: {message}";
        }
    }

    private static async Task<Transcript> TranscribeFileAsync(StorageFile file, CatalogItem model, TranscriptionSettings settings,
        StreaikApi gateway, IProgress<string> preview, CancellationToken token)
    {
        var split = settings.Split;
        var chunkLimit = split.ChunkLimit(settings.Route);
        FileStream decoded;
        await using (var source = await file.OpenStreamForReadAsync())
        {
            token.ThrowIfCancellationRequested();
            if (source.Length == 0) throw new ClientFailure(L.Text("ChooseAnAudioFile"));
            if (split.Enabled && source.Length > TranscriptionSplitPreferences.MaxInputBytes)
                throw new ClientFailure(L.Text("SplitTranscriptionFileTooLarge"));
            if (!split.Enabled || source.Length <= chunkLimit)
            {
                if (source.Length > settings.Route.UploadLimit()) throw new ClientFailure(L.Text("TranscriptionFileTooLarge"));
                var bytes = new byte[(int)source.Length];
                await source.ReadExactlyAsync(bytes, token);
                return await gateway.TranscribeAsync(model, file.Name, bytes, settings, token, preview, file.ContentType);
            }
            try { decoded = await WindowsTranscriptionAudio.DecodeAsync(source, token); }
            catch (System.Runtime.InteropServices.COMException error) { throw new InvalidDataException("Audio decoding failed.", error); }
        }

        await using (decoded)
            return await TranscriptionChunks.TranscribeAsync(decoded, chunkLimit, split.OverlapSeconds,
                (part, progress, cancel) => gateway.TranscribeAsync(model, "chunk.wav", part, settings, cancel, progress, "audio/wav"), token, preview);
    }
}

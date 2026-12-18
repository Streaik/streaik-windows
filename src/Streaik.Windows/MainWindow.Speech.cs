using System.Text;
using System.Text.Json;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI.Core;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private const double SpeechCardHeight = 126;
    private static readonly string[] SpeechTextExtensions = [".txt", ".md", ".markdown", ".csv", ".tsv", ".json", ".jsonl", ".xml", ".yaml", ".yml", ".srt", ".vtt", ".ssml"];
    private SpeechSettings _speechSettings = new();
    private List<string>? _speechSelection;
    private string _speechDraft = "";
    private string? _speechStatus, _speechError, _speechLibraryError;
    private IReadOnlyList<string> _speechWarnings = [];
    private ISpeechLibrary? _speechLibrary;
    private readonly List<SpeechClip> _speechClips = [];
    private (Guid Id, byte[] Bytes)? _unsavedSpeech;
    private CancellationTokenSource? _speechRun;
    private bool _loadingSpeech, _importingSpeech;
    private int _speechPageVersion;
    private Action? _refreshSpeechPage, _renderSpeechClips, _closeSpeechPlayback;
    private SpeechLivePreview? _speechPreview;
    private MediaPlayerElement? _speechLiveElement;

    private IEnumerable<CatalogItem> SpeechModels => _models.Where(model => model.Type is "speech" or "text-to-speech"
        && ChatDecisions.QualifiedProvider(model.Id) is not null);
    private CatalogItem[] SpeechChoices()
    {
        var multiple = SelectorFor(AppAgentRole.SelectModel) is not null;
        if (_speechSelection is { } selection) return PickedItems(SpeechModels, selection, multiple);
        var defaults = ResolveAppAgent(AppAgentRole.Speech)?.Definition.ConfiguredModels
            .Where(model => model.Type != "decision").Select(model => model.Id).Distinct(StringComparer.Ordinal).ToArray() ?? [];
        var choices = PickedItems(SpeechModels, defaults, multiple);
        return choices.Length > 0 ? choices : SpeechModels.FirstOrDefault() is { } first ? [first] : [];
    }

    private static SpeechRoute SharedSpeechRoute(SpeechRoute route, IEnumerable<CatalogItem> models) =>
        models.Select(model => route.Resolve(model)).Distinct().Take(2).ToArray() is [var resolved] ? resolved : route;

    private static string SpeechRouteLabel(SpeechRoute route) => route switch
    {
        SpeechRoute.Automatic => L.Text("Automatic"), SpeechRoute.WebSocket => L.Text("DirectWebSocket"), _ => "/" + route.Path()
    };

    private bool CurrentSpeechPage(int version) => !_closed && _page == "speech" && _speechPageVersion == version;
    private bool CanEditSpeech => !_closed && _page == "speech" && !_connecting && _speechRun is null && !_importingSpeech && !ComposerDictating("speech");

    private void ResetSpeechForProfile()
    {
        _speechSettings = new();
        _speechSelection = null;
        _speechDraft = "";
        _speechLibrary = null;
        _speechClips.Clear();
        _unsavedSpeech = null;
        _speechWarnings = [];
        _speechError = _speechStatus = _speechLibraryError = null;
        _loadingSpeech = false;
        if (_edition.Profile is not { } profile) return;
        try { _speechSettings = _state.ReadSpeechSettings(profile); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { _speechError = "Windows could not read your speech settings."; }
    }

    private void SaveSpeechSettings()
    {
        if (_edition.Profile is not { } profile) return;
        try { _state.SaveSpeechSettings(profile, _speechSettings); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { _speechError = "Windows could not save your speech settings. They apply for this session."; }
    }

    private void SelectSpeechRoute(SpeechRoute route)
    {
        if (!CanEditSpeech || !CanChangeConnection || _edition.Gateway is null || _speechSettings.Route == route) return;
        _speechError = _speechStatus = null;
        _speechSettings = _speechSettings with { Route = route };
        SaveSpeechSettings();
        _refreshSpeechPage?.Invoke();
    }

    private void LeaveSpeechPage()
    {
        _speechPageVersion++;
        _speechRun?.Cancel();
        _importingSpeech = false;
        _speechStatus = null;
        _refreshSpeechPage = _renderSpeechClips = null;
        CloseSpeechPlayback();
        _speechLiveElement = null;
    }

    private Grid BuildSpeechPage(TextBlock heading)
    {
        var page = new Grid();
        page.RowDefinitions.Add(new() { Height = GridLength.Auto });
        page.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        var version = _speechPageVersion;
        var modelCaption = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis };
        var picker = new DropDownButton { MaxWidth = 310, Content = modelCaption };
        picker.Localize(AutomationProperties.NameProperty, "SelectSpeechModel");
        var favorite = BuildSelectionFavoriteButton();
        var clear = IconButton(L.Ref("ClearSpeechModelSelection"), Icon.Dismiss);
        clear.VerticalAlignment = VerticalAlignment.Center;
        var pickerBar = FavoritePickerRow(picker, favorite, clear);
        pickerBar.Margin = new(12, 8, 12, 8);
        Place(page, pickerBar, 0);

        var panel = new StackPanel { Padding = new(22, 16, 22, 20), Spacing = 12 };
        panel.Children.Add(heading);
        var prompt = new TextBox {  Text = _speechDraft, AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap, MinHeight = 70, MaxHeight = 170, AllowDrop = true }.Localize(TextBox.PlaceholderTextProperty, "EnterTextToGenerateSpeech");
        prompt.Localize(AutomationProperties.NameProperty, "SpeechText");
        prompt.Localize(AutomationProperties.HelpTextProperty, "EnterGeneratesSpeechShiftEnterStartsANewLine");
        panel.Children.Add(prompt);
        var composing = false;
        prompt.TextCompositionStarted += (_, _) => composing = true;
        prompt.TextCompositionEnded += (_, _) => composing = false;
        prompt.LostFocus += (_, _) => composing = false;
        prompt.DragOver += (_, args) =>
        {
            if (!CanEditSpeech || !args.DataView.Contains(StandardDataFormats.StorageItems)) return;
            args.AcceptedOperation = DataPackageOperation.Copy;
            args.Handled = true;
        };
        prompt.Drop += async (_, args) =>
        {
            if (!CanEditSpeech || !args.DataView.Contains(StandardDataFormats.StorageItems)) return;
            args.Handled = true;
            var drop = args.GetDeferral();
            try { await ImportSpeechTextAsync(async () => await args.DataView.GetStorageItemsAsync(), prompt, version); }
            finally { drop.Complete(); }
        };

        var toolbar = new Grid();
        var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        var attach = IconButton(L.Ref("ImportTextFiles"), Icon.Attach, async (_, _) => await ImportSpeechTextAsync(async () =>
        {
            var files = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            WinRT.Interop.InitializeWithWindow.Initialize(files, WinRT.Interop.WindowNative.GetWindowHandle(this));
            foreach (var extension in SpeechTextExtensions) files.FileTypeFilter.Add(extension);
            return (await files.PickMultipleFilesAsync()).Cast<IStorageItem>().ToArray();
        }, prompt, version));
        var settings = IconButton(L.Ref("SpeechSettings"), Icon.Settings, async (_, _) => await ShowSpeechSettingsAsync());
        left.Children.Add(attach);
        left.Children.Add(settings);
        toolbar.Children.Add(left);
        var right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 4 };
        var dictate = BuildComposerDictation("speech", prompt, () => CanEditSpeech && CanChangeConnection,
            text => { _speechDraft = text; _speechError = _speechStatus = null; }, error => _speechError = error.ToString());
        right.Children.Add(dictate);
        var send = IconButton(L.Ref("GenerateSpeech"), Icon.Send, async (_, _) => await GenerateSpeechAsync());
        send.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        var stop = IconButton(L.Ref("StopSpeechGeneration"), Icon.Stop);
        right.Children.Add(send);
        right.Children.Add(stop);
        toolbar.Children.Add(right);
        panel.Children.Add(toolbar);
        prompt.PreviewKeyDown += async (_, args) =>
        {
            if (args.Key != VirtualKey.Enter || composing || InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down)) return;
            args.Handled = true;
            if (send.IsEnabled) await GenerateSpeechAsync();
        };

        var error = new InfoBar { IsClosable = false, Severity = InfoBarSeverity.Error };
        var warnings = new InfoBar { IsClosable = false, Severity = InfoBarSeverity.Warning };
        panel.Children.Add(error);
        panel.Children.Add(warnings);
        var status = Caption("");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        panel.Children.Add(status);
        var live = SpeechPlayer();
        live.Localize(AutomationProperties.NameProperty, "LiveSpeechPlayback");
        _speechLiveElement = live;
        panel.Children.Add(live);
        var libraryNotice = new InfoBar { IsClosable = false, Severity = InfoBarSeverity.Warning };
        panel.Children.Add(libraryNotice);
        var libraryStatus = Caption("").Localize(TextBlock.TextProperty, "LoadingSpeech");
        AutomationProperties.SetLiveSetting(libraryStatus, AutomationLiveSetting.Polite);
        panel.Children.Add(libraryStatus);
        var search = new TextBox().Localize(TextBox.PlaceholderTextProperty, "Search6d7a3")
            .Localize(AutomationProperties.NameProperty, "SearchSpeech");
        panel.Children.Add(search);
        var noMatches = Caption("").Localize(TextBlock.TextProperty, "NoMatchingSpeech");
        AutomationProperties.SetLiveSetting(noMatches, AutomationLiveSetting.Polite);
        panel.Children.Add(noMatches);
        var pending = SpeechCard(VideoTile.Shimmer(SpeechCardHeight - 26));
        var clips = new Grid { RowSpacing = 10, ColumnSpacing = 10 };
        var columns = 1;
        var hasPending = false;
        clips.SizeChanged += (_, args) =>
        {
            var count = LibraryCardColumns(args.NewSize.Width);
            if (count != columns) { columns = count; ArrangeLibraryCards(clips, columns); }
        };
        panel.Children.Add(clips);
        Place(page, CenterColumn(new ScrollViewer { Content = panel, HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalContentAlignment = HorizontalAlignment.Stretch }, 940), 1);

        // Update captures the controls above, so register its handlers after initialization.
        prompt.TextChanged += (_, _) =>
        {
            if (!CanEditSpeech || prompt.Text == _speechDraft) return;
            _speechDraft = prompt.Text;
            _speechError = _speechStatus = null;
            Update();
        };
        stop.Click += (_, _) => { _speechRun?.Cancel(); CloseSpeechPreview(); Update(); };

        picker.Flyout = ChatPicker(L.Text("SearchSpeechModels"), () => SpeechModels, () => SelectorFor(AppAgentRole.SelectModel) is not null,
            () => SpeechChoices().Select(item => item.Id).ToArray(), (removed, added, multiple) =>
            {
                if (!CanChangeConnection || !CanEditSpeech) return;
                var previous = SpeechChoices().Select(item => item.Id).ToArray();
                _speechSelection ??= [];
                ChangeCandidates(_speechSelection, previous, removed, added, multiple);
                _speechError = _speechStatus = null;
                Update();
            }, ModelProviderType.Speech);
        clear.Click += (_, _) => ClearSelection();
        _refreshSpeechPage = Update;
        _renderSpeechClips = RenderClips;
        search.TextChanged += (_, _) => RenderClips();
        RenderClips();
        if (_speechLibrary is null && _edition.Profile is { } profile)
        {
            _speechLibrary = _centralContent is { } content && _contentMedia is { } cache && _contentLifetime is { } life
                ? new CentralSpeechLibrary(content, cache, life.Token) : _state.SpeechLibrary(profile);
            _ = LoadSpeechLibraryAsync(_speechLibrary);
        }
        Update();
        return page;

        void ClearSelection()
        {
            if (!CanEditSpeech || !CanChangeConnection) return;
            picker.Flyout.Hide();
            _speechSelection = [];
            _speechError = _speechStatus = null;
            picker.Focus(FocusState.Programmatic);
            Update();
        }

        void RenderClips()
        {
            search.Visibility = _speechClips.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (_speechClips.Count == 0 && search.Text.Length > 0) { search.Text = ""; return; }
            var term = search.Text.Trim();
            var results = _speechClips.Where(clip => term.Length == 0 || clip.DisplayText.Contains(term, StringComparison.CurrentCultureIgnoreCase))
                .OrderByDescending(clip => clip.Timestamp).ToArray();
            clips.Children.Clear();
            if (hasPending) clips.Children.Add(pending);
            foreach (var clip in results) clips.Children.Add(BuildSpeechCard(clip, version));
            noMatches.Visibility = _speechClips.Count > 0 && results.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            Update();
            ArrangeLibraryCards(clips, columns);
        }

        void Update()
        {
            var choices = SpeechChoices();
            RefreshModelFavorites(favorite, choices);
            var busy = _speechRun is not null;
            var available = !_connecting && _edition.Gateway is not null;
            modelCaption.Text = ModelPickerCaption(choices, L.Text("SelectSpeechModel"), ModelProviderType.Speech, SpeechModels);
            AutomationProperties.SetHelpText(picker, modelCaption.Text);
            ToolTipService.SetToolTip(picker, $"{modelCaption.Text}\n{SpeechRouteLabel(SharedSpeechRoute(_speechSettings.Route, choices))}");
            picker.IsEnabled = CanChangeConnection && CanEditSpeech && available && SpeechModels.Any();
            clear.IsEnabled = picker.IsEnabled;
            clear.Visibility = choices.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            prompt.IsReadOnly = !CanEditSpeech;
            if (!ComposerDictating(prompt) && prompt.Text != _speechDraft) prompt.Text = _speechDraft;
            UpdateComposerDictation(dictate, prompt, CanEditSpeech && CanChangeConnection);
            attach.IsEnabled = settings.IsEnabled = CanEditSpeech;
            send.IsEnabled = CanChangeConnection && CanEditSpeech && available && choices.Length > 0
                && _speechLibrary is not null && !_loadingSpeech && !string.IsNullOrWhiteSpace(_speechDraft);
            send.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
            stop.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            stop.IsEnabled = _speechRun is { IsCancellationRequested: false };
            AutomationProperties.SetHelpText(stop, busy ? L.Text("GeneratingSpeech") : "");
            if (busy != hasPending)
            {
                hasPending = busy;
                if (busy) clips.Children.Insert(0, pending);
                else clips.Children.Remove(pending);
                ArrangeLibraryCards(clips, columns);
            }
            error.Message = _speechError ?? "";
            error.IsOpen = _speechError is not null;
            warnings.Message = string.Join('\n', _speechWarnings);
            warnings.IsOpen = _speechWarnings.Count > 0;
            status.Text = _connecting ? L.Text("LoadingSpeechModels") : !available ? L.Text("ConnectToTheGatewayToGenerateSpeech")
                : !SpeechModels.Any() ? L.Text("NoSpeechModelsAreAvailableOnThisGateway") : _importingSpeech ? L.Text("ImportingText") : _speechStatus ?? "";
            status.Visibility = status.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            libraryNotice.Message = _speechLibraryError ?? "";
            libraryNotice.IsOpen = _speechLibraryError is not null;
            libraryStatus.Visibility = _loadingSpeech ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private async Task LoadSpeechLibraryAsync(ISpeechLibrary library)
    {
        _loadingSpeech = true;
        bool Current() => !_closed && ReferenceEquals(_speechLibrary, library);
        try
        {
            var clips = await Task.Run(() => library.ListAsync(_lifetime.Token), _lifetime.Token);
            if (Current()) _speechClips.AddRange(clips);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { if (Current()) _speechLibraryError = error is ContentStorageFailure ? error.Message : "Windows could not load your saved speech."; }
        catch (OperationCanceledException) { }
        finally
        {
            if (Current()) { _loadingSpeech = false; _renderSpeechClips?.Invoke(); }
        }
    }

    private async Task GenerateSpeechAsync()
    {
        if (!CanChangeConnection || !CanEditSpeech || _loadingSpeech || _speechLibrary is not { } library || _edition.Gateway is not { } gateway) return;
        var models = SpeechChoices();
        var text = _speechDraft.Trim();
        if (models.Length == 0 || text.Length == 0) return;

        var version = _speechPageVersion;
        var settings = _speechSettings;
        var endpoint = _preferences.DecisionEndpoint;
        var selector = models.Length > 1 ? SelectorFor(AppAgentRole.SelectModel) : null;
        using var run = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _speechRun = run;
        _speechError = null;
        _speechWarnings = [];
        _speechStatus = null;
        CloseSpeechPlayback();
        RefreshSpeechRun();
        SpeechLivePreview? live = null;
        var completed = false;
        try
        {
            var model = models[0];
            if (selector is not null)
            {
                var options = settings.Route == SpeechRoute.AudioSpeech ? settings.Native : settings.Vercel;
                var route = SharedSpeechRoute(settings.Route, models) switch
                {
                    SpeechRoute.Automatic => null, SpeechRoute.WebSocket => "websocket", var http => "/" + http.Path()
                };
                var decision = await Task.Run(() =>
                {
                    if (Encoding.UTF8.GetByteCount(text) > SpeechRoutes.MaxTextBytes) throw new ClientFailure("Speech text must be 10 MB or less.");
                    return new DecisionRequest(endpoint, selector.Model, selector.Instructions, models.Select(ChatDecisions.ModelOption).ToArray(),
                        JsonSerializer.Serialize(new { text, route, options.Voice, options.Instructions,
                            options.Language, options.OutputFormat, options.Speed }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
                }, run.Token);
                var answer = await gateway.DecideAsync(decision, run.Token);
                model = models.First(item => item.Id == answer.Choice);
            }
            run.Token.ThrowIfCancellationRequested();
            if (settings.Route.Resolve(model) != SpeechRoute.ApiSpeech && _speechLiveElement is { } element && _closeSpeechPlayback is null)
                _speechPreview = live = new SpeechLivePreview(element);
            Action<SpeechChunk>? onAudio = live is null ? null : live.Append;
            var audio = await Task.Run(() => gateway.GenerateSpeechAsync(model, text, settings, run.Token, onAudio), run.Token);
            run.Token.ThrowIfCancellationRequested();
            live?.Complete();
            var clip = await Task.Run(() =>
            {
                var transcript = GoogleSpeechTranscript.Parse(text);
                var created = SpeechClip.Create(transcript?.FirstTurn ?? text, model.Id, audio);
                return transcript?.SpokenText is { Length: > 0 } spoken && spoken != created.DisplayText ? created with { Text = spoken } : created;
            }, run.Token);
            string? saveError = null;
            try { await Task.Run(() => library.SaveAsync(clip, audio.Bytes, run.Token), run.Token); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                saveError = error is ContentStorageFailure ? error.Message + " Use Save a copy to keep this clip."
                    : "Windows could not save this clip to My speech. Use Save a copy to keep it.";
                if (CurrentSpeechPage(version))
                {
                    if (_unsavedSpeech is { } old) _speechClips.RemoveAll(item => item.Id == old.Id);
                    _unsavedSpeech = (clip.Id, audio.Bytes);
                }
            }
            if (ReferenceEquals(library, _speechLibrary) && (saveError is null || CurrentSpeechPage(version))) _speechClips.Add(clip);
            if (CurrentSpeechPage(version))
            {
                _speechError = saveError;
                _speechWarnings = audio.Warnings;
                _speechDraft = "";
                _speechStatus = null;
            }
            completed = true;
            _renderSpeechClips?.Invoke();
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested)
        { if (CurrentSpeechPage(version)) _speechStatus = "Speech generation stopped."; }
        catch (Exception error)
        { if (CurrentSpeechPage(version)) { _speechStatus = null; _speechError = Problem(error); } }
        finally
        {
            if (live is not null && (!completed || run.IsCancellationRequested || !CurrentSpeechPage(version)))
            { live.Dispose(); if (ReferenceEquals(_speechPreview, live)) _speechPreview = null; }
            _speechRun = null;
            if (!_closed) RefreshSpeechRun();
        }
    }

    private void RefreshSpeechRun()
    {
        _refreshImagePage?.Invoke();
        _refreshVideoPage?.Invoke();
        RefreshChatControls();
        _refreshSettingsConnectionActions?.Invoke();
    }

    private async Task ImportSpeechTextAsync(Func<Task<IReadOnlyList<IStorageItem>>> choose, TextBox prompt, int version)
    {
        if (!CanEditSpeech) return;
        _importingSpeech = true;
        _refreshSpeechPage?.Invoke();
        try
        {
            var items = await choose();
            if (!CurrentSpeechPage(version) || items.Count == 0) return;
            if (items.Count > 10) throw new ClientFailure("Choose up to 10 text files totaling no more than 10 MB.");
            var parts = new List<string>();
            var skipped = false;
            long size = 0;
            foreach (var item in items)
            {
                if (!CurrentSpeechPage(version)) return;
                if (item is not StorageFile file || !SpeechTextExtensions.Contains(file.FileType, StringComparer.OrdinalIgnoreCase)) { skipped = true; continue; }
                using var source = await file.OpenStreamForReadAsync();
                size += source.Length;
                if (size > SpeechRoutes.MaxTextBytes) throw new ClientFailure("Choose up to 10 text files totaling no more than 10 MB.");
                var bytes = new byte[(int)source.Length];
                await source.ReadExactlyAsync(bytes, _lifetime.Token);
                try
                {
                    var offset = 0;
                    Encoding encoding = new UTF8Encoding(false, true);
                    if (bytes.AsSpan().StartsWith(new byte[] { 0xff, 0xfe })) { encoding = new UnicodeEncoding(false, false, true); offset = 2; }
                    else if (bytes.AsSpan().StartsWith(new byte[] { 0xfe, 0xff })) { encoding = new UnicodeEncoding(true, false, true); offset = 2; }
                    else if (bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) offset = 3;
                    var text = encoding.GetString(bytes, offset, bytes.Length - offset).Trim();
                    if (text.Length == 0 || text.Contains('\0')) skipped = true;
                    else parts.Add(text);
                }
                catch (DecoderFallbackException) { skipped = true; }
            }
            if (!CurrentSpeechPage(version)) return;
            if (parts.Count > 0)
            {
                var structured = parts.Any(part => GoogleSpeechTranscript.Parse(part) is not null);
                if (structured && items.Count > 1) throw new ClientFailure("Import one Google speaker transcript at a time.");
                var next = structured || GoogleSpeechTranscript.Parse(_speechDraft) is not null ? string.Join("\n\n", parts)
                    : string.Join("\n\n", new[] { _speechDraft.TrimEnd() }.Concat(parts).Where(part => part.Length > 0));
                if (Encoding.UTF8.GetByteCount(next) > SpeechRoutes.MaxTextBytes) throw new ClientFailure("Imported text and your draft must total 10 MB or less.");
                _speechDraft = next;
            }
            _speechError = skipped ? "Some files could not be imported as text." : null;
            _speechStatus = null;
        }
        catch (Exception error) { if (CurrentSpeechPage(version)) _speechError = Problem(error); }
        finally
        {
            if (CurrentSpeechPage(version)) { _importingSpeech = false; _refreshSpeechPage?.Invoke(); prompt.Focus(FocusState.Programmatic); }
        }
    }

    private static Border SpeechCard(UIElement body)
    {
        var card = TranscriptionCard(body);
        card.MinHeight = SpeechCardHeight;
        return card;
    }
}

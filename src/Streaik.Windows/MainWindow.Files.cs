using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Streaik.Client;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private Action? _leaveFilesPage;
    private Action<bool>? _refreshFilesPage;
    private static readonly (string Key, string LabelKey)[] FileSourceTabs =
        [("all", "All"), ("input", "Input"), ("output", "Output"), ("memory", "Memory")];

    private FrameworkElement BuildFilesPage(TextBlock heading)
    {
        var profile = _edition.Profile;
        var library = profile is not null ? _state.Documents(profile) : null;
        var lifetime = new CancellationTokenSource();
        var token = lifetime.Token;
        IReadOnlyList<LibraryDocument> uploads = [], conversationFiles = [];
        IReadOnlyList<string>? memoryPaths = null;
        var loading = library is not null;
        var busy = false;
        var writing = false;
        var historyVersion = 0;
        var folderVersion = 0;
        var memoryVersion = 0;
        string? historyIssue = null, folderIssue = null, memoryIssue = null, actionIssue = null;

        var page = new Grid { Padding = new(20, 16, 20, 12), RowSpacing = 12 };
        for (var i = 0; i < 4; i++) page.RowDefinitions.Add(new() { Height = GridLength.Auto });
        page.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        var header = new Grid { ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        heading.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(heading);
        var folder = IconButton("", Icon.FolderOpen);
        var add = IconButton(L.Ref("AddFiles"), Icon.Add);
        add.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        Grid.SetColumn(folder, 1);
        Grid.SetColumn(add, 2);
        header.Children.Add(folder);
        header.Children.Add(add);

        var search = new TextBox().Localize(TextBox.PlaceholderTextProperty, "SearchFiles").Localize(AutomationProperties.NameProperty, "SearchFiles");
        var tabs = FilterTabs(L.Ref("FileSources"), FileSourceTabs.Where(tab => tab.Key != "memory" || profile is not null));
        var scroll = CatalogScroll(heading.Text, 132, out var cards, "DocumentCardTemplate");
        var summary = Caption("");
        AutomationProperties.SetLiveSetting(summary, AutomationLiveSetting.Polite);
        var problem = new InfoBar { Severity = InfoBarSeverity.Warning, IsClosable = false };
        var status = new StackPanel { Spacing = 4 };
        status.Children.Add(summary);
        status.Children.Add(problem);
        Place(page, header, 0);
        Place(page, search, 1);
        Place(page, tabs, 2);
        Place(page, status, 3);
        Place(page, scroll, 4);

        var surface = CenterColumn(page, 1120);
        folder.Click += async (_, _) =>
        {
            if (ShowingMemory()) await RunAction(OpenMemoryFolderAsync, "CouldNotOpenMemoryFolder");
            else await RunAction(OpenFolderAsync, "CouldNotOpenFilesFolder");
        };
        add.Click += async (_, _) => await AddFilesAsync(PickFilesAsync);
        surface.AllowDrop = true;
        surface.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        surface.AddHandler(UIElement.DragOverEvent, new DragEventHandler(DragOver), true);
        surface.AddHandler(UIElement.DropEvent, new DragEventHandler(Drop), true);
        tabs.SelectionChanged += (_, _) =>
        {
            actionIssue = null;
            Render(resetScroll: true);
            if (ShowingMemory()) _ = RefreshMemoryAsync();
        };
        search.TextChanged += (_, _) => Render(resetScroll: true);
        Activated += RefreshMemoryOnActivation;
        _leaveFilesPage = () => { Activated -= RefreshMemoryOnActivation; lifetime.Cancel(); lifetime.Dispose(); };
        var started = false;
        page.Loaded += async (_, _) =>
        {
            if (started || !Current() || library is null) return;
            started = true;
            var history = RefreshConversationAsync();
            await RefreshFolderAsync();
            await history;
            if (!Current()) return;
            loading = false;
            Render();
        };
        if (library is not null) _refreshFilesPage = includeHistory =>
        {
            _ = RefreshFolderAsync();
            if (includeHistory) _ = RefreshConversationAsync();
            if (ShowingMemory()) _ = RefreshMemoryAsync();
        };
        Render();
        return surface;

        bool Current() => !_closed && !token.IsCancellationRequested && _page == "files" && _edition.Profile == profile;
        bool ShowingMemory() => SelectedFilter(tabs) == "memory";
        bool CanAdd() => Current() && !ShowingMemory() && library is not null && !loading && !busy;

        void Render(bool resetScroll = false)
        {
            var filter = SelectedFilter(tabs);
            var query = search.Text.Trim();
            if (filter == "memory")
            {
                var visibleMemory = memoryPaths?.Where(path => path.Contains(query, StringComparison.CurrentCultureIgnoreCase))
                    .Select(path => new MemoryFileCardData(path)).ToArray();
                cards.ItemsSource = memoryIssue is null && visibleMemory is not null ? visibleMemory : Array.Empty<MemoryFileCardData>();
                search.Visibility = memoryPaths?.Count > 0 || query.Length != 0 ? Visibility.Visible : Visibility.Collapsed;
                SetStatusText(summary, memoryIssue is not null || visibleMemory?.Length > 0 ? null
                    : L.Text(visibleMemory is null ? "LoadingFiles" : query.Length != 0 ? "NoMatchingFiles" : "NoMemoryFiles"));
                UpdateActions();
                if (resetScroll) scroll.ChangeView(null, 0, null, disableAnimation: true);
                return;
            }
            var visible = uploads.Concat(conversationFiles).Where(file => (filter switch
            {
                "input" => file.Source != DocumentSource.Output,
                "output" => file.Source == DocumentSource.Output,
                _ => true
            }) && file.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToArray();
            cards.ItemsSource = visible.Select(file => new DocumentCardData(file, () => RunAction(() => OpenDocumentAsync(file), "CouldNotOpenDocument"))).ToArray();
            search.Visibility = uploads.Count + conversationFiles.Count != 0 || query.Length != 0 ? Visibility.Visible : Visibility.Collapsed;
            SetStatusText(summary, library is null ? L.Text("FilesNeedProfile") : loading ? L.Text("LoadingFiles") : writing ? L.Text("SavingFiles") :
                visible.Length != 0 ? null : L.Text(query.Length != 0 ? "NoMatchingFiles" : filter switch
                { "input" => "NoInputFiles", "output" => "NoOutputFiles", _ => "NoFiles" }));
            UpdateActions();
            if (resetScroll) scroll.ChangeView(null, 0, null, disableAnimation: true);
        }

        void UpdateActions()
        {
            var memory = ShowingMemory();
            var issues = new[] { actionIssue, memory ? memoryIssue : folderIssue, memory ? null : historyIssue }.OfType<string>();
            var message = string.Join(Environment.NewLine, issues);
            ShowNotice(problem, message.Length == 0 ? null : message);
            var folderLabel = L.Text(memory ? "OpenMemoryFolder" : "OpenFilesFolder");
            AutomationProperties.SetName(folder, folderLabel);
            ToolTipService.SetToolTip(folder, folderLabel);
            add.Visibility = memory ? Visibility.Collapsed : Visibility.Visible;
            add.IsEnabled = CanAdd();
            folder.IsEnabled = Current() && (memory ? profile is not null : library is not null) && !busy;
        }

        void RefreshMemoryOnActivation(object sender, WindowActivatedEventArgs args)
        {
            if (args.WindowActivationState != WindowActivationState.Deactivated && ShowingMemory()) _ = RefreshMemoryAsync();
        }

        async Task RefreshMemoryAsync()
        {
            if (!Current() || profile is null) return;
            var version = ++memoryVersion;
            try
            {
                var paths = await Task.Run(() => _state.ListMemoryPathsAsync(profile, token), token);
                if (!Current() || version != memoryVersion) return;
                memoryPaths = paths;
                memoryIssue = null;
            }
            catch (Exception) { if (Current() && version == memoryVersion) memoryIssue = L.Text("CouldNotReadMemory"); }
            if (Current() && version == memoryVersion && ShowingMemory()) Render();
        }

        async Task RefreshFolderAsync()
        {
            if (!Current() || library is null) return;
            var version = ++folderVersion;
            try
            {
                var items = await Task.Run(library.List, token);
                if (!Current() || version != folderVersion) return;
                uploads = items;
                folderIssue = null;
            }
            catch (Exception) { if (Current() && version == folderVersion) folderIssue = L.Text("CouldNotReadFilesFolder"); }
            if (Current() && version == folderVersion) Render();
        }

        async Task RefreshConversationAsync()
        {
            if (!Current() || profile is null) return;
            var version = ++historyVersion;
            try
            {
                if (_conversationLibrary is not { } chats) return;
                var items = await Task.Run(async () => ConversationDocuments.List(await chats.ListAsync(token), token), token);
                if (!Current() || version != historyVersion) return;
                conversationFiles = items;
                historyIssue = null;
            }
            catch (Exception error) { if (Current() && version == historyVersion) historyIssue = error is ContentStorageFailure ? error.Message : L.Text("CouldNotReadConversationFiles"); }
            if (Current() && version == historyVersion) Render();
        }

        async Task RunAction(Func<Task> action, string error)
        {
            if (!Current() || busy) return;
            busy = true;
            actionIssue = null;
            UpdateActions();
            try { await action(); }
            catch (Exception) { if (Current()) actionIssue = L.Text(error); }
            finally { busy = false; if (Current()) UpdateActions(); }
        }

        async Task OpenFolderAsync()
        {
            if (library is null) return;
            Directory.CreateDirectory(library.Folder);
            var target = await StorageFolder.GetFolderFromPathAsync(library.Folder);
            if (Current() && !await Launcher.LaunchFolderAsync(target)) throw new IOException();
        }

        async Task OpenMemoryFolderAsync()
        {
            if (profile is null) return;
            var path = await Task.Run(() => _state.EnsureMemoryDirectory(profile), token);
            var target = await StorageFolder.GetFolderFromPathAsync(path);
            if (Current() && !await Launcher.LaunchFolderAsync(target)) throw new IOException();
        }

        async Task OpenDocumentAsync(LibraryDocument document)
        {
            if (document.Link is { } uri)
            {
                if (!await Launcher.LaunchUriAsync(uri)) throw new IOException();
                return;
            }
            if (document.LocalPath is { } path)
            {
                var file = await StorageFile.GetFileFromPathAsync(path);
                if (Current() && !await Launcher.LaunchFileAsync(file, new LauncherOptions { TreatAsUntrusted = true })) throw new IOException();
                return;
            }
            await SaveDocumentCopyAsync(document, Current, token);
        }

        async Task<IReadOnlyList<IStorageItem>> PickFilesAsync() => (await PickChatFilesAsync()).Cast<IStorageItem>().ToArray();

        async Task AddFilesAsync(Func<Task<IReadOnlyList<IStorageItem>>> select)
        {
            if (!CanAdd() || library is null) return;
            await RunAction(async () =>
            {
                var items = await select();
                if (!Current() || items.Count == 0) return;
                writing = true;
                var saved = 0;
                var failed = false;
                var skippedFolders = items.Any(item => item is not StorageFile);
                Render();
                try
                {
                    foreach (var file in items.OfType<StorageFile>())
                    {
                        if (!Current()) break;
                        try
                        {
                            using var input = (await file.OpenReadAsync().AsTask(token)).AsStreamForRead();
                            if (!Current()) break;
                            await library.SaveAsync(file.Name, file.ContentType, input, token);
                            saved++;
                        }
                        catch (ClientFailure) { actionIssue = L.Text("FilesDocumentsOnly"); }
                        catch (Exception) when (!token.IsCancellationRequested) { failed = true; }
                    }
                }
                finally
                {
                    writing = false;
                    if (Current())
                    {
                        if (failed) actionIssue = L.Text("CouldNotAddFiles");
                        else if (skippedFolders) actionIssue ??= L.Text("FilesDoNotAcceptFolders");
                        if (saved > 0) { search.Text = ""; await RefreshFolderAsync(); }
                        if (Current()) Render();
                    }
                }
            }, "CouldNotAddFiles");
        }

        void DragOver(object sender, DragEventArgs args)
        {
            if (!args.DataView.Contains(StandardDataFormats.StorageItems)) return;
            var accept = CanAdd();
            args.AcceptedOperation = accept ? DataPackageOperation.Copy : DataPackageOperation.None;
            if (accept) args.DragUIOverride.Caption = L.Text("AddFiles");
            args.Handled = true;
        }

        async void Drop(object sender, DragEventArgs args)
        {
            if (!args.DataView.Contains(StandardDataFormats.StorageItems)) return;
            args.Handled = true;
            if (!CanAdd()) return;
            var deferral = args.GetDeferral();
            try { await AddFilesAsync(async () => await args.DataView.GetStorageItemsAsync()); }
            finally { deferral.Complete(); }
        }
    }

    private async Task SaveDocumentCopyAsync(LibraryDocument document, Func<bool> current, CancellationToken token)
    {
        if (document.WriteContent is not { } write || !current()) return;
        var name = document.SaveName ?? document.Name;
        var extension = Path.GetExtension(name);
        if (extension.Length is < 2 or > 32 || !extension.Skip(1).All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_'))
        {
            extension = ".bin";
            name += extension;
        }
        var picker = new FileSavePicker { SuggestedStartLocation = PickerLocationId.Downloads, SuggestedFileName = Path.GetFileNameWithoutExtension(name) };
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        picker.FileTypeChoices.Add(L.Text("Document"), [extension]);
        if (await picker.PickSaveFileAsync() is not { } target || !current()) return;
        using var fileStream = await target.OpenAsync(FileAccessMode.ReadWrite);
        if (!current()) return;
        fileStream.Size = 0;
        using var stream = fileStream.AsStreamForWrite();
        await write(stream, token);
        await stream.FlushAsync(token);
    }
}

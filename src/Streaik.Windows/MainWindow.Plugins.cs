using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Streaik.Client;
using Windows.Storage;
using Windows.Storage.Pickers;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private readonly SemaphoreSlim _pluginLibraryGate = new(1);
    private AgentPluginPackage[] _guestPlugins = [];
    private Action? _refreshPluginsPage;
    private Action? _leavePluginsPage;

    private FrameworkElement BuildPluginsPage(TextBlock heading)
    {
        var page = new Grid { Padding = new(20, 16, 20, 12), RowSpacing = 12 };
        for (var i = 0; i < 3; i++) page.RowDefinitions.Add(new() { Height = GridLength.Auto });
        page.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });

        var header = new Grid { ColumnSpacing = 12 };
        header.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        heading.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(heading);
        var add = IconButton(L.Ref("AddPlugin"), Icon.Add);
        add.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        var actions = ProtocolActions("AgentPluginsWebsite", "AgentPluginsSpecification", "https://agent-plugins.org/", add);
        Grid.SetColumn(actions, 1);
        header.Children.Add(actions);

        var menu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
        var create = new MenuFlyoutItem { Icon = FluentIconOf(Icon.Add) }.Localize(MenuFlyoutItem.TextProperty, "New");
        var zip = new MenuFlyoutItem { Icon = new SymbolIcon(Symbol.OpenFile) }.Localize(MenuFlyoutItem.TextProperty, "ImportPluginZip");
        var folder = new MenuFlyoutItem { Icon = FluentIconOf(Icon.Folder) }.Localize(MenuFlyoutItem.TextProperty, "ImportPluginFolder");
        menu.Items.Add(create);
        menu.Items.Add(zip);
        menu.Items.Add(folder);
        add.Flyout = menu;

        var search = new TextBox { MinWidth = 0 }.Localize(TextBox.PlaceholderTextProperty, "Search6d7a3")
            .Localize(AutomationProperties.NameProperty, "SearchPlugins");
        var status = Caption("");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var scroll = CatalogScroll(heading.Text, CatalogCard.MeasurePluginItemHeight(), out var cards, columns: 2);
        AgentPluginPackage[] items = [];
        var download = CatalogDownload("plugins.zip", () => items, CatalogExport.PluginsAsync);
        var filters = OverviewFilters(search, download);
        Place(page, header, 0);
        Place(page, filters, 1);
        Place(page, status, 2);
        Place(page, scroll, 3);

        string? profile = null;
        bool loaded = false, loading = false;
        string? loadError = null, message = null;
        CancellationTokenSource? request = null;

        search.TextChanged += (_, _) => { Render(); scroll.ChangeView(null, 0, null, true); };
        create.Click += async (_, _) => await OpenEditorAsync(null);
        zip.Click += async (_, _) => await RunTransferAsync(ImportZipAsync);
        folder.Click += async (_, _) => await RunTransferAsync(ImportFolderAsync);
        _refreshPluginsPage = Refresh;
        _leavePluginsPage = () => request?.Cancel();
        Refresh();
        return CenterColumn(page, 1120);

        bool Active() => !_closed && _refreshPluginsPage == Refresh;
        bool Ready() => Active() && !_connecting && loaded && !loading && loadError is null && request is null && profile == _edition.Profile;

        void Refresh()
        {
            if (_connecting || profile != _edition.Profile) request?.Cancel();
            if (profile != _edition.Profile)
            {
                profile = _edition.Profile;
                items = [];
                loaded = loading = false;
                loadError = message = null;
            }
            if (!_connecting && !loaded && !loading) _ = LoadAsync(profile);
            Render();
        }

        async Task LoadAsync(string? owner)
        {
            loading = true;
            try
            {
                var result = await PluginLibraryAsync(owner, null, _lifetime.Token);
                if (Active() && profile == owner) { items = result; loaded = true; }
            }
            catch (OperationCanceledException) when (_closed) { }
            catch (Exception error) when (PluginUiError(error))
            { if (Active() && profile == owner) { loadError = Problem(error); loaded = true; } }
            finally { if (Active() && profile == owner) { loading = false; Render(); } }
        }

        void Render()
        {
            var query = search.Text.Trim();
            var visible = items.Where(item => item.Matches(query)).OrderBy(item => item.Manifest.Title, StringComparer.CurrentCultureIgnoreCase)
                .Select(item => new CatalogCardData(item.Manifest.Title, "", item.Manifest.Version, item.Manifest.Description,
                    null, "", null,
                    async () => { if (Ready() && CanShowSettings) await ShowPluginDetailsAsync(item); }, IconOnlyDetails: true,
                    Edit: async () => await OpenEditorAsync(item),
                    Delete: async () => await DeleteAsync(item), ExportZip: async () => await RunTransferAsync((_, token) => ExportPluginAsync(item, token)),
                    Plugin: new(item.Skills.Count, item.Servers.Count, PluginCardLinks(item.Manifest), item.IconPng)))
                .ToArray();
            cards.ItemsSource = visible;
            filters.Visibility = items.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            download.IsEnabled = Ready() && items.Length > 0;
            scroll.Visibility = visible.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            add.IsEnabled = Ready();
            SetStatusText(status, loading || (!loaded && _connecting) ? L.Text("LoadingPlugins")
                : request is { IsCancellationRequested: false } ? L.Text("WorkingOnPlugins")
                : loadError ?? message ?? (items.Length > 0 && visible.Length == 0 ? L.Text("NoMatchingPlugins") : null));
        }

        async Task OpenEditorAsync(AgentPluginPackage? item)
        {
            if (!Ready() || !CanShowSettings) return;
            var owner = profile;
            await ShowPluginEditorAsync(item, owner, async package =>
            {
                await ChangeAsync(owner, library =>
                {
                    if (item is null) return [.. library, package];
                    if (!library.Any(entry => entry.Data.Id == item.Data.Id)) throw new ClientFailure(L.Text("PluginNoLongerAvailable"));
                    return library.Select(entry => entry.Data.Id == item.Data.Id ? package : entry).ToArray();
                }, _lifetime.Token);
                if (Active() && profile == owner) { message = null; search.Text = ""; Render(); }
            });
        }

        async Task DeleteAsync(AgentPluginPackage item)
        {
            if (!Ready() || !CanShowSettings) return;
            var owner = profile;
            var error = Caption("");
            AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Polite);
            var body = new StackPanel { Spacing = 8, Children = { BodyText(L.Text("DeletePluginConfirm", item.Manifest.Title)), error } };
            await ShowSettingsDialogAsync(L.Text("DeletePlugin"), SettingsScroll(body), 420, 94, modal =>
            {
                modal.CloseButtonText = L.Text("Cancel");
                modal.PrimaryButtonText = L.Text("Deletef6fdb");
                modal.PrimaryButtonClick += async (_, args) =>
                {
                    var deferral = args.GetDeferral();
                    modal.IsPrimaryButtonEnabled = false;
                    try
                    {
                        await ChangeAsync(owner, library => library.Where(entry => entry.Data.Id != item.Data.Id).ToArray(), _lifetime.Token);
                        if (Active()) { message = null; Render(); }
                    }
                    catch (OperationCanceledException) when (_closed) { }
                    catch (Exception issue) when (PluginUiError(issue)) { args.Cancel = true; error.Text = Problem(issue); }
                    finally { modal.IsPrimaryButtonEnabled = true; deferral.Complete(); }
                };
            });
        }

        async Task ChangeAsync(string? owner, Func<AgentPluginPackage[], AgentPluginPackage[]> change, CancellationToken token)
        {
            if (!Active() || owner != profile || owner != _edition.Profile || _connecting)
                throw new ClientFailure(L.Text("PluginLibraryChanged"));
            var result = await PluginLibraryAsync(owner, change, token);
            InvalidateChatPluginLibrary(owner);
            if (Active() && profile == owner) { items = result; Render(); }
        }

        async Task RunTransferAsync(Func<string?, CancellationToken, Task> work)
        {
            if (!Ready() || !CanShowSettings) return;
            var owner = profile;
            using var job = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            request = job;
            message = null;
            Render();
            try { await work(owner, job.Token); }
            catch (OperationCanceledException) when (job.IsCancellationRequested) { }
            catch (Exception error) when (PluginUiError(error))
            { if (Active() && profile == owner && !job.IsCancellationRequested) message = Problem(error); }
            finally { request = null; if (Active()) Render(); }
        }

        async Task ImportZipAsync(string? owner, CancellationToken token)
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.Downloads };
            InitializePluginPicker(picker);
            picker.FileTypeFilter.Add(".zip");
            if (await picker.PickSingleFileAsync() is not { } file) return;
            token.ThrowIfCancellationRequested();
            using var stream = await file.OpenStreamForReadAsync();
            await AddImportedAsync(owner, await Task.Run(() => AgentPluginPackage.ImportZipAsync(stream, token), token), token);
        }

        async Task ImportFolderAsync(string? owner, CancellationToken token)
        {
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            InitializePluginPicker(picker);
            picker.FileTypeFilter.Add("*");
            if (await picker.PickSingleFolderAsync() is not { Path.Length: > 0 } selected) return;
            await AddImportedAsync(owner, await Task.Run(() => AgentPluginPackage.ImportFolderAsync(selected.Path, token), token), token);
        }

        async Task AddImportedAsync(string? owner, AgentPluginPackage imported, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            await ChangeAsync(owner, library => [.. library, imported], token);
            if (Active() && owner == profile && !token.IsCancellationRequested)
            { message = L.Text("PluginImported", imported.Manifest.Title); search.Text = ""; }
        }
    }

    private void InvalidateChatPluginLibrary(string? profile)
    {
        if (_chatPluginPreview is not { } preview || preview.Scope.Profile != profile) return;
        _chatPluginPreview = null;
        preview.Request?.Cancel();
        if (!_closed && _page == "chat") NotifyChatPluginPreviewChanged();
    }

    private async Task<AgentPluginPackage[]> PluginLibraryAsync(string? profile,
        Func<AgentPluginPackage[], AgentPluginPackage[]>? change, CancellationToken token)
    {
        await _pluginLibraryGate.WaitAsync(token);
        try
        {
            token.ThrowIfCancellationRequested();
            if (profile is null)
            {
                if (change is null) return _guestPlugins;
                var updated = change(_guestPlugins);
                LocalState.ValidateAgentPlugins(updated);
                return _guestPlugins = updated;
            }
            return await Task.Run(() => change is null ? _state.ReadAgentPlugins(profile)
                : _state.ChangeAgentPlugins(profile, current => { token.ThrowIfCancellationRequested(); return change(current); }), token);
        }
        finally { _pluginLibraryGate.Release(); }
    }

    private async Task ExportPluginAsync(AgentPluginPackage package, CancellationToken token)
    {
        using var archive = new MemoryStream();
        await Task.Run(() => package.ExportZipAsync(archive, token), token);
        token.ThrowIfCancellationRequested();
        var picker = new FileSavePicker { SuggestedStartLocation = PickerLocationId.Downloads, SuggestedFileName = package.Manifest.Name };
        InitializePluginPicker(picker);
        picker.FileTypeChoices.Add(L.Text("PluginZip"), [".zip"]);
        if (await picker.PickSaveFileAsync() is not { } file) return;
        token.ThrowIfCancellationRequested();
        await FileIO.WriteBytesAsync(file, archive.ToArray());
    }

    private void InitializePluginPicker(object picker) => WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));

    private static bool PluginUiError(Exception error) => error is ClientFailure or IOException or UnauthorizedAccessException or COMException;

    private static IReadOnlyList<CatalogCardLink> PluginCardLinks(AgentPluginManifest manifest)
    {
        var links = new List<CatalogCardLink>(2);
        Add(manifest.Homepage, Icon.Globe, "PluginHomepage");
        Add(manifest.Repository, Icon.Link, "PluginRepository");
        Add(manifest.PrivacyPolicyUrl, Icon.Shield, "PluginPrivacy");
        Add(manifest.TermsOfServiceUrl, Icon.BookOpen, "PluginTerms");
        return links;

        void Add(string? value, Icon icon, string label)
        {
            if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme is "https" or "http")
                && uri.Host.Length > 0 && uri.UserInfo.Length == 0)
                links.Add(new(uri, icon, label));
        }
    }

    private static StackPanel ProtocolActions(string websiteLabel, string specificationLabel, string website, params UIElement[] buttons)
    {
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        actions.Children.Add(ProtocolLink(websiteLabel, website, Icon.Globe));
        actions.Children.Add(ProtocolLink(specificationLabel, website.TrimEnd('/') + "/specification", Icon.BookOpen));
        foreach (var button in buttons) actions.Children.Add(button);
        return actions;
    }

    private static HyperlinkButton ProtocolLink(string label, string url, Icon icon)
    {
        var link = new HyperlinkButton { NavigateUri = new(url), Content = FluentIconOf(icon), Padding = new(8), VerticalAlignment = VerticalAlignment.Center };
        return link.Localize(AutomationProperties.NameProperty, label).Localize(ToolTipService.ToolTipProperty, label);
    }
}

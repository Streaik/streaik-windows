using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Streaik.Client;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private static readonly (string Key, string LabelKey)[] SkillSourceTabs =
        [("all", "All"), ("favorites", "Favorites"), ("local", "Local"), ("central", "Central")];

    private Action? _refreshSkillsConnection;
    private Action? _leaveSkillsPage;
    private IReadOnlyList<LocalSkill> _guestSkills = [];

    private FrameworkElement BuildSkillsPage(TextBlock heading)
    {
        var page = new Grid { Padding = new(20, 16, 20, 12), RowSpacing = 12 };
        page.RowDefinitions.Add(new() { Height = GridLength.Auto });
        page.RowDefinitions.Add(new() { Height = GridLength.Auto });
        page.RowDefinitions.Add(new() { Height = GridLength.Auto });
        page.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });

        var header = new Grid { ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        heading.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(heading);
        var search = new TextBox {  MinWidth = 0 }.Localize(TextBox.PlaceholderTextProperty, "Search6d7a3");
        search.Localize(AutomationProperties.NameProperty, "SearchSkills");
        var add = IconButton(L.Ref("AddSkill"), Icon.Add);
        add.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        var actions = ProtocolActions("AgentSkillsWebsite", "AgentSkillsSpecification", "https://agentskills.io", add);
        Grid.SetColumn(actions, 1);
        header.Children.Add(actions);
        var menu = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };
        var create = new MenuFlyoutItem {  Icon = FluentIconOf(Icon.Add) }.Localize(MenuFlyoutItem.TextProperty, "New");
        var import = new MenuFlyoutItem {  Icon = new SymbolIcon(Symbol.OpenFile) }.Localize(MenuFlyoutItem.TextProperty, "Import");
        menu.Items.Add(create);
        menu.Items.Add(import);
        add.Flyout = menu;

        var results = new Grid { RowSpacing = 8 };
        results.RowDefinitions.Add(new() { Height = GridLength.Auto });
        results.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        results.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var status = new StackPanel { Spacing = 4, Visibility = Visibility.Collapsed };
        var importStatus = SkillsStatus();
        var localStatus = SkillsStatus();
        var centralStatus = SkillsStatus();
        var empty = SkillsStatus();
        status.Children.Add(importStatus);
        status.Children.Add(localStatus);
        status.Children.Add(centralStatus);
        status.Children.Add(empty);
        Place(results, status, 0);
        var scroll = CatalogScroll("Skills", CatalogCard.MeasureSkillItemHeight(), out var cards);
        Place(results, scroll, 1);
        var more = new Button { HorizontalAlignment = HorizontalAlignment.Center, Visibility = Visibility.Collapsed };
        Place(results, more, 2);

        IReadOnlyList<LocalSkill> local = [];
        string? localProfile = null;
        var localStarted = false;
        var loadingLocal = false;
        string? localError = null;
        string? importMessage = null;
        CancellationTokenSource? importing = null;
        StreaikApi? gateway = null;
        CancellationTokenSource? pending = null;
        var central = new Dictionary<string, CentralSkill>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var loadedCentral = false;
        string? cursor = null;
        string? centralError = null;

        var tabs = FilterTabs(L.Ref("SkillSources"), SkillSourceTabs);
        var download = CatalogDownload("skills.zip", () => local, CatalogExport.SkillsAsync);
        Place(page, header, 0);
        Place(page, OverviewFilters(search, download), 1);
        Place(page, tabs, 2);
        Place(page, results, 3);
        create.Click += async (_, _) =>
        {
            if (!CanChangeLocal() || !CanShowSettings) return;
            var profile = localProfile;
            bool saved = await ShowSkillEditorAsync(null, change => ApplyToProfileAsync(profile, change));
            if (saved && IsActive()) ShowLocalResults();
        };
        import.Click += async (_, _) => await ImportAsync(PickSkillFilesAsync);
        var surface = CenterColumn(page, 1120);
        surface.AllowDrop = true;
        surface.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        surface.AddHandler(UIElement.DragOverEvent, new DragEventHandler(DragSkillsOver), true);
        surface.AddHandler(UIElement.DropEvent, new DragEventHandler(DropSkills), true);
        tabs.SelectionChanged += (_, _) => OnFilterChanged();
        search.TextChanged += (_, _) => OnFilterChanged();
        more.Click += (_, _) => _ = LoadCentralAsync();
        _refreshSkillsConnection = RefreshConnection;
        _leaveSkillsPage = () => { CancelCentral(); importing?.Cancel(); };
        RefreshConnection();
        return surface;

        bool IsActive() => !_closed && _refreshSkillsConnection == RefreshConnection;
        bool CanChangeLocal() => IsActive() && !_connecting && !loadingLocal && localError is null && importing is null;

        void ShowLocalResults()
        {
            if (SelectedFilter(tabs) == "central")
                tabs.SelectedItem = tabs.MenuItems.OfType<NavigationViewItem>().First(item => item.Tag is "local");
        }

        void DragSkillsOver(object sender, DragEventArgs args)
        {
            if (!args.DataView.Contains(StandardDataFormats.StorageItems)) return;
            var accept = CanChangeLocal() && CanShowSettings;
            args.AcceptedOperation = accept ? DataPackageOperation.Copy : DataPackageOperation.None;
            if (accept) args.DragUIOverride.Caption = "Import skills";
            args.Handled = true;
        }

        async void DropSkills(object sender, DragEventArgs args)
        {
            if (!args.DataView.Contains(StandardDataFormats.StorageItems)) return;
            args.Handled = true;
            var deferral = args.GetDeferral();
            try { await ImportAsync(async () => await args.DataView.GetStorageItemsAsync()); }
            finally { deferral.Complete(); }
        }

        async Task ImportAsync<T>(Func<Task<IReadOnlyList<T>>> select) where T : IStorageItem
        {
            if (!CanChangeLocal() || !CanShowSettings) return;
            var profile = localProfile;
            using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            var token = request.Token;
            importing = request;
            importMessage = null;
            Render();
            try
            {
                var items = await select();
                token.ThrowIfCancellationRequested();
                if (items.Count == 0) return;
                if (items.Count > SkillImport.CountLimit || items.Any(item => item is not StorageFile))
                    throw new ClientFailure($"Select up to {SkillImport.CountLimit} Markdown or ZIP files, not folders.");
                var drafts = new List<SkillDraft>();
                long remaining = LocalSkills.BundleLimit;
                foreach (var file in items.OfType<StorageFile>())
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        using var stream = await file.OpenStreamForReadAsync();
                        var result = await Task.Run(() => SkillImport.ReadAsync(stream, file.Name, remaining, token), token);
                        remaining -= result.ExpandedBytes;
                        drafts.AddRange(result.Drafts);
                        if (drafts.Count > SkillImport.CountLimit) throw new ClientFailure($"Import up to {SkillImport.CountLimit} skills at once.");
                    }
                    catch (ClientFailure error) { throw new ClientFailure($"{file.Name}: {error.Message}"); }
                }
                await ApplyToProfileAsync(profile, skills =>
                {
                    token.ThrowIfCancellationRequested();
                    var updated = LocalSkills.Import(skills, drafts);
                    token.ThrowIfCancellationRequested();
                    return updated;
                });
                if (!IsActive() || localProfile != profile || token.IsCancellationRequested) return;
                importMessage = drafts.Count == 1 ? $"Imported {drafts[0].Name}." : $"Imported {drafts.Count} skills.";
                search.Text = "";
                ShowLocalResults();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (error is ClientFailure or IOException or UnauthorizedAccessException or COMException)
            {
                if (IsActive() && localProfile == profile && !token.IsCancellationRequested)
                    importMessage = $"No skills imported. {SkillProblem(error, "import")}";
            }
            finally
            {
                importing = null;
                if (IsActive()) Render();
            }
        }

        void OnFilterChanged()
        {
            Render(resetScroll: true);
            EnsureCentral();
        }

        void RefreshConnection()
        {
            if (_connecting || localProfile != _edition.Profile) importing?.Cancel();
            var next = _connecting ? null : _edition.Gateway;
            if (gateway != next)
            {
                CancelCentral();
                gateway = next;
                central.Clear(); cursors.Clear();
                loadedCentral = false;
                cursor = centralError = null;
            }
            if (!localStarted || localProfile != _edition.Profile)
            {
                localStarted = true;
                localProfile = _edition.Profile;
                local = [];
                localError = null;
                importMessage = null;
                _ = LoadLocalAsync(localProfile);
            }
            Render();
            EnsureCentral();
        }

        async Task LoadLocalAsync(string? profile)
        {
            loadingLocal = true;
            try
            {
                var skills = profile is null ? _guestSkills : await Task.Run(() => _state.ReadSkills(profile));
                if (IsActive() && localProfile == profile) local = skills;
            }
            catch (Exception error) when (error is ClientFailure or IOException or UnauthorizedAccessException)
            {
                if (IsActive() && localProfile == profile) localError = SkillProblem(error, "read");
            }
            finally
            {
                if (IsActive() && localProfile == profile) { loadingLocal = false; Render(); }
            }
        }

        async Task<IReadOnlyList<LocalSkill>> ApplyToProfileAsync(string? profile, Func<IReadOnlyList<LocalSkill>, LocalSkill[]> change)
        {
            if (!IsActive() || profile != _edition.Profile || _connecting)
                throw new ClientFailure("The connection changed. Reopen the local skill library before saving.");
            var updated = profile is null ? (_guestSkills = change(_guestSkills)) : await Task.Run(() => _state.ChangeSkills(profile, change));
            if (profile is not null) UpdateComposerLocalSkills(profile, updated);
            if (IsActive() && localProfile == profile) { local = updated; Render(); }
            return updated;
        }

        void EnsureCentral()
        {
            if (gateway is not null && !loadedCentral && pending is null && centralError is null && SelectedFilter(tabs) != "local")
                _ = LoadCentralAsync();
        }

        async Task LoadCentralAsync()
        {
            if (!IsActive() || gateway is not { } api || pending is not null || SelectedFilter(tabs) == "local") return;
            using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            pending = request;
            centralError = null;
            Render();
            try
            {
                var response = await api.ListSkillsAsync(cursor, request.Token);
                if (!IsActive() || pending != request) return;
                if (response.NextCursor is { } next && !cursors.Add(next))
                    throw new ClientFailure("The gateway returned a repeated skills cursor.");
                foreach (var skill in response.Skills) central[skill.Id] = skill;
                cursor = response.NextCursor;
                loadedCentral = true;
            }
            catch (Exception error)
            {
                if (IsActive() && pending == request) centralError = $"Could not load central skills. {Problem(error)}";
            }
            finally
            {
                if (pending == request) { pending = null; if (IsActive()) Render(); }
            }
        }

        void CancelCentral()
        {
            var request = pending;
            pending = null;
            request?.Cancel();
        }

        void RemoveVisibleFavorite()
        {
            if (!IsActive() || SelectedFilter(tabs) != "favorites") return;
            search.Focus(FocusState.Programmatic);
            Render();
        }

        void Render(bool resetScroll = false)
        {
            var source = SelectedFilter(tabs);
            var showLocal = source != "central";
            var showCentral = source != "local";
            var favoritesOnly = source == "favorites";
            var favorites = Favorites.Skills;
            bool MatchesFavoriteFilter(string key) => !favoritesOnly || favorites.Contains(key);
            var query = search.Text.Trim();
            bool Match(string? text) => text?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
            var profile = localProfile; // Bind card actions to the account whose data is currently displayed.
            Task<IReadOnlyList<LocalSkill>> Change(Func<IReadOnlyList<LocalSkill>, LocalSkill[]> change) => importing is null
                ? ApplyToProfileAsync(profile, change) : throw new ClientFailure("Wait for the skill import to finish before saving.");
            CatalogCardData LocalCard(LocalSkill skill, string key) => new(
                skill.Current.Draft.Name, $"Version {skill.DefaultVersion}", null, skill.Current.Draft.Description, "Local", "", null,
                async () => await ShowLocalSkillDetailsAsync(skill, Change), IconOnlyDetails: true,
                Edit: async () => await ShowSkillEditorAsync(skill, Change), Delete: async () => await DeleteSkillAsync(skill, Change),
                Favorite: FavoriteForCard(FavoriteKind.Skill, key, RemoveVisibleFavorite));

            var localCards = showLocal ? local.Where(skill => Match(skill.Current.Draft.Name) || Match(skill.Current.Draft.Description))
                .OrderBy(skill => skill.Current.Draft.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(skill => (Skill: skill, Key: CatalogFavorites.SkillKey(skill.Id))).Where(item => MatchesFavoriteFilter(item.Key))
                .Select(item => LocalCard(item.Skill, item.Key)) : [];
            var remoteCards = showCentral && gateway is { } api
                ? central.Values.Where(skill => Match(skill.Id) || Match(skill.Name) || Match(skill.Description))
                    .Select(skill => (Skill: skill, Key: CatalogFavorites.SkillKey(skill.Id, api.SkillGatewayScope))).Where(item => MatchesFavoriteFilter(item.Key))
                    .Select(item => CentralSkillCard(item.Skill, api, FavoriteForCard(FavoriteKind.Skill, item.Key, RemoveVisibleFavorite))) : [];
            var items = localCards.Concat(remoteCards).ToArray();
            cards.ItemsSource = items;

            add.IsEnabled = CanChangeLocal();
            download.IsEnabled = CanChangeLocal() && local.Count > 0;
            SetStatusText(importStatus, importing is { IsCancellationRequested: false } ? "Importing skills…" : importMessage);
            SetStatusText(localStatus, !showLocal ? null : loadingLocal ? "Loading local skills…"
                : localError ?? (profile is null ? "Local skills are kept only for this session until you sign in." : null));
            SetStatusText(centralStatus, !showCentral ? null : _connecting ? "Connecting to the gateway…"
                : gateway is null ? (source == "central" ? "Connect to a gateway to browse central skills." : null)
                : centralError ?? (pending is not null || !loadedCentral ? "Loading central skills…" : null));
            var waitingForCentral = showCentral && (_connecting || (gateway is not null && (!loadedCentral || pending is not null)));
            var showEmpty = items.Length == 0 && !(showLocal && (loadingLocal || localError is not null))
                && !(showCentral && centralError is not null) && !waitingForCentral && (source != "central" || gateway is not null);
            SetStatusText(empty, !showEmpty ? null : query.Length > 0 ? "No skills match your search." : source switch
            {
                "favorites" => L.Text("NoFavoriteSkillsYet"),
                "local" => null, "central" => "No central skills found.", _ => L.Text("NoSkillsFound")
            });
            status.Visibility = new[] { importStatus, localStatus, centralStatus, empty }.Any(text => text.Visibility == Visibility.Visible)
                ? Visibility.Visible : Visibility.Collapsed;
            more.Visibility = showCentral && gateway is not null && (cursor is not null || centralError is not null)
                ? Visibility.Visible : Visibility.Collapsed;
            more.IsEnabled = pending is null;
            more.Content = centralError is null ? L.Text("LoadMore") : L.Text("Retry");
            if (resetScroll) scroll.ChangeView(null, 0, null, disableAnimation: true);
        }
    }

    private async Task<IReadOnlyList<StorageFile>> PickSkillFilesAsync()
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        picker.FileTypeFilter.Add(".md");
        picker.FileTypeFilter.Add(".zip");
        return await picker.PickMultipleFilesAsync();
    }

    private CatalogCardData CentralSkillCard(CentralSkill skill, StreaikApi gateway, CardFavorite favorite)
    {
        var slash = skill.Id.IndexOf('/');
        var provider = slash > 0 ? ProviderDirectory.Find(skill.Id[..slash]) : null;
        var version = skill.DefaultVersion is { } number ? $"Version {number}" : "";
        return new(skill.Name, skill.Id, null, skill.Description, "Central", version, provider,
            async () => await ShowCentralSkillDetailsAsync(skill, provider?.Name, gateway), IconOnlyDetails: true, Favorite: favorite);
    }

    private static TextBlock SkillsStatus()
    {
        var text = BodyText("");
        AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Polite);
        return text;
    }

    private static void SetStatusText(TextBlock text, string? message)
    {
        text.Text = message ?? "";
        text.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private static string SkillProblem(Exception error, string verb) => error is ClientFailure failure ? failure.Message
        : $"Windows could not {verb} the local skill data.";
}

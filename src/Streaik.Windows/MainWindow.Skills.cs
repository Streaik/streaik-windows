using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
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

        var toolbar = new Grid { ColumnSpacing = 8 };
        toolbar.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        toolbar.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var search = new TextBox { PlaceholderText = "Search skills", MinWidth = 0 };
        AutomationProperties.SetName(search, "Search skills");
        toolbar.Children.Add(search);
        var add = new Button { Content = "New skill", Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        Grid.SetColumn(add, 1);
        toolbar.Children.Add(add);

        var results = new Grid { RowSpacing = 8 };
        results.RowDefinitions.Add(new() { Height = GridLength.Auto });
        results.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        results.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var status = new StackPanel { Spacing = 4, Visibility = Visibility.Collapsed };
        var localStatus = SkillsStatus();
        var centralStatus = SkillsStatus();
        var empty = SkillsStatus();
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
        StreaikApi? gateway = null;
        CancellationTokenSource? pending = null;
        var central = new Dictionary<string, CentralSkill>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var loadedCentral = false;
        string? cursor = null;
        string? centralError = null;

        var tabs = FilterTabs("Skill sources", SourceTabs);
        Place(page, heading, 0);
        Place(page, toolbar, 1);
        Place(page, tabs, 2);
        Place(page, results, 3);
        add.Click += async (_, _) =>
        {
            var profile = localProfile;
            bool saved = await ShowSkillEditorAsync(null, change => ApplyToProfileAsync(profile, change));
            if (saved && IsActive() && SelectedFilter(tabs) == "central")
                tabs.SelectedItem = tabs.MenuItems.OfType<NavigationViewItem>().First(item => item.Tag is "local");
        };
        tabs.SelectionChanged += (_, _) => OnFilterChanged();
        search.TextChanged += (_, _) => OnFilterChanged();
        more.Click += (_, _) => _ = LoadCentralAsync();
        _refreshSkillsConnection = RefreshConnection;
        _leaveSkillsPage = CancelCentral;
        RefreshConnection();
        return CenterColumn(page, 1120);

        bool IsActive() => !_closed && _refreshSkillsConnection == RefreshConnection;

        void OnFilterChanged()
        {
            Render(resetScroll: true);
            EnsureCentral();
        }

        void RefreshConnection()
        {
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

        void Render(bool resetScroll = false)
        {
            var source = SelectedFilter(tabs);
            var showLocal = source != "central";
            var showCentral = source != "local";
            var query = search.Text.Trim();
            bool Match(string? text) => text?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
            var profile = localProfile; // Bind card actions to the account whose data is currently displayed.
            Task<IReadOnlyList<LocalSkill>> Change(Func<IReadOnlyList<LocalSkill>, LocalSkill[]> change) => ApplyToProfileAsync(profile, change);
            var localCards = showLocal ? local.Where(skill => Match(skill.Current.Draft.Name) || Match(skill.Current.Draft.Description))
                .OrderBy(skill => skill.Current.Draft.Name, StringComparer.CurrentCultureIgnoreCase).Select(skill => new CatalogCardData(
                    skill.Current.Draft.Name, $"Version {skill.DefaultVersion}", null, skill.Current.Draft.Description, "Local", "", null,
                    async () => await ShowLocalSkillDetailsAsync(skill, Change), IconOnlyDetails: true,
                    Edit: async () => await ShowSkillEditorAsync(skill, Change), Delete: async () => await DeleteSkillAsync(skill, Change))) : [];
            var remoteCards = showCentral ? central.Values.Where(skill => Match(skill.Id) || Match(skill.Name) || Match(skill.Description))
                .Select(CentralSkillCard) : [];
            var items = localCards.Concat(remoteCards).ToArray();
            cards.ItemsSource = items;

            add.IsEnabled = !_connecting && !loadingLocal && localError is null;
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
                "local" => "No local skills yet.", "central" => "No central skills found.", _ => "No skills found."
            });
            status.Visibility = new[] { localStatus, centralStatus, empty }.Any(text => text.Visibility == Visibility.Visible)
                ? Visibility.Visible : Visibility.Collapsed;
            more.Visibility = showCentral && gateway is not null && (cursor is not null || centralError is not null)
                ? Visibility.Visible : Visibility.Collapsed;
            more.IsEnabled = pending is null;
            more.Content = centralError is null ? "Load more" : "Retry";
            if (resetScroll) scroll.ChangeView(null, 0, null, disableAnimation: true);
        }
    }

    private CatalogCardData CentralSkillCard(CentralSkill skill)
    {
        var slash = skill.Id.IndexOf('/');
        var provider = slash > 0 ? ProviderDirectory.Find(skill.Id[..slash]) : null;
        var version = skill.DefaultVersion is { } number ? $"Version {number}" : "";
        return new(skill.Name, skill.Id, null, skill.Description, "Central", version, provider,
            async () => await ShowCatalogDetailsAsync(skill.Name, skill.Id, skill.Description, "Central skill", provider?.Name,
                string.Join(" · ", new[] { skill.DefaultVersion is { } current ? $"Default version: {current}" : null,
                    skill.LatestVersion is { } latest ? $"Latest version: {latest}" : null }.OfType<string>())), IconOnlyDetails: true);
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

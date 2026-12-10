using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using static Streaik.Client.AgentFields;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private sealed partial class AgentForm
    {
        private bool _attachingSkill;
        private sealed record SkillRow(string Name, string Description, JsonObject? Entry,
            LocalSkill? Local = null, string? RemoteId = null, CentralSkill? Remote = null);

        private void BuildSkills(StackPanel panel)
        {
            var tool = ToolsOfType("skills").FirstOrDefault();
            JsonObject EnsureTool() => tool ??= AddTool("skills");
            var controls = Columns(panel, 2);
            var execution = new StackPanel { MinWidth = 0 };
            AddColumn(controls, execution, 0);
            Choice(execution, "Execution", Text(tool?["execution"]), ExecutionChoices(), value =>
                Set(EnsureTool(), "execution", NonEmpty(value)));
            var search = Input("SearchSkills", "", 1);
            AddColumn(controls, search, 1);
            var rows = new StackPanel { Spacing = 6 };
            panel.Children.Add(rows);
            if (tool?["skills"] is { } value && value is not JsonArray)
            {
                search.Visibility = Visibility.Collapsed;
                Empty(rows, "AgentSkillsUnsupported");
                return;
            }

            var profile = _window._edition.Profile;
            var gateway = _window._edition.Gateway;
            var remoteSkills = new Dictionary<string, CentralSkill>(StringComparer.Ordinal);
            var origins = new Dictionary<JsonObject, AgentSkillOrigin>();
            var seenCursors = new HashSet<string>(StringComparer.Ordinal);
            IReadOnlyList<LocalSkill> localSkills = [];
            string? cursor = null;
            var initialized = !_edit && !Entries().Any(IsInline);
            var loadingPage = false;
            var pageFailed = false;
            var progress = BodyText("");
            panel.Children.Add(progress);
            var more = new Button();
            more.Click += (_, _) => _ = LoadPageAsync();
            panel.Children.Add(more);
            search.TextChanged += (_, _) => RenderRows();
            RenderRows();
            if (!initialized)
            {
                _tabs.SelectionChanged += InitializeWhenSelected;
                InitializeWhenSelected(_tabs, null);
            }

            void InitializeWhenSelected(NavigationView sender, NavigationViewSelectionChangedEventArgs? args)
            {
                if (!ReferenceEquals(sender.SelectedItem, sender.MenuItems[Array.IndexOf(_sectionOrder, Skills)])) return;
                sender.SelectionChanged -= InitializeWhenSelected;
                _ = InitializeAsync();
            }

            bool Current() => !_token.IsCancellationRequested && !_window._closed && _window._edition.Profile == profile;
            bool CurrentGateway() => Current() && gateway is not null && gateway == _window._edition.Gateway;
            IEnumerable<JsonObject> Entries() => (tool?["skills"] as JsonArray)?.OfType<JsonObject>() ?? [];
            static bool IsInline(JsonObject entry) => Text(entry["type"]) == "inline";
            static string LocalId(LocalSkill skill) => $"local:{skill.Id:D}";
            string? RemoteId(JsonObject entry) => Text(entry["type"]) == "skill_reference" ? NonEmpty(Text(entry["skill_id"]))
                : origins.TryGetValue(entry, out var origin) && OpenAIShellSkills.TryCentralId(origin.Id, out _, out _) ? origin.Id : null;

            async Task InitializeAsync()
            {
                // Inspect a snapshot of the saved attachments before matching them against either catalog.
                var embedded = Entries().Where(IsInline).ToArray();
                var remoteLoad = _edit && CurrentGateway() ? LoadPageAsync() : Task.CompletedTask;
                try
                {
                    if (_edit)
                        localSkills = profile is null ? _window._guestSkills : await Task.Run(() => _window._state.ReadSkills(profile), _token);
                }
                catch (OperationCanceledException) when (_token.IsCancellationRequested) { }
                catch (Exception error) when (error is ClientFailure or IOException or UnauthorizedAccessException or JsonException)
                { if (Current()) Error(Problem(error)); }

                try
                {
                    foreach (var entry in embedded)
                        if (await Task.Run(() => OpenAIShellSkills.EmbeddedAgentOriginAsync(entry, _token), _token) is { } origin && Current())
                            origins[entry] = origin;
                }
                catch (OperationCanceledException) when (_token.IsCancellationRequested) { }
                initialized = true;
                if (Current()) RenderRows();
                await remoteLoad;
            }

            async Task LoadPageAsync()
            {
                if (gateway is null || !CurrentGateway() || loadingPage || _attachingSkill) return;
                loadingPage = true;
                UpdateStatus();
                try
                {
                    var page = await gateway.ListSkillsAsync(cursor, _token);
                    if (!CurrentGateway()) return;
                    foreach (var item in page.Skills)
                        if (OpenAIShellSkills.TryCentralId(item.Id, out _, out _)) remoteSkills[item.Id] = item;
                    cursor = page.NextCursor is { } next && seenCursors.Add(next) ? next : null;
                    pageFailed = false;
                }
                catch (OperationCanceledException) when (_token.IsCancellationRequested) { }
                catch (Exception error) when (error is ClientFailure or IOException or HttpRequestException or JsonException or OperationCanceledException)
                {
                    if (CurrentGateway()) { pageFailed = true; Error(Problem(error)); }
                }
                finally
                {
                    loadingPage = false;
                    if (CurrentGateway()) RenderRows();
                }
            }

            void ChangeEntry(JsonObject? entry, JsonObject? replacement)
            {
                if (entry?.Parent is JsonArray items)
                {
                    if (replacement is null) items.Remove(entry);
                    else items[items.IndexOf(entry)] = replacement;
                    origins.Remove(entry);
                }
                else if (entry is null && replacement is not null)
                {
                    var target = EnsureTool();
                    if (target["skills"] is not JsonArray list) target["skills"] = list = new();
                    list.Add(replacement);
                }
                Status("");
                RenderRows();
            }

            async Task EmbedAsync(JsonObject? entry, AgentSkillOrigin origin, Func<Task<JsonObject>> prepare, bool remote = false)
            {
                if (_attachingSkill) return;
                _attachingSkill = true;
                Status("");
                RenderRows();
                try
                {
                    var replacement = await prepare();
                    if (!Current() || (remote && !CurrentGateway())) return;
                    origins[replacement] = origin;
                    ChangeEntry(entry, replacement);
                }
                catch (OperationCanceledException) when (_token.IsCancellationRequested) { }
                catch (Exception error) when (error is ClientFailure or IOException or UnauthorizedAccessException or HttpRequestException or JsonException or OperationCanceledException)
                { if (Current()) Error(Problem(error)); }
                finally
                {
                    _attachingSkill = false;
                    if (Current()) RenderRows();
                }
            }

            void RenderRows()
            {
                rows.Children.Clear();
                var saved = Entries().ToArray();
                var matched = new HashSet<JsonObject>(ReferenceEqualityComparer.Instance);
                var combined = new List<SkillRow>();
                foreach (var local in localSkills)
                {
                    var draft = local.Current.Draft;
                    var id = LocalId(local);
                    var entry = saved.FirstOrDefault(entry => IsInline(entry) && !matched.Contains(entry) &&
                        (origins.TryGetValue(entry, out var origin) ? origin.Id == id : Text(entry["name"]) == draft.Name));
                    if (entry is not null) matched.Add(entry);
                    combined.Add(new(NonEmpty(Text(entry?["name"])) ?? draft.Name, draft.Description, entry, Local: local));
                }
                foreach (var item in remoteSkills.Values)
                {
                    var entry = saved.FirstOrDefault(entry => !matched.Contains(entry) && RemoteId(entry) == item.Id);
                    if (entry is not null) matched.Add(entry);
                    combined.Add(new(NonEmpty(Text(entry?["name"])) ?? item.Name, item.Description, entry, RemoteId: item.Id, Remote: item));
                }
                foreach (var entry in saved.Where(entry => !matched.Contains(entry)))
                {
                    var id = RemoteId(entry);
                    var name = NonEmpty(Text(entry["name"])) ?? id ?? NonEmpty(Text(entry["type"])) ?? L.Text(Skills);
                    combined.Add(new(name, Text(entry["description"]), entry, RemoteId: id));
                }
                var term = search.Text.Trim();
                var matches = combined.Where(skill => term.Length == 0 || Match(skill.Name) || Match(skill.Description) || Match(skill.RemoteId))
                    .OrderBy(skill => skill.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
                for (var index = 0; index < matches.Length; index += 2)
                {
                    var pair = Columns(rows, 2);
                    AddColumn(pair, RenderSkill(matches[index]), 0);
                    if (index + 1 < matches.Length) AddColumn(pair, RenderSkill(matches[index + 1]), 1);
                }
                if (matches.Length == 0 && initialized && !loadingPage && !pageFailed)
                    Empty(rows, term.Length > 0 ? "NoAgentSkillsMatchSearch" : _edit ? "NoAvailableAgentSkills" : "NoAgentSkills");
                UpdateStatus();

                bool Match(string? text) => text?.Contains(term, StringComparison.CurrentCultureIgnoreCase) == true;
            }

            void UpdateStatus()
            {
                progress.Text = _attachingSkill ? L.Text("AttachingAgentSkill") : !initialized || loadingPage ? L.Text("AgentSkillsLoading") : "";
                progress.Visibility = progress.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                more.Content = L.Text(pageFailed ? "Retry" : "LoadMore");
                more.IsEnabled = !loadingPage && !_attachingSkill;
                more.Visibility = _edit && CurrentGateway() && (pageFailed || cursor is not null) ? Visibility.Visible : Visibility.Collapsed;
            }

            StackPanel RenderSkill(SkillRow skill)
            {
                var entry = skill.Entry;
                var editable = initialized && !_attachingSkill;
                var toggle = LabelToggle(skill.Name, entry is not null, editable ? ToggleAttachment : null, showHeader: false);
                var column = new StackPanel { MinWidth = 0, Spacing = 4 };
                var title = new TextBlock { Text = skill.Name, TextWrapping = TextWrapping.Wrap, MaxLines = 2,
                    TextTrimming = TextTrimming.CharacterEllipsis };
                ToolTipService.SetToolTip(title, skill.Name);
                column.Children.Add(new SettingsCard { Header = title, Content = toggle, MinWidth = 0 });
                if (entry is null || skill.RemoteId is not { } id) return column;

                var inline = IsInline(entry);
                var canEmbed = CurrentGateway() && OpenAIShellSkills.TryCentralId(id, out _, out _);
                string Version() => inline ? origins.GetValueOrDefault(entry)?.Version ?? "" : Text(entry["version"]);
                var options = Columns(column, 2);
                options.Margin = new(12, 0, 12, 4);
                var attachment = new StackPanel();
                var version = new StackPanel();
                AddColumn(options, attachment, 0);
                AddColumn(options, version, 1);
                var mode = Choice(attachment, "Attachment", inline ? "inline" : "reference",
                    [("reference", L.Text("AgentSkillLink")), ("inline", L.Text("AgentSkillEmbed"))], value =>
                    {
                        if (value == "reference" && inline) ChangeEntry(entry, Reference(id, Version()));
                        else if (value == "inline" && !inline && canEmbed) EmbedRemote(Version());
                    }, enabled: editable);
                if (!inline && !canEmbed && mode?.Items[1] is ComboBoxItem embed) embed.IsEnabled = false;
                var versions = new[] { Version(), skill.Remote?.DefaultVersion, skill.Remote?.LatestVersion }
                    .OfType<string>().Where(value => value.Length > 0 && value != OpenAIShellSkills.Latest).Distinct();
                Choice(version, "Version", Version(), [("", L.Text("Default")), (OpenAIShellSkills.Latest, L.Text("Latest")),
                    ..versions.Select(value => (value, value))], value =>
                    {
                        if (inline && canEmbed) EmbedRemote(value);
                        else if (!inline) Set(entry, "version", NonEmpty(value));
                    }, enabled: editable && (!inline || canEmbed));

                return column;

                void EmbedRemote(string versionValue)
                {
                    var origin = new AgentSkillOrigin(id, NonEmpty(versionValue));
                    _ = EmbedAsync(entry, origin, () => gateway!.EmbedAgentSkillAsync(id, origin.Version, skill.Remote?.LatestVersion, _token), remote: true);
                }

                void ToggleAttachment(bool enabled)
                {
                    if (!enabled) ChangeEntry(entry, null);
                    else if (skill.RemoteId is { } remoteId) ChangeEntry(null, Reference(remoteId, OpenAIShellSkills.Latest));
                    else if (skill.Local is { } local)
                    {
                        var current = local.Current;
                        var origin = new AgentSkillOrigin(LocalId(local), current.Number.ToString(CultureInfo.InvariantCulture));
                        _ = EmbedAsync(null, origin, () => Task.Run(() => OpenAIShellSkills.InlineAgentAsync(current.Draft, origin, _token), _token));
                    }
                }
            }

            static JsonObject Reference(string id, string version)
            {
                var reference = OpenAIShellSkills.Reference(id);
                Set(reference, "version", NonEmpty(version));
                return reference;
            }
        }
    }
}

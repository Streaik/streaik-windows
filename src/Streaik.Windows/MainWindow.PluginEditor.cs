using System.Text;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using Windows.Storage;
using Windows.Storage.Pickers;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private async Task ShowPluginEditorAsync(AgentPluginPackage? initial, string? profile, Func<AgentPluginPackage, Task> save)
    {
        var manifest = initial?.Manifest ?? new AgentPluginManifest("");
        var id = initial?.Data.Id ?? Guid.NewGuid();
        var files = initial?.Data.Files.ToList() ?? [];
        var denied = initial?.Data.DeniedPaths.ToList() ?? [];
        var error = Caption("");
        error.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Assertive);

        var name = PluginField("Name", manifest.Name);
        name.MaxLength = 64;
        var current = manifest.Schema == AgentPluginPackage.ManifestSchema;
        var displayName = PluginField("PluginDisplayName", manifest.DisplayName);
        var privacy = PluginField("PluginPrivacy", manifest.PrivacyPolicyUrl);
        var terms = PluginField("PluginTerms", manifest.TermsOfServiceUrl);
        var uploadIcon = new Button();
        var removeIcon = PluginAction("PluginRemoveIcon", Icon.Delete);
        var iconRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var version = PluginField("Version", manifest.Version);
        var description = PluginField("Description", manifest.Description, multiline: true);
        var homepage = PluginField("PluginHomepage", manifest.Homepage);
        var repository = PluginField("PluginRepository", manifest.Repository);
        var license = PluginField("License", manifest.License);
        var general = PluginPanel(name, version, description, homepage, repository, license);
        if (current)
        {
            general.Children.Insert(1, displayName);
            general.Children.Insert(2, iconRow);
        }
        var authorName = PluginField("PluginAuthorName", manifest.Author?.Name);
        var authorEmail = PluginField("PluginAuthorEmail", manifest.Author?.Email);
        var authorUrl = PluginField("PluginAuthorUrl", manifest.Author?.Url);
        var author = PluginPanel(authorName, authorEmail, authorUrl);
        if (current) { author.Children.Add(privacy); author.Children.Add(terms); }
        var keywords = new List<string>();
        var keywordInput = new TextBox { MinWidth = 0 }.Localize(TextBox.PlaceholderTextProperty, "PluginKeyword")
            .Localize(AutomationProperties.NameProperty, "PluginKeyword");
        var addKeyword = IconButton(L.Ref("PluginAddKeyword"), Icon.Add);
        addKeyword.IsEnabled = false;
        var keywordRows = PluginPanel();
        var keywordPanel = PluginPanel(PluginActionRow(keywordInput, addKeyword), keywordRows);

        var packed = PluginCombo("PluginPackagedSkills");
        var removeSkill = PluginAction("PluginRemoveSkill", Icon.Delete);
        var skillStatus = Caption("");
        var skillPreview = PluginField("PluginSkillManifest", null, multiline: true);
        skillPreview.IsReadOnly = true;
        var shelf = PluginCombo("Skills").Localize(ComboBox.PlaceholderTextProperty, "PluginSelectSkill");
        shelf.IsEnabled = false;
        var addSkill = PluginAction("PluginAddSkill", Icon.Add);
        var moreSkills = new Button { Visibility = Visibility.Collapsed };
        var catalogStatus = SkillsStatus();
        var skills = PluginPanel(shelf, addSkill, moreSkills, catalogStatus, packed, skillStatus, skillPreview, removeSkill);
        SkillDraft[] local = [];
        var remote = new Dictionary<string, CentralSkill>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var gateway = _edition.Gateway;
        string? cursor = null, localError = null, remoteError = null;
        bool loadingLocal = true, loadingRemote = false, loadedRemote = false, embedding = false;

        var destination = PluginField("PluginDestinationFolder", null);
        var list = new ListView { SelectionMode = ListViewSelectionMode.Single, MaxHeight = 225 };
        list.Localize(AutomationProperties.NameProperty, "PluginPackageFiles");
        var download = PluginAction("SaveACopy", Icon.ArrowDownload);
        var removeFile = PluginAction("PluginRemoveFile", Icon.Delete);
        var choose = PluginAction("PluginChooseFiles", Icon.Attach);
        var fileStatus = Caption("");
        var attachments = PluginPanel(list, fileStatus, PluginPanel(download, removeFile), destination, choose);

        var mcp = new PluginMcpForm(initial);
        var sections = new List<(string Label, FrameworkElement Panel)>
        {
            (L.Text("General"), general), (L.Text("PluginAuthor"), author),
            (L.Text("PluginKeywords"), keywordPanel), (L.Text("Skills"), skills),
            (L.Text("ModelContext"), mcp.Panel), (L.Text("Files"), attachments)
        };
        if (initial?.Diagnostics.Count > 0)
        {
            var diagnostics = PluginPanel();
            diagnostics.Children.Add(new TextBlock { Text = string.Join('\n', initial.Diagnostics), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
            sections.Add((L.Text("PluginDiagnostics"), diagnostics));
        }
        var tabs = TopSections(L.Text("PluginSections"), sections.ToArray());
        var body = new Grid { RowSpacing = 4 };
        body.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Place(body, tabs, 0);
        Place(body, error, 1);

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var token = lifetime.Token;
        var busy = false;
        ContentDialog? dialog = null;
        foreach (var keyword in manifest.Keywords ?? []) AppendKeyword(keyword);
        keywordInput.TextChanged += (_, _) => UpdateKeywordAction();
        keywordInput.KeyDown += (_, args) =>
        {
            if (args.Key != global::Windows.System.VirtualKey.Enter) return;
            args.Handled = true;
            if (!busy) AddPendingKeyword();
        };
        addKeyword.Click += (_, _) =>
        {
            if (busy) return;
            AddPendingKeyword();
            keywordInput.Focus(FocusState.Programmatic);
        };
        packed.SelectionChanged += (_, _) => UpdateActions();
        list.SelectionChanged += (_, _) => UpdateActions();
        shelf.SelectionChanged += (_, _) => UpdateActions();
        moreSkills.Click += async (_, _) => { if (!busy) await LoadRemoteSkillsAsync(); };
        addSkill.Click += async (_, _) => await RunPickerAsync(async () =>
        {
            if (shelf.SelectedItem is not ComboBoxItem { Tag: PluginSkillChoice choice }) return;
            if (!CurrentProfile()) throw new ClientFailure(L.Text("PluginLibraryChanged"));
            embedding = choice.Remote is not null;
            UpdateCatalogStatus();
            try
            {
                var selected = choice.Local ?? await DownloadSkillAsync(choice.Remote!);
                token.ThrowIfCancellationRequested();
                if (!CurrentProfile() || (choice.Remote is not null && !CurrentGateway()))
                    throw new ClientFailure(L.Text("PluginLibraryChanged"));
                var prefix = $"skills/{selected.Name}";
                // Replace the packaged copy, leaving the source skill and its library unchanged.
                var next = files.Where(file => !AtOrBelow(file.Path, prefix)).Concat(AgentPluginPackage.SkillFiles(selected)).ToList();
                var nextDenied = denied.Where(path => !AtOrBelow(path, prefix)).ToList();
                ValidateContents(next, nextDenied);
                files = next;
                denied = nextDenied;
                RefreshFiles(selected.Name);
            }
            finally { embedding = false; if (!token.IsCancellationRequested) UpdateCatalogStatus(); }
        });
        removeSkill.Click += (_, _) =>
        {
            if (busy || packed.SelectedItem is not string skill) return;
            var prefix = "skills/" + skill;
            files.RemoveAll(file => AtOrBelow(file.Path, prefix));
            denied.RemoveAll(path => AtOrBelow(path, prefix));
            RefreshFiles();
        };
        removeFile.Click += (_, _) =>
        {
            if (busy || list.SelectedItem is not string path) return;
            files.RemoveAll(file => file.Path == path);
            RefreshFiles(packed.SelectedItem as string);
        };
        uploadIcon.Click += async (_, _) => await RunPickerAsync(async () =>
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
            InitializePluginPicker(picker);
            picker.FileTypeFilter.Add(".png");
            if (await picker.PickSingleFileAsync() is not { } picked) return;
            using var stream = await picked.OpenStreamForReadAsync();
            if (stream.Length > AgentPluginPackage.IconLimit) throw new ClientFailure(L.Text("PluginInvalidIcon"));
            var data = new byte[(int)stream.Length];
            await stream.ReadExactlyAsync(data, token);
            if (await PluginIcon.DecodeAsync(data) is null) throw new ClientFailure(L.Text("PluginInvalidIcon"));
            token.ThrowIfCancellationRequested();
            var proposed = files.Where(file => file.Path != AgentPluginPackage.IconPath || file.Data is null).ToList();
            proposed.Add(new(AgentPluginPackage.IconPath, data));
            var blocked = denied.Where(path => path != AgentPluginPackage.IconPath).ToList();
            ValidateContents(proposed, blocked);
            files = proposed;
            denied = blocked;
            RefreshFiles(packed.SelectedItem as string, AgentPluginPackage.IconPath);
        });
        removeIcon.Click += (_, _) =>
        {
            if (busy) return;
            files.RemoveAll(file => file.Path == AgentPluginPackage.IconPath && file.Data is not null);
            RefreshFiles(packed.SelectedItem as string);
        };
        choose.Click += async (_, _) => await RunPickerAsync(async () =>
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            InitializePluginPicker(picker);
            picker.FileTypeFilter.Add("*");
            var picked = await picker.PickMultipleFilesAsync();
            token.ThrowIfCancellationRequested();
            if (picked.Count == 0) return;
            if (picked.Count > 512) throw new ClientFailure(L.Text("PluginTooManySelectedFiles"));
            var prefix = destination.Text.Trim();
            var proposed = new List<AgentPluginFile>(files);
            var proposedDenied = new List<string>(denied);
            var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long bytes = proposed.Sum(item => (long)(item.Data?.Length ?? 0));
            foreach (var item in picked)
            {
                var path = prefix.Length == 0 ? item.Name : prefix + "/" + item.Name;
                if (IsManagedPluginPath(path)) throw new ClientFailure(L.Text("PluginManagedFile"));
                if (!added.Add(path)) throw new ClientFailure(L.Text("PluginDuplicateSelectedFile"));
                var old = proposed.FirstOrDefault(file => file.Path == path && file.Data is not null);
                if (old is not null) { proposed.Remove(old); bytes -= old.Data!.Length; }
                using var stream = await item.OpenStreamForReadAsync();
                token.ThrowIfCancellationRequested();
                if (stream.Length > AgentPluginPackage.PackageLimit - bytes) throw new ClientFailure(L.Text("PluginFilesTooLarge"));
                var content = new byte[(int)stream.Length];
                await stream.ReadExactlyAsync(content, token);
                proposed.Add(new(path, content));
                proposedDenied.RemoveAll(deniedPath => deniedPath == path);
                bytes += content.Length;
            }
            ValidateContents(proposed, proposedDenied);
            files = proposed;
            denied = proposedDenied;
            RefreshFiles(packed.SelectedItem as string, added.FirstOrDefault());
        });
        download.Click += async (_, _) => await RunPickerAsync(async () =>
        {
            if (list.SelectedItem is not string path || files.FirstOrDefault(file => file.Path == path)?.Data is not { } data) return;
            await SavePluginFileAsync(path, data, token);
        });
        RefreshFiles();

        try
        {
            await ShowSettingsDialogAsync(L.Text("Plugin"), body, 680, 540, modal =>
            {
                dialog = modal;
                modal.Closing += (_, args) => { if (busy && !_closed) args.Cancel = true; };
                modal.CloseButtonText = L.Text("Cancel");
                modal.PrimaryButtonText = L.Text(initial is null ? "Create" : "Save");
                modal.PrimaryButtonClick += async (_, args) =>
                {
                    var deferral = args.GetDeferral();
                    SetBusy(true);
                    SetStatusText(error, null);
                    try
                    {
                        AddPendingKeyword();
                        var nextManifest = ReadForm();
                        if (!AgentPluginPackage.IsName(nextManifest.Name))
                        {
                            SelectSection(0);
                            throw new ClientFailure(L.Text("PluginInvalidName"));
                        }
                        (bool changed, AgentPluginFile? config) = (false, null);
                        try { (changed, config) = mcp.GetChange(denied); }
                        catch (ClientFailure) { SelectSection(4); throw; }
                        var next = files.Where(file => file.Path != AgentPluginPackage.ManifestPath && (!changed || !AtOrBelow(file.Path, AgentPluginPackage.McpPath))).ToList();
                        // Preserve the exact manifest and MCP bytes unless their corresponding fields changed.
                        next.Add(initial is not null && nextManifest == manifest
                            ? initial.Data.Files.First(file => file.Path == AgentPluginPackage.ManifestPath)
                            : AgentPluginPackage.WriteManifest(nextManifest));
                        if (changed && config is not null) next.Add(config);
                        var exclusions = denied.Where(path => !changed || !AtOrBelow(path, AgentPluginPackage.McpPath)).ToArray();
                        var value = await Task.Run(() => AgentPluginPackage.Load(new(id, next.ToArray(), exclusions)), token);
                        await save(value);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { args.Cancel = true; }
                    catch (Exception issue) when (PluginUiError(issue)) { args.Cancel = true; SetStatusText(error, Problem(issue)); }
                    finally { SetBusy(false); deferral.Complete(); }
                };
                _ = LoadLocalSkillsAsync();
                _ = LoadRemoteSkillsAsync();
            });
        }
        finally { lifetime.Cancel(); }

        void SelectSection(int index)
        {
            if (tabs.Children.OfType<NavigationView>().FirstOrDefault() is { } navigation)
                navigation.SelectedItem = navigation.MenuItems[index];
        }

        AgentPluginManifest ReadForm()
        {
            string? Optional(TextBox field, string? original) => field.Text == (original ?? "") ? original : field.Text.Length == 0 ? null : field.Text;
            var a = new AgentPluginAuthor(Optional(authorName, manifest.Author?.Name), Optional(authorEmail, manifest.Author?.Email), Optional(authorUrl, manifest.Author?.Url));
            return new(name.Text.Trim(), Optional(version, manifest.Version), Optional(description, manifest.Description),
                a is { Name: null, Email: null, Url: null } && manifest.Author is null ? null : a,
                Optional(homepage, manifest.Homepage), Optional(repository, manifest.Repository), Optional(license, manifest.License),
                keywords.SequenceEqual(manifest.Keywords ?? [], StringComparer.Ordinal) ? manifest.Keywords : keywords.ToArray(),
                manifest.Extensions, Optional(displayName, manifest.DisplayName), Optional(privacy, manifest.PrivacyPolicyUrl),
                Optional(terms, manifest.TermsOfServiceUrl)) { Schema = manifest.Schema };
        }

        void AppendKeyword(string keyword)
        {
            keywords.Add(keyword);
            var label = BodyText(keyword);
            label.VerticalAlignment = VerticalAlignment.Center;
            var remove = IconButton(L.Ref("Remove", string.IsNullOrWhiteSpace(keyword) ? L.Text("PluginKeyword") : keyword), Icon.Delete);
            var row = PluginActionRow(label, remove);
            remove.Click += (_, _) =>
            {
                if (busy) return;
                keywords.RemoveAt(keywordRows.Children.IndexOf(row));
                keywordRows.Children.Remove(row);
                keywordInput.Focus(FocusState.Programmatic);
            };
            keywordRows.Children.Add(row);
        }

        void AddPendingKeyword()
        {
            var keyword = keywordInput.Text.Trim();
            if (keyword.Length == 0) return;
            AppendKeyword(keyword);
            keywordInput.Text = "";
        }

        void UpdateKeywordAction() => addKeyword.IsEnabled = !busy && !string.IsNullOrWhiteSpace(keywordInput.Text);

        void ValidateContents(List<AgentPluginFile> proposed, List<string> blocked)
        {
            var snapshot = proposed.Where(file => file.Path != AgentPluginPackage.ManifestPath)
                .Append(AgentPluginPackage.WriteManifest(new("draft") { Schema = manifest.Schema })).ToArray();
            AgentPluginPackage.Load(new(id, snapshot, blocked.ToArray()));
        }

        void RefreshFiles(string? selectedSkill = null, string? selectedFile = null)
        {
            if (current)
            {
                var icon = files.FirstOrDefault(file => file.Path == AgentPluginPackage.IconPath)?.Data;
                iconRow.Children.Clear();
                iconRow.Children.Add(PluginIcon.Preview(icon, FluentIconOf(Icon.PlugConnected)));
                uploadIcon.Content = L.Text(icon is null ? "PluginUploadIcon" : "PluginReplaceIcon");
                iconRow.Children.Add(uploadIcon);
                if (icon is not null) iconRow.Children.Add(removeIcon);
            }
            var skillPaths = files.Where(file => file.Data is not null && file.Path.StartsWith("skills/", StringComparison.Ordinal)
                && file.Path.EndsWith("/SKILL.md", StringComparison.Ordinal) && file.Path.Count(c => c == '/') == 2)
                .Select(file => file.Path.Split('/')[1]).Order(StringComparer.Ordinal).ToArray();
            packed.ItemsSource = skillPaths;
            packed.SelectedItem = selectedSkill is not null && skillPaths.Contains(selectedSkill) ? selectedSkill : skillPaths.FirstOrDefault();
            SetStatusText(skillStatus, skillPaths.Length == 0 ? L.Text("PluginNoPackagedSkills") : null);
            var filePaths = files.Where(file => file.Data is not null && !IsManagedPluginPath(file.Path))
                .Select(file => file.Path).Order(StringComparer.Ordinal).ToArray();
            list.ItemsSource = filePaths;
            list.SelectedItem = selectedFile;
            SetStatusText(fileStatus, filePaths.Length == 0 ? L.Text("PluginNoPackageFiles") : null);
            UpdateActions();
        }

        void UpdateActions()
        {
            removeSkill.IsEnabled = !busy && packed.SelectedIndex >= 0;
            removeFile.IsEnabled = download.IsEnabled = !busy && list.SelectedIndex >= 0;
            shelf.IsEnabled = !busy && shelf.Items.Count > 0;
            addSkill.IsEnabled = !busy && shelf.SelectedIndex >= 0;
            moreSkills.IsEnabled = !busy && !loadingRemote;
            choose.IsEnabled = !busy;
            var bytes = packed.SelectedItem is string selected
                ? files.FirstOrDefault(file => file.Path == $"skills/{selected}/SKILL.md")?.Data : null;
            var show = bytes is { Length: <= LocalSkills.ManifestLimit };
            skillPreview.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            skillPreview.Text = show ? Encoding.UTF8.GetString(bytes!) : "";
        }

        void SetBusy(bool value)
        {
            busy = value;
            if (dialog is not null) dialog.IsPrimaryButtonEnabled = !value;
            tabs.IsHitTestVisible = !value;
            keywordInput.IsEnabled = !value;
            UpdateKeywordAction();
            UpdateActions();
        }

        async Task RunPickerAsync(Func<Task> work)
        {
            if (busy || token.IsCancellationRequested) return;
            SetBusy(true);
            SetStatusText(error, null);
            try { await work(); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception issue) when (PluginUiError(issue) || SkillCatalogError(issue)) { SetStatusText(error, Problem(issue)); }
            finally { if (!token.IsCancellationRequested) SetBusy(false); }
        }

        bool CurrentProfile() => !_closed && !_connecting && profile == _edition.Profile;
        bool CurrentGateway() => CurrentProfile() && gateway is not null && ReferenceEquals(gateway, _edition.Gateway);

        async Task<SkillDraft> DownloadSkillAsync(CentralSkill skill)
        {
            if (!CurrentGateway()) throw new ClientFailure(L.Text("PluginLibraryChanged"));
            return await gateway!.ReadSkillManifestAsync(skill.Id, null, token);
        }

        async Task LoadLocalSkillsAsync()
        {
            try
            {
                var result = profile is null ? _guestSkills : await Task.Run(() => _state.ReadSkills(profile), token);
                if (CurrentProfile() && !token.IsCancellationRequested) local = result.Select(item => item.Current.Draft).ToArray();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception issue) when (PluginUiError(issue)) { localError = Problem(issue); }
            finally
            {
                loadingLocal = false;
                if (CurrentProfile() && !token.IsCancellationRequested) RefreshSkillChoices();
            }
        }

        async Task LoadRemoteSkillsAsync()
        {
            if (!CurrentGateway() || loadingRemote || (loadedRemote && cursor is null) || token.IsCancellationRequested) return;
            loadingRemote = true;
            remoteError = null;
            UpdateCatalogStatus();
            try
            {
                var page = await gateway!.ListSkillsAsync(cursor, token);
                if (!CurrentGateway() || token.IsCancellationRequested) return;
                if (page.NextCursor is { } next && !cursors.Add(next)) throw new ClientFailure(L.Text("CouldNotLoadAllSkills"));
                foreach (var entry in page.Skills) remote.TryAdd(entry.Id, entry);
                cursor = page.NextCursor;
                loadedRemote = true;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception issue) when (SkillCatalogError(issue)) { remoteError = L.Text("CouldNotLoadProviderSkills"); }
            finally
            {
                loadingRemote = false;
                if (CurrentProfile() && !token.IsCancellationRequested) RefreshSkillChoices();
            }
        }

        void RefreshSkillChoices()
        {
            var selected = (shelf.SelectedItem as ComboBoxItem)?.Tag as PluginSkillChoice;
            var choices = local.Select(skill => new PluginSkillChoice(skill.Name, skill, null))
                .Concat(remote.Values.Select(skill => new PluginSkillChoice(skill.Name, null, skill)))
                .OrderBy(choice => choice.Name, StringComparer.OrdinalIgnoreCase).ToArray();
            var sharedNames = choices.GroupBy(choice => choice.Name, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            shelf.ItemsSource = choices.Select(choice => new ComboBoxItem
            {
                Content = choice.Remote is { } entry && sharedNames.Contains(choice.Name) ? $"{choice.Name} ({entry.Id})" : choice.Name,
                Tag = choice
            }).ToArray();
            shelf.SelectedIndex = Array.IndexOf(choices, selected);
            UpdateCatalogStatus();
            UpdateActions();
        }

        void UpdateCatalogStatus()
        {
            SetStatusText(catalogStatus, embedding ? L.Text("PluginEmbeddingSkill")
                : loadingLocal || loadingRemote ? L.Text("LoadingSkills")
                : localError ?? remoteError ?? (shelf.Items.Count == 0 ? L.Text("PluginNoAvailableSkills") : null));
            moreSkills.Content = L.Text(remoteError is null ? "LoadMore" : "Retry");
            moreSkills.Visibility = CurrentGateway() && (cursor is not null || remoteError is not null) ? Visibility.Visible : Visibility.Collapsed;
            moreSkills.IsEnabled = !busy && !loadingRemote;
        }
    }

    private sealed record PluginSkillChoice(string Name, SkillDraft? Local, CentralSkill? Remote);

    private static bool SkillCatalogError(Exception issue) => issue is ClientFailure or HttpRequestException or IOException or JsonException or OperationCanceledException;

    private static bool AtOrBelow(string path, string root) => path.Equals(root, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase);

    private static bool IsManagedPluginPath(string path) => AtOrBelow(path, AgentPluginPackage.ManifestPath) || AtOrBelow(path, AgentPluginPackage.McpPath);

    private static StackPanel PluginPanel(params UIElement[] children)
    {
        var panel = new StackPanel { Spacing = 8 };
        foreach (var child in children) panel.Children.Add(child);
        return panel;
    }

    private static Grid PluginActionRow(FrameworkElement value, Button action)
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        action.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(action, 1);
        row.Children.Add(value);
        row.Children.Add(action);
        return row;
    }

    private static TextBox PluginField(string label, string? text, bool multiline = false)
    {
        var box = new TextBox { Text = text ?? "", MinWidth = 0, AcceptsReturn = multiline,
            TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap };
        if (multiline) { box.MinHeight = 78; box.MaxHeight = 210; }
        return box.Localize(TextBox.HeaderProperty, label);
    }

    private static ComboBox PluginCombo(string label) => new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 0 }
        .Localize(ComboBox.HeaderProperty, label);

    private static Button PluginAction(string label, Icon icon)
    {
        var text = BodyText(L.Ref(label));
        return new Button { Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { FluentIconOf(icon), text } } }
            .Localize(AutomationProperties.NameProperty, label);
    }
}

using System.Text;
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
    private async Task ShowPluginEditorAsync(AgentPluginPackage? initial, bool readOnly, string? profile, Func<AgentPluginPackage, Task> save)
    {
        var manifest = initial?.Manifest ?? new AgentPluginManifest("");
        var id = initial?.Data.Id ?? Guid.NewGuid();
        var files = initial?.Data.Files.ToList() ?? [];
        var denied = initial?.Data.DeniedPaths.ToList() ?? [];
        var error = Caption("");
        error.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Assertive);

        var name = PluginField("Name", manifest.Name, readOnly);
        if (!readOnly) name.MaxLength = 64;
        var version = PluginField("Version", manifest.Version, readOnly);
        var description = PluginField("Description", manifest.Description, readOnly, multiline: true);
        var homepage = PluginField("PluginHomepage", manifest.Homepage, readOnly);
        var repository = PluginField("PluginRepository", manifest.Repository, readOnly);
        var license = PluginField("License", manifest.License, readOnly);
        var general = PluginPanel(name, version, description, homepage, repository, license);
        var authorName = PluginField("PluginAuthorName", manifest.Author?.Name, readOnly);
        var authorEmail = PluginField("PluginAuthorEmail", manifest.Author?.Email, readOnly);
        var authorUrl = PluginField("PluginAuthorUrl", manifest.Author?.Url, readOnly);
        var author = PluginPanel(authorName, authorEmail, authorUrl);
        var keywords = PluginField("PluginKeywordsPerLine", string.Join('\n', manifest.Keywords ?? []), readOnly, multiline: true);
        var originalKeywords = keywords.Text;

        var packed = PluginCombo("PluginPackagedSkills");
        var removeSkill = PluginAction("PluginRemoveSkill", Icon.Delete);
        var skillStatus = Caption("");
        var skillPreview = PluginField("PluginSkillManifest", null, readOnly: true, multiline: true);
        var skills = PluginPanel(packed, skillPreview, skillStatus);
        var shelf = PluginCombo("PluginLocalSkill");
        var revisions = PluginCombo("PluginSkillVersion");
        var addSkill = PluginAction("PluginAddSkill", Icon.Add);
        IReadOnlyList<LocalSkill> local = [];
        if (!readOnly)
        {
            skills.Children.Add(removeSkill);
            skills.Children.Add(shelf);
            skills.Children.Add(revisions);
            skills.Children.Add(addSkill);
        }

        var destination = PluginField("PluginDestinationFolder", null, readOnly: false);
        var list = new ListView { SelectionMode = ListViewSelectionMode.Single, MaxHeight = 225 };
        list.Localize(AutomationProperties.NameProperty, "PluginPackageFiles");
        var download = PluginAction("SaveACopy", Icon.ArrowDownload);
        var removeFile = PluginAction("PluginRemoveFile", Icon.Delete);
        var choose = PluginAction("PluginChooseFiles", Icon.Attach);
        var fileStatus = Caption("");
        var attachments = PluginPanel(list, fileStatus, readOnly ? PluginPanel(download) : PluginPanel(download, removeFile));
        if (!readOnly)
        {
            attachments.Children.Add(destination);
            attachments.Children.Add(choose);
        }

        var mcp = new PluginMcpForm(initial, readOnly);
        var sections = new List<(string Label, FrameworkElement Panel)>
        {
            (L.Text("General"), general), (L.Text("PluginAuthor"), author),
            (L.Text("PluginKeywords"), PluginPanel(keywords)), (L.Text("Skills"), skills),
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
        packed.SelectionChanged += (_, _) => UpdateActions();
        list.SelectionChanged += (_, _) => UpdateActions();
        shelf.SelectionChanged += (_, _) =>
        {
            if (shelf.SelectedIndex < 0 || shelf.SelectedIndex >= local.Count) { revisions.ItemsSource = Array.Empty<int>(); return; }
            var skill = local[shelf.SelectedIndex];
            revisions.ItemsSource = skill.Versions.Select(revision => revision.Number).OrderDescending().ToArray();
            revisions.SelectedItem = skill.DefaultVersion;
            UpdateActions();
        };
        revisions.SelectionChanged += (_, _) => UpdateActions();
        addSkill.Click += (_, _) =>
        {
            if (busy || shelf.SelectedIndex < 0 || shelf.SelectedIndex >= local.Count || revisions.SelectedItem is not int revision) return;
            var selected = local[shelf.SelectedIndex].Versions.First(item => item.Number == revision).Draft;
            try
            {
                var prefix = $"skills/{selected.Name}";
                // Picking a new revision of the same skill replaces its packaged copy, not the local skill.
                var next = files.Where(file => !AtOrBelow(file.Path, prefix)).Concat(AgentPluginPackage.SkillFiles(selected)).ToList();
                var nextDenied = denied.Where(path => !AtOrBelow(path, prefix)).ToList();
                ValidateContents(next, nextDenied);
                files = next;
                denied = nextDenied;
                RefreshFiles(selected.Name);
                SetStatusText(error, null);
            }
            catch (ClientFailure issue) { SetStatusText(error, issue.Message); }
        };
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
            var fileName = Path.GetFileName(path);
            var extension = Path.GetExtension(fileName);
            var picker = new FileSavePicker { SuggestedStartLocation = PickerLocationId.Downloads,
                SuggestedFileName = extension.Length == 0 ? fileName : Path.GetFileNameWithoutExtension(fileName) };
            InitializePluginPicker(picker);
            picker.FileTypeChoices.Add(L.Text("Files"), [extension.Length == 0 ? ".bin" : extension]);
            if (await picker.PickSaveFileAsync() is not { } target) return;
            token.ThrowIfCancellationRequested();
            await FileIO.WriteBytesAsync(target, data);
        });
        RefreshFiles();

        try
        {
            await ShowSettingsDialogAsync(readOnly ? manifest.Name : L.Text(initial is null ? "CreatePlugin" : "EditPlugin"), body, 680, 540, modal =>
            {
                dialog = modal;
                modal.Closing += (_, args) => { if (busy && !_closed) args.Cancel = true; };
                if (readOnly) return;
                modal.CloseButtonText = L.Text("Cancel");
                modal.PrimaryButtonText = L.Text(initial is null ? "Create" : "Save");
                modal.PrimaryButtonClick += async (_, args) =>
                {
                    var deferral = args.GetDeferral();
                    SetBusy(true);
                    SetStatusText(error, null);
                    try
                    {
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
                _ = LoadSkillShelfAsync();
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
                keywords.Text == originalKeywords ? manifest.Keywords : keywords.Text.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries),
                manifest.Extensions);
        }

        void ValidateContents(List<AgentPluginFile> proposed, List<string> blocked)
        {
            var snapshot = proposed.Where(file => file.Path != AgentPluginPackage.ManifestPath)
                .Append(AgentPluginPackage.WriteManifest(new("draft"))).ToArray();
            AgentPluginPackage.Load(new(id, snapshot, blocked.ToArray()));
        }

        void RefreshFiles(string? selectedSkill = null, string? selectedFile = null)
        {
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
            addSkill.IsEnabled = !busy && shelf.SelectedIndex >= 0 && revisions.SelectedIndex >= 0;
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
            UpdateActions();
        }

        async Task RunPickerAsync(Func<Task> work)
        {
            if (busy || token.IsCancellationRequested) return;
            SetBusy(true);
            SetStatusText(error, null);
            try { await work(); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception issue) when (PluginUiError(issue)) { SetStatusText(error, Problem(issue)); }
            finally { if (!token.IsCancellationRequested) SetBusy(false); }
        }

        async Task LoadSkillShelfAsync()
        {
            try
            {
                var result = profile is null ? _guestSkills : await Task.Run(() => _state.ReadSkills(profile), token);
                if (token.IsCancellationRequested) return;
                local = result.OrderBy(item => item.Current.Draft.Name, StringComparer.Ordinal).ToArray();
                shelf.ItemsSource = local.Select(item => item.Current.Draft.Name).ToArray();
                shelf.SelectedIndex = local.Count > 0 ? 0 : -1;
                shelf.IsEnabled = revisions.IsEnabled = local.Count > 0;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception issue) when (PluginUiError(issue)) { if (!token.IsCancellationRequested) SetStatusText(error, Problem(issue)); }
        }
    }

    private static bool AtOrBelow(string path, string root) => path.Equals(root, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase);

    private static bool IsManagedPluginPath(string path) => AtOrBelow(path, AgentPluginPackage.ManifestPath) || AtOrBelow(path, AgentPluginPackage.McpPath);

    private static StackPanel PluginPanel(params UIElement[] children)
    {
        var panel = new StackPanel { Spacing = 8 };
        foreach (var child in children) panel.Children.Add(child);
        return panel;
    }

    private static TextBox PluginField(string label, string? text, bool readOnly, bool multiline = false)
    {
        var box = new TextBox { Text = text ?? "", IsReadOnly = readOnly, MinWidth = 0, AcceptsReturn = multiline,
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

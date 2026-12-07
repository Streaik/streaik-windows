using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using Windows.Storage;
using Windows.Storage.Pickers;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private delegate Task<IReadOnlyList<LocalSkill>> ChangeSkills(Func<IReadOnlyList<LocalSkill>, LocalSkill[]> change);

    private async Task<bool> ShowSkillEditorAsync(LocalSkill? skill, ChangeSkills change)
    {
        var draft = skill?.Current.Draft;
        var files = draft?.Files ?? [];
        var name = SkillField(L.Text("Name"), draft?.Name, "e.g. weekly-digest", 64);
        var description = SkillField(L.Text("Description"), draft?.Description, L.Text("DescribeWhatTheSkillDoesAndWhenToUseIt"), 0, linesHeight: 96);
        var license = SkillField("License (optional)", draft?.License, "e.g. MIT");
        var compatibility = SkillField("Compatibility (optional)", draft?.Compatibility, "e.g. Requires internet access");
        var tools = SkillField("Allowed tools (optional)", draft?.AllowedTools, "e.g. Read Search");
        var instructions = SkillField("Markdown instructions", draft?.Instructions, "Add the steps, examples, and guidance for this skill", 0, linesHeight: 260);
        var general = new StackPanel { Spacing = 10 };
        var markdown = new StackPanel { Spacing = 8 };
        if (skill is not null) general.Children.Add(BodyText(L.Ref("EditingTheDefaultVersionSavingCreatesANewVersion", skill.DefaultVersion)));
        foreach (var field in new[] { name, description, license, compatibility, tools }) general.Children.Add(field);
        markdown.Children.Add(instructions);

        var resourceRows = new StackPanel { Spacing = 6 };
        var filePanel = new StackPanel { Spacing = 10 };
        filePanel.Children.Add(BodyText(L.Ref("AddReferenceFilesUsingPathsRelativeToTheSkillFolderFilesAreStored")));
        filePanel.Children.Add(resourceRows);
        var choose = new Button().Localize(ContentControl.ContentProperty, "ChooseFile");
        var path = SkillField(L.Text("ResourcePath"), null, "e.g. references/guide.md", 512);
        var add = new Button {  IsEnabled = false }.Localize(ContentControl.ContentProperty, "AddOrReplaceFile");
        var pickedName = SkillsStatus();
        foreach (var element in new FrameworkElement[] { choose, pickedName, path, add }) filePanel.Children.Add(element);
        var status = SkillsStatus();
        var tabs = TopSections(L.Text("SkillEditor"), [("General", general), ("SKILL.md", markdown), ("Files", filePanel)]);
        var body = SkillDialogBody(status, tabs);
        ContentDialog? dialog = null;
        StorageFile? selectedFile = null;
        var busy = false;
        var saved = false;
        UpdateFiles();
        choose.Click += async (_, _) =>
        {
            if (busy) return;
            SetBusy(true);
            SetStatusText(status, null);
            try
            {
                var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
                picker.FileTypeFilter.Add("*");
                if (await picker.PickSingleFileAsync() is { } file)
                {
                    selectedFile = file;
                    SetStatusText(pickedName, file.Name);
                    path.Text = file.Name;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException)
            { SetStatusText(status, "Windows could not open the file picker."); }
            finally { SetBusy(false); }
        };
        add.Click += async (_, _) =>
        {
            if (busy || selectedFile is not { } file) return;
            SetBusy(true);
            SetStatusText(status, null);
            try
            {
                var relative = LocalSkills.ResourcePath(path.Text);
                using var stream = await file.OpenStreamForReadAsync();
                if (stream.Length > LocalSkills.BundleLimit) throw new ClientFailure("A skill file cannot exceed 16 MiB.");
                var bytes = new byte[(int)stream.Length];
                await stream.ReadExactlyAsync(bytes);
                var updated = files.Where(item => !item.Path.Equals(relative, StringComparison.OrdinalIgnoreCase))
                    .Append(new SkillResource(relative, bytes)).ToArray();
                LocalSkills.ValidateResources(updated);
                files = updated;
                selectedFile = null;
                path.Text = "";
                SetStatusText(pickedName, null);
                UpdateFiles();
            }
            catch (Exception error) when (error is ClientFailure or IOException or UnauthorizedAccessException or COMException)
            { SetStatusText(status, SkillProblem(error, "read")); }
            finally { SetBusy(false); }
        };

        await ShowSettingsDialogAsync(skill is null ? L.Text("CreateSkill") : L.Text("EditSkill"), body, 660, 460, modal =>
        {
            dialog = modal;
            modal.PrimaryButtonText = skill is null ? L.Text("Create") : L.Text("SaveNewVersion");
            modal.CloseButtonText = L.Text("Cancel");
            modal.Closing += (_, args) => args.Cancel = busy;
            modal.PrimaryButtonClick += async (_, args) =>
            {
                var deferral = args.GetDeferral();
                SetBusy(true);
                SetStatusText(status, null);
                try
                {
                    var updated = new SkillDraft(name.Text, description.Text, instructions.Text, license.Text, compatibility.Text, tools.Text, files)
                        { Metadata = draft?.Metadata };
                    await change(skills => LocalSkills.SaveVersion(skills, updated, skill?.Id));
                    saved = true;
                }
                catch (Exception error) when (error is ClientFailure or IOException or UnauthorizedAccessException)
                {
                    args.Cancel = true;
                    SetStatusText(status, SkillProblem(error, "save"));
                }
                finally { SetBusy(false); deferral.Complete(); }
            };
        });
        return saved;

        void SetBusy(bool value)
        {
            busy = value;
            if (dialog is not null) dialog.IsPrimaryButtonEnabled = !value;
            choose.IsEnabled = !value;
            path.IsEnabled = !value;
            add.IsEnabled = !value && selectedFile is not null;
        }

        void UpdateFiles()
        {
            resourceRows.Children.Clear();
            foreach (var file in files.OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase))
            {
                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                row.Children.Add(BodyText(FileLabel(file)));
                var remove = IconButton(L.Ref("Remove", file.Path), Icon.Delete, (_, _) =>
                {
                    if (busy) return;
                    files = files.Where(item => item != file).ToArray();
                    UpdateFiles();
                });
                Grid.SetColumn(remove, 1);
                row.Children.Add(remove);
                resourceRows.Children.Add(row);
            }
            if (files.Length == 0) resourceRows.Children.Add(BodyText(L.Ref("NoResourceFilesYet")));
        }
    }

    private Task ShowLocalSkillDetailsAsync(LocalSkill initial, ChangeSkills change)
    {
        if (!CanShowSettings) return Task.CompletedTask;
        var skill = initial;
        var general = SettingsPanel(L.Ref("General"));
        var versions = SettingsPanel(L.Ref("Versions"));
        var manifest = SettingsPanel("SKILL.md");
        var select = SkillVersionSelector();
        var versionInfo = BodyText("");
        var setDefault = new Button().Localize(ContentControl.ContentProperty, "SetAsDefault");
        var status = SkillsStatus();
        ContentDialog? dialog = null;
        var busy = false;

        versions.Children.Add(select);
        versions.Children.Add(versionInfo);
        versions.Children.Add(setDefault);
        var tabs = SkillDetailSections(general, versions, manifest);
        select.SelectionChanged += (_, _) => { SetStatusText(status, null); RenderSelected(); };
        Populate(skill.DefaultVersion);

        setDefault.Click += async (_, _) =>
        {
            if (busy || select.SelectedItem is not ComboBoxItem { Tag: SkillVersion version }) return;
            busy = true;
            setDefault.IsEnabled = select.IsEnabled = false;
            SetStatusText(status, null);
            try
            {
                var updated = await change(skills => LocalSkills.SetDefault(skills, initial.Id, version.Number));
                skill = updated.Single(item => item.Id == initial.Id);
                Populate(version.Number);
                SetStatusText(status, L.Text("VersionIsNowTheDefault", version.Number));
            }
            catch (Exception error) when (error is ClientFailure or IOException or UnauthorizedAccessException)
            { SetStatusText(status, SkillProblem(error, "save")); }
            finally { busy = false; select.IsEnabled = true; RenderSelected(); }
        };

        return ShowSettingsDialogAsync(initial.Current.Draft.Name, SkillDialogBody(status, tabs), 720, 460, modal =>
        {
            dialog = modal;
            modal.Closing += (_, args) => args.Cancel = busy;
        });

        void Populate(int selected)
        {
            select.Items.Clear();
            foreach (var version in skill.Versions.OrderByDescending(version => version.Number))
            {
                var label = $"Version {version.Number}" + (version.Number == skill.DefaultVersion ? " (default)" : "");
                select.Items.Add(new ComboBoxItem { Content = label, Tag = version });
            }
            select.SelectedItem = select.Items.OfType<ComboBoxItem>().First(item => ((SkillVersion)item.Tag).Number == selected);
        }

        void RenderSelected()
        {
            if (select.SelectedItem is not ComboBoxItem { Tag: SkillVersion version }) return;
            var draft = version.Draft;
            if (dialog is not null) dialog.Title = draft.Name;
            general.Children.Clear();
            SkillDetailField(general, L.Text("Description"), draft.Description);
            SkillDetailField(general, L.Text("License"), draft.License);
            SkillDetailField(general, L.Text("Compatibility"), draft.Compatibility);
            SkillDetailField(general, L.Text("AllowedTools"), draft.AllowedTools);
            if (draft.Metadata is { Count: > 0 } metadata)
                SkillDetailField(general, L.Text("Metadata"), string.Join('\n', metadata.Select(field => $"{field.Key}: {field.Value}")));
            manifest.Children.Clear();
            AddManifestPreview(manifest, draft);
            versionInfo.Text = L.Text("SavedG", version.Created.ToLocalTime());
            setDefault.IsEnabled = !busy && version.Number != skill.DefaultVersion;
        }
    }

    private Task DeleteSkillAsync(LocalSkill skill, ChangeSkills change)
    {
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(BodyText(L.Ref("DeleteTheLocalSkillAndAllItsVersions", skill.Current.Draft.Name)));
        var status = SkillsStatus();
        body.Children.Add(status);
        var busy = false;
        return ShowSettingsDialogAsync(L.Text("DeleteSkill"), SettingsScroll(body), 440, 100, dialog =>
        {
            dialog.PrimaryButtonText = L.Text("Deletef6fdb");
            dialog.CloseButtonText = L.Text("Cancel");
            dialog.DefaultButton = ContentDialogButton.Close;
            dialog.Closing += (_, args) => args.Cancel = busy;
            dialog.PrimaryButtonClick += async (_, args) =>
            {
                var deferral = args.GetDeferral();
                busy = true;
                try { await change(skills => LocalSkills.Delete(skills, skill.Id)); }
                catch (Exception error) when (error is ClientFailure or IOException or UnauthorizedAccessException)
                { args.Cancel = true; SetStatusText(status, SkillProblem(error, "delete")); }
                finally { busy = false; deferral.Complete(); }
            };
        });
    }

    private static TextBox SkillField(string label, string? value, string placeholder, int limit = 0, int linesHeight = 0)
    {
        var box = new TextBox { Header = label, Text = value ?? "", PlaceholderText = placeholder, MaxLength = limit, MinWidth = 0 };
        AutomationProperties.SetName(box, label);
        if (linesHeight > 0)
        {
            box.Height = linesHeight;
            box.AcceptsReturn = true;
            box.TextWrapping = TextWrapping.Wrap;
            ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Auto);
        }
        return box;
    }

    private static Grid SkillDialogBody(TextBlock status, FrameworkElement tabs)
    {
        var body = new Grid { RowSpacing = 8 };
        body.RowDefinitions.Add(new() { Height = GridLength.Auto });
        body.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        SetStatusText(status, null);
        Place(body, status, 0);
        Place(body, tabs, 1);
        return body;
    }

    private static string FileLabel(SkillResource file) => $"{file.Path} ({file.Data.Length:N0} bytes)";
}

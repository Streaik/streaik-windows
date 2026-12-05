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
        var name = SkillField("Name", draft?.Name, "e.g. weekly-digest", 64);
        var description = SkillField("Description", draft?.Description, "Describe what the skill does and when to use it", 0, linesHeight: 96);
        var license = SkillField("License (optional)", draft?.License, "e.g. MIT");
        var compatibility = SkillField("Compatibility (optional)", draft?.Compatibility, "e.g. Requires internet access");
        var tools = SkillField("Allowed tools (optional)", draft?.AllowedTools, "e.g. Read Search");
        var instructions = SkillField("Markdown instructions", draft?.Instructions, "Add the steps, examples, and guidance for this skill", 0, linesHeight: 260);
        var general = new StackPanel { Spacing = 10 };
        var markdown = new StackPanel { Spacing = 8 };
        if (skill is not null) general.Children.Add(BodyText($"Editing the default (version {skill.DefaultVersion}). Saving creates a new version."));
        foreach (var field in new[] { name, description, license, compatibility, tools }) general.Children.Add(field);
        markdown.Children.Add(instructions);

        var resourceRows = new StackPanel { Spacing = 6 };
        var filePanel = new StackPanel { Spacing = 10 };
        filePanel.Children.Add(BodyText("Add reference files using paths relative to the skill folder. Files are stored with the skill, not run by Windows."));
        filePanel.Children.Add(resourceRows);
        var choose = new Button { Content = "Choose file…" };
        var path = SkillField("Resource path", null, "e.g. references/guide.md", 512);
        var add = new Button { Content = "Add or replace file", IsEnabled = false };
        var pickedName = SkillsStatus();
        foreach (var element in new FrameworkElement[] { choose, pickedName, path, add }) filePanel.Children.Add(element);
        var status = SkillsStatus();
        var tabs = NativeTabs("Skill editor");
        AddTab(tabs, "General", SettingsScroll(general));
        AddTab(tabs, "SKILL.md", SettingsScroll(markdown));
        AddTab(tabs, "Files", SettingsScroll(filePanel));
        tabs.SelectedIndex = 0;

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

        await ShowSettingsDialogAsync(skill is null ? "Create skill" : "Edit skill", body, 660, 460, modal =>
        {
            dialog = modal;
            modal.PrimaryButtonText = skill is null ? "Create" : "Save new version";
            modal.CloseButtonText = "Cancel";
            modal.Closing += (_, args) => args.Cancel = busy;
            modal.PrimaryButtonClick += async (_, args) =>
            {
                var deferral = args.GetDeferral();
                SetBusy(true);
                SetStatusText(status, null);
                try
                {
                    var updated = new SkillDraft(name.Text, description.Text, instructions.Text, license.Text, compatibility.Text, tools.Text, files);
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
                var remove = IconButton($"Remove {file.Path}", Icon.Delete, (_, _) =>
                {
                    if (busy) return;
                    files = files.Where(item => item != file).ToArray();
                    UpdateFiles();
                });
                Grid.SetColumn(remove, 1);
                row.Children.Add(remove);
                resourceRows.Children.Add(row);
            }
            if (files.Length == 0) resourceRows.Children.Add(BodyText("No resource files yet."));
        }
    }

    private Task ShowLocalSkillDetailsAsync(LocalSkill initial, ChangeSkills change)
    {
        var skill = initial;
        var general = new StackPanel { Spacing = 10 };
        var markdown = new StackPanel { Spacing = 8 };
        var resources = new StackPanel { Spacing = 8 };
        var versions = new StackPanel { Spacing = 10 };
        var select = new ComboBox { Header = "Version", HorizontalAlignment = HorizontalAlignment.Stretch };
        var versionInfo = BodyText("");
        var setDefault = new Button { Content = "Make default" };
        var status = SkillsStatus();
        var tabs = NativeTabs("Local skill details");
        var busy = false;

        versions.Children.Add(select);
        versions.Children.Add(versionInfo);
        versions.Children.Add(setDefault);
        AddTab(tabs, "General", SettingsScroll(general));
        AddTab(tabs, "SKILL.md", SettingsScroll(markdown));
        AddTab(tabs, "Files", SettingsScroll(resources));
        AddTab(tabs, "Versions", SettingsScroll(versions));
        tabs.SelectedIndex = 0;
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
                SetStatusText(status, $"Version {version.Number} is now the default.");
            }
            catch (Exception error) when (error is ClientFailure or IOException or UnauthorizedAccessException)
            { SetStatusText(status, SkillProblem(error, "save")); }
            finally { busy = false; select.IsEnabled = true; RenderSelected(); }
        };

        return ShowSettingsDialogAsync(initial.Current.Draft.Name, SkillDialogBody(status, tabs), 660, 430,
            modal => modal.Closing += (_, args) => args.Cancel = busy);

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
            general.Children.Clear(); markdown.Children.Clear(); resources.Children.Clear();
            Detail(general, "Name", draft.Name);
            Detail(general, "Description", draft.Description);
            Detail(general, "License", draft.License);
            Detail(general, "Compatibility", draft.Compatibility);
            Detail(general, "Allowed tools", draft.AllowedTools);
            Detail(markdown, "Markdown instructions", draft.Instructions.Length == 0 ? "No instructions." : draft.Instructions);
            foreach (var file in draft.Files.OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase))
            {
                var text = BodyText(FileLabel(file));
                text.IsTextSelectionEnabled = true;
                resources.Children.Add(text);
            }
            if (draft.Files.Length == 0) resources.Children.Add(BodyText("No resource files in this version."));
            versionInfo.Text = $"Saved {version.Created.ToLocalTime():g}";
            setDefault.IsEnabled = !busy && version.Number != skill.DefaultVersion;
        }
    }

    private Task DeleteSkillAsync(LocalSkill skill, ChangeSkills change)
    {
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(BodyText($"Delete the local skill “{skill.Current.Draft.Name}” and all its versions?"));
        var status = SkillsStatus();
        body.Children.Add(status);
        var busy = false;
        return ShowSettingsDialogAsync("Delete skill", SettingsScroll(body), 440, 100, dialog =>
        {
            dialog.PrimaryButtonText = "Delete";
            dialog.CloseButtonText = "Cancel";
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

    private static Grid SkillDialogBody(TextBlock status, TabView tabs)
    {
        var body = new Grid { RowSpacing = 8 };
        body.RowDefinitions.Add(new() { Height = GridLength.Auto });
        body.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        SetStatusText(status, null);
        Place(body, status, 0);
        Place(body, tabs, 1);
        return body;
    }

    private static void Detail(Panel panel, string label, string value)
    {
        if (value.Length == 0) return;
        var text = BodyText(value);
        text.IsTextSelectionEnabled = true;
        panel.Children.Add(Section(label));
        panel.Children.Add(text);
    }

    private static string FileLabel(SkillResource file) => $"{file.Path} · {file.Data.Length:N0} bytes";
}

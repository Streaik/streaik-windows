using System.Text;
using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Streaik.Client;
using Windows.Storage;
using Windows.Storage.Pickers;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private async Task ShowPluginDetailsAsync(AgentPluginPackage package)
    {
        var manifest = package.Manifest;
        var general = PluginPanel(Caption(L.Text("PluginComponentCounts", package.Skills.Count, package.Servers.Count)));
        if (manifest.Title != manifest.Name) Field(general, "Name", manifest.Name);
        Field(general, "Description", manifest.Description);
        Field(general, "Version", manifest.Version);
        Field(general, "License", manifest.License);
        Field(general, "PluginHomepage", manifest.Homepage);
        Field(general, "PluginRepository", manifest.Repository);
        Field(general, "PluginPrivacy", manifest.PrivacyPolicyUrl);
        Field(general, "PluginTerms", manifest.TermsOfServiceUrl);
        Field(general, "PluginKeywords", manifest.Keywords is { } keywords ? string.Join(" · ", keywords.Where(keyword => !string.IsNullOrWhiteSpace(keyword))) : null);

        var author = PluginPanel();
        Field(author, "PluginAuthorName", manifest.Author?.Name);
        Field(author, "PluginAuthorEmail", manifest.Author?.Email);
        Field(author, "PluginAuthorUrl", manifest.Author?.Url);
        var sections = new List<(string Label, FrameworkElement Panel)> { (L.Text("General"), general) };
        if (author.Children.Count > 0) sections.Add((L.Text("PluginAuthor"), author));

        var files = package.Data.Files.Where(file => file.Data is not null)
            .ToDictionary(file => file.Path, file => file.Data!, StringComparer.Ordinal);
        if (package.Skills.Count > 0)
        {
            var selector = PluginCombo("PluginPackagedSkills");
            var text = ReadOnlyText("");
            text.FontFamily = new FontFamily("Cascadia Mono, Consolas");
            text.Localize(AutomationProperties.NameProperty, "SKILLMdContents");
            var preview = new SettingsCard { Header = "SKILL.md", Content = text, ContentAlignment = ContentAlignment.Vertical };
            selector.SelectionChanged += (_, _) =>
            {
                if (selector.SelectedItem is string skill) text.Text = Encoding.UTF8.GetString(files[$"skills/{skill}/SKILL.md"]);
            };
            selector.ItemsSource = package.Skills;
            selector.SelectedIndex = 0;
            sections.Add((L.Text("Skills"), PluginPanel(selector, preview)));
        }

        if (package.Servers.Count > 0)
        {
            var selector = PluginCombo("PluginMcpServers");
            var preview = new SettingsCard { ContentAlignment = ContentAlignment.Vertical };
            selector.SelectionChanged += (_, _) =>
            {
                if (selector.SelectedIndex < 0) return;
                var server = package.Servers[selector.SelectedIndex];
                preview.Header = server.Transport;
                preview.Content = JsonViewer.ForValue(server.Configuration, server.Name);
            };
            selector.ItemsSource = package.Servers.Select(server => server.Name).ToArray();
            selector.SelectedIndex = 0;
            sections.Add((L.Text("ModelContext"), PluginPanel(selector, preview)));
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var token = lifetime.Token;
        var busy = false;
        var paths = files.Keys.Where(path => !IsManagedPluginPath(path)).Order(StringComparer.Ordinal).ToArray();
        if (paths.Length > 0)
        {
            var list = new ListView { SelectionMode = ListViewSelectionMode.Single, ItemsSource = paths, MaxHeight = 300 }
                .Localize(AutomationProperties.NameProperty, "PluginPackageFiles");
            var download = PluginAction("SaveACopy", Icon.ArrowDownload);
            var status = SkillsStatus();
            download.IsEnabled = false;
            list.SelectionChanged += (_, _) => download.IsEnabled = !busy && list.SelectedIndex >= 0;
            download.Click += async (_, _) =>
            {
                if (busy || list.SelectedItem is not string path) return;
                busy = true;
                download.IsEnabled = false;
                SetStatusText(status, null);
                try { await SavePluginFileAsync(path, files[path], token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception error) when (PluginUiError(error)) { SetStatusText(status, Problem(error)); }
                finally { busy = false; download.IsEnabled = list.SelectedIndex >= 0; }
            };
            sections.Add((L.Text("Files"), PluginPanel(list, download, status)));
        }

        if (package.Diagnostics.Count > 0)
            sections.Add((L.Text("PluginDiagnostics"), PluginPanel(ReadOnlyText(string.Join('\n', package.Diagnostics)))));

        try
        {
            await ShowSettingsDialogAsync(manifest.Title, TopSections(L.Text("PluginSections"), sections.ToArray()), 680, 500,
                modal => modal.Closing += (_, args) => { if (busy && !_closed) args.Cancel = true; });
        }
        finally { lifetime.Cancel(); }

        static void Field(Panel panel, string label, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
                panel.Children.Add(new SettingsCard { Header = L.Text(label), Content = ReadOnlyText(value), ContentAlignment = ContentAlignment.Vertical });
        }
    }

    private async Task SavePluginFileAsync(string path, byte[] data, CancellationToken token)
    {
        var fileName = Path.GetFileName(path);
        var extension = Path.GetExtension(fileName);
        var picker = new FileSavePicker { SuggestedStartLocation = PickerLocationId.Downloads,
            SuggestedFileName = extension.Length == 0 ? fileName : Path.GetFileNameWithoutExtension(fileName) };
        InitializePluginPicker(picker);
        picker.FileTypeChoices.Add(L.Text("Files"), [extension.Length == 0 ? ".bin" : extension]);
        if (await picker.PickSaveFileAsync() is not { } target) return;
        token.ThrowIfCancellationRequested();
        await FileIO.WriteBytesAsync(target, data);
    }
}

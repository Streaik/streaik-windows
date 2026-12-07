using System.Text.Json;
using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Streaik.Client;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private async Task ShowCentralSkillDetailsAsync(CentralSkill skill, string? provider, StreaikApi? gateway)
    {
        if (!CanShowSettings || gateway is null || gateway != _edition.Gateway || _connecting) return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var token = request.Token;
        CancellationTokenSource? previewRequest = null;
        var general = SettingsPanel(L.Ref("General"));
        var versions = SettingsPanel(L.Ref("Versions"));
        var manifest = SettingsPanel("SKILL.md");
        var select = SkillVersionSelector();
        var versionStatus = SkillsStatus();
        var description = SkillsStatus();
        var more = new Button { Visibility = Visibility.Collapsed };
        var preview = new Button().Localize(ContentControl.ContentProperty, "LoadSKILLMd");
        var previewStatus = SkillsStatus();
        var previewPanel = SettingsPanel(L.Ref("ManifestPreview"));
        var versionNames = new HashSet<string>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        var loading = false;

        SkillDetailField(general, L.Text("Description"), skill.Description);
        SkillDetailField(general, L.Text("SkillID"), skill.Id);
        SkillDetailField(general, L.Text("Provider7ceee"), provider);
        SkillDetailField(versions, L.Text("DefaultVersion"), skill.DefaultVersion);
        SkillDetailField(versions, "Latest version", skill.LatestVersion);
        var defaultLabel = skill.DefaultVersion is { } version ? $"Default version ({version})" : "Default version";
        select.Items.Add(new ComboBoxItem { Content = defaultLabel });
        select.SelectedIndex = 0;
        foreach (var element in new FrameworkElement[] { select, description, versionStatus, more }) versions.Children.Add(element);
        foreach (var element in new FrameworkElement[] { preview, previewStatus, previewPanel }) manifest.Children.Add(element);
        select.SelectionChanged += (_, _) =>
        {
            previewRequest?.Cancel();
            previewRequest = null;
            var selected = (select.SelectedItem as ComboBoxItem)?.Tag as CentralSkillVersion;
            SetStatusText(description, selected?.Description == skill.Description ? null : selected?.Description);
            SetStatusText(previewStatus, null);
            preview.IsEnabled = true;
            preview.Visibility = Visibility.Visible;
            preview.Content = L.Text("LoadSKILLMd");
            previewPanel.Children.Clear();
        };
        more.Click += async (_, _) => await LoadVersionsAsync();
        preview.Click += async (_, _) => await LoadPreviewAsync();

        var dialog = ShowSettingsDialogAsync(skill.Name, SkillDetailSections(general, versions, manifest), 720, 460);
        var initial = LoadVersionsAsync();
        try { await dialog; }
        finally { request.Cancel(); await initial; }

        bool Active() => !token.IsCancellationRequested && !_closed && !_connecting && gateway == _edition.Gateway;

        async Task LoadVersionsAsync()
        {
            if (loading || !Active()) return;
            loading = true;
            more.IsEnabled = false;
            SetStatusText(versionStatus, L.Text("LoadingVersions"));
            try
            {
                var page = await gateway.ListSkillVersionsAsync(skill.Id, cursor, token);
                if (!Active()) return;
                if (page.NextCursor is { } next && !cursors.Add(next)) throw new ClientFailure("The gateway returned a repeated versions cursor.");
                cursor = page.NextCursor;
                foreach (var item in page.Versions)
                    if (versionNames.Add(item.Version))
                        select.Items.Add(new ComboBoxItem { Content = item.Version == skill.DefaultVersion ? $"{item.Version} (default)" : item.Version, Tag = item });
                SetStatusText(versionStatus, select.Items.Count == 1 ? "No individual versions were listed by this provider." : null);
                more.Content = L.Text("LoadMore");
                more.Visibility = cursor is null ? Visibility.Collapsed : Visibility.Visible;
            }
            catch (Exception error) when (error is ClientFailure or HttpRequestException or IOException or JsonException or OperationCanceledException)
            {
                if (!Active()) return;
                SetStatusText(versionStatus, $"Could not load versions. {Problem(error)}");
                more.Content = L.Text("RetryVersions");
                more.Visibility = Visibility.Visible;
            }
            finally { loading = false; if (Active()) more.IsEnabled = true; }
        }

        async Task LoadPreviewAsync()
        {
            if (!Active() || previewRequest is not null) return;
            var version = ((select.SelectedItem as ComboBoxItem)?.Tag as CentralSkillVersion)?.Version;
            using var pending = CancellationTokenSource.CreateLinkedTokenSource(token);
            previewRequest = pending;
            preview.IsEnabled = false;
            SetStatusText(previewStatus, "Loading SKILL.md…");
            try
            {
                var draft = await gateway.ReadSkillManifestAsync(skill.Id, version, pending.Token);
                if (!Active() || previewRequest != pending) return;
                AddManifestPreview(previewPanel, draft);
                SetStatusText(previewStatus, null);
                preview.Visibility = Visibility.Collapsed;
            }
            catch (Exception error) when (error is ClientFailure or HttpRequestException or IOException or OperationCanceledException)
            {
                if (!Active() || previewRequest != pending) return;
                SetStatusText(previewStatus, $"Could not load SKILL.md. {Problem(error)}");
                preview.Content = L.Text("RetrySKILLMd");
            }
            finally
            {
                if (previewRequest == pending)
                {
                    previewRequest = null;
                    if (Active()) preview.IsEnabled = true;
                }
            }
        }
    }

    private static Grid SkillDetailSections(FrameworkElement general, FrameworkElement versions, FrameworkElement manifest) =>
        TopSections(L.Text("SkillDetailsSections"), [("General", general), ("Versions", versions), ("SKILL.md", manifest)]);

    private static ComboBox SkillVersionSelector()
    {
        var select = new ComboBox {  HorizontalAlignment = HorizontalAlignment.Stretch }.Localize(ComboBox.HeaderProperty, "Version");
        select.Localize(AutomationProperties.NameProperty, "SkillVersion");
        return select;
    }

    private static void SkillDetailField(Panel panel, string label, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            panel.Children.Add(new SettingsCard { Header = label, Content = ReadOnlyText(value), ContentAlignment = ContentAlignment.Vertical });
    }

    private static void AddManifestPreview(Panel panel, SkillDraft draft)
    {
        var manifest = ReadOnlyText(LocalSkills.Manifest(draft));
        manifest.FontFamily = new FontFamily("Cascadia Mono, Consolas");
        manifest.Localize(AutomationProperties.NameProperty, "SKILLMdContents");
        panel.Children.Add(new SettingsCard { Content = manifest, ContentAlignment = ContentAlignment.Vertical });
        if (draft.Files.Length == 0) return;
        var files = new StackPanel { Spacing = 4 };
        foreach (var file in draft.Files.OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase)) files.Children.Add(ReadOnlyText(file.Path));
        panel.Children.Add(new SettingsCard {  Content = files, ContentAlignment = ContentAlignment.Vertical }.Localize(SettingsCard.HeaderProperty, "ResourceFiles"));
    }
}

using FluentIcons.WinUI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    internal async Task RunFilesSmokeAsync()
    {
        await WaitFor(() => !_initialConnectionPending && !_connecting && _conversationLibrary is not null && _models.Count > 0);
        L.Use(UiLanguage.English);
        var profile = _edition.Profile!;
        var memoryFolder = _state.EnsureMemoryDirectory(profile);
        Directory.CreateDirectory(Path.Combine(memoryFolder, "project"));
        await File.WriteAllTextAsync(Path.Combine(memoryFolder, "project", "notes.txt"), "Fixture memory");
        const string memoryPath = "/memories/project/notes.txt";
        Check((await _state.ListMemoryPathsAsync(profile, default)).Contains(memoryPath), "The fixture memory file must be visible to the profile.");
        using var upload = new MemoryStream("Manual upload"u8.ToArray());
        await _state.Documents(profile).SaveAsync("upload.txt", "text/plain", upload, default);

        ShowPage("files");
        var tabs = VideoVisuals<NavigationView>(PageHost).Single(view => AutomationProperties.GetName(view) == "File sources");
        var entries = tabs.MenuItems.OfType<NavigationViewItem>().ToArray();
        Check(entries.Select(item => item.Content).SequenceEqual(new[] { "All", "Input", "Output", "Memory" })
            && entries[3].Icon is FluentIcon { Icon: Icon.BrainCircuit }, "Files should show an icon-bearing Memory tab after Output.");
        var folder = VideoVisuals<Button>(PageHost).Single(button => AutomationProperties.GetName(button) == "Open Files folder");
        var add = VideoVisuals<Button>(PageHost).Single(button => AutomationProperties.GetName(button) == "Add files");
        ItemsRepeater? repeater = null;
        await WaitFor(() => (repeater = VideoVisuals<ItemsRepeater>(PageHost).SingleOrDefault(view => view.ItemsSource is IEnumerable<DocumentCardData>)) is not null);
        var cards = repeater!;

        tabs.SelectedItem = entries[1];
        await WaitFor(() => VideoVisuals<DocumentCard>(cards).Any(card => card.DataContext is DocumentCardData { File.Name: "upload.txt" }));
        var manual = VideoVisuals<DocumentCard>(cards).Single(card => card.DataContext is DocumentCardData { File.Name: "upload.txt" });
        Check(VideoVisuals<TextBlock>(manual).Any(text => text.Text == "Input"), "Manual uploads should use the Input label.");

        tabs.SelectedItem = entries[3];
        await WaitFor(() => AutomationProperties.GetName(folder) == "Open Memory folder");
        Check(AutomationProperties.GetName(folder) == "Open Memory folder" && Equals(ToolTipService.GetToolTip(folder), "Open Memory folder"),
            "The existing folder icon should target Memory on this tab.");
        await WaitFor(() => VideoVisuals<DocumentCard>(cards).Any(card => card.DataContext is MemoryFileCardData { Path: memoryPath }));
        var memory = VideoVisuals<DocumentCard>(cards).Single(card => card.DataContext is MemoryFileCardData { Path: memoryPath });
        Check(!VideoVisuals<Button>(memory).Any() && add.Visibility == Visibility.Collapsed,
            "Memory cards should be read-only and the upload button should be hidden.");

        var search = VideoVisuals<TextBox>(PageHost).Single(input => AutomationProperties.GetName(input) == "Search files");
        search.Text = "unmatched";
        await WaitFor(() => cards.ItemsSource is IEnumerable<MemoryFileCardData> filtered && !filtered.Any());
        search.Text = "";
        tabs.SelectedItem = entries[0];
        await WaitFor(() => AutomationProperties.GetName(folder) == "Open Files folder");
        Check(Equals(ToolTipService.GetToolTip(folder), "Open Files folder")
            && cards.ItemsSource is IEnumerable<DocumentCardData> && add.Visibility == Visibility.Visible,
            "All should show normal files and restore the Files folder action.");
    }
}

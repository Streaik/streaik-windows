using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Streaik.Client;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private string _imagePrompt = "";
    private CatalogItem? _imageModel;
    private byte[]? _imageBytes;
    private BitmapImage? _imagePreview;
    private bool _generating;

    private FrameworkElement BuildPage(string id)
    {
        var title = MainPages.Concat(MorePages).First(p => p.Id == id).Label;
        var panel = new StackPanel { Padding = new(22, 16, 22, 22), Spacing = 14, MaxWidth = 960 };
        var heading = BodyText(title);
        heading.Style = (Style)Application.Current.Resources["TitleTextBlockStyle"];
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level1);
        panel.Children.Add(heading);

        if (id == "images") BuildImages(panel);
        else if (id is "models" or "agents" or "providers") BuildCatalogPage(id, panel);
        else
        {
            var (header, detail) = id switch
            {
                "videos" => ("Video generation", "Video generation, job tracking and playback are not wired yet."),
                "transcriptions" => ("Transcription", "File transcription and live dictation are not wired yet."),
                "speech" => ("Speech synthesis", "Speech generation and audio playback are not wired yet."),
                "skills" => ("Skill catalog", "Skill discovery and editing are not wired yet."),
                "mcp" => ("MCP servers", "Server discovery, tool approvals and resource browsing are not wired yet."),
                "files" => ("Local file library", "Importing and reusing files is not wired yet."),
                _ => ("Plugins", "Plugin discovery and management are not wired yet.")
            };
            panel.Children.Add(new InfoBar { IsOpen = true, IsClosable = false, Title = "Not available in this version", Message = detail });
            panel.Children.Add(new Expander { Header = header, Content = BodyText(detail) });
        }
        return new ScrollViewer { Content = panel, HorizontalScrollMode = ScrollMode.Disabled };
    }

    private void BuildCatalogPage(string id, StackPanel panel)
    {
        var entries = id == "agents" ? _agents : id == "models" ? _models : _models.Select(m => m.Id.Split('/')[0])
            .Concat(_agents.SelectMany(a => a.Providers)).Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Order()
            .Select(p => new CatalogItem(p, p, null, [], null)).ToArray();
        var search = new TextBox { Header = "Search", PlaceholderText = "Filter results" };
        var list = new ListView { MaxHeight = 535, SelectionMode = ListViewSelectionMode.Single, DisplayMemberPath = nameof(CatalogItem.Name) };
        var detail = BodyText("");
        var start = new Button { Content = "Start chat", IsEnabled = false };
        if (id != "providers")
        {
            start.Click += (_, _) =>
            {
                if (!CanChangeConnection || list.SelectedItem is not CatalogItem model) return;
                _preferences.Target = id == "agents" ? ChatTarget.Agents : ChatTarget.Gateway;
                ResetConversation();
                _conversation.Model = model.Id;
                SavePreferences();
                ShowPage("chat");
                _prompt.Focus(FocusState.Programmatic);
            };
        }
        list.SelectionChanged += (_, _) =>
        {
            var selected = list.SelectedItem as CatalogItem;
            start.IsEnabled = selected is not null && (id == "agents" || ChatOptionsForGateway(selected));
            if (selected is not null) detail.Text = string.IsNullOrWhiteSpace(selected.Description) ? selected.Id : $"{selected.Id}\n{selected.Description}";
        };
        search.TextChanged += (_, _) => Update();
        panel.Children.Add(search);
        panel.Children.Add(list);
        panel.Children.Add(detail);
        if (id != "providers") panel.Children.Add(start);
        Update();

        void Update()
        {
            var query = search.Text.Trim();
            var found = entries.Where(m => m.Id.Contains(query, StringComparison.OrdinalIgnoreCase)
                || m.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).Take(201).ToArray();
            list.ItemsSource = found.Take(200).ToArray();
            detail.Text = found.Length switch { 0 => "No results. Connect to a runtime or check your account or provider keys.", 201 => "Showing the first 200 results. Search to narrow the list.", _ => "" };
        }
    }

    private static bool ChatOptionsForGateway(CatalogItem model) => string.IsNullOrEmpty(model.Type)
        || model.Type is "language" or "chat" || model.Id.Contains("/agent/", StringComparison.Ordinal);

    private void BuildImages(StackPanel panel)
    {
        var options = _models.Where(m => m.Type == "image").ToArray();
        _imageModel = options.FirstOrDefault(m => m.Id == _imageModel?.Id) ?? options.FirstOrDefault();
        var model = new DropDownButton { Content = _imageModel?.Name ?? "Select image model", IsEnabled = _edition.Gateway is not null && options.Length > 0 };
        var prompt = new TextBox { Header = "Image prompt", PlaceholderText = "Describe an image", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 84, Text = _imagePrompt };
        var generate = new Button { Content = "Generate", Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        var note = BodyText(options.Length > 0 ? "Generate one image using /v1/images/generations."
            : "No image models are available. Connect a Gateway with an image-capable provider.");
        var image = new Image { Source = _imagePreview, MaxHeight = 450, HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetName(image, "Generated image");
        var save = new Button { Content = "Save image", IsEnabled = _imageBytes is not null };
        model.Flyout = CatalogPicker("Search image models", () => options, entry => { _imageModel = entry; model.Content = entry.Name; Update(); });
        prompt.TextChanged += (_, _) => { _imagePrompt = prompt.Text; Update(); };
        generate.Click += async (_, _) =>
        {
            if (_generating || _edition.Gateway is not { } gateway || _imageModel is not { } selected) return;
            _generating = true;
            Update();
            note.Text = "Generating…";
            try
            {
                var bytes = await gateway.GenerateImageAsync(selected, prompt.Text.Trim(), _lifetime.Token);
                using var stream = new InMemoryRandomAccessStream();
                await stream.WriteAsync(bytes.AsBuffer());
                stream.Seek(0);
                var bitmap = new BitmapImage { DecodePixelWidth = 1600 };
                await bitmap.SetSourceAsync(stream);
                if (_closed) return;
                _imageBytes = bytes;
                _imagePreview = bitmap;
                image.Source = bitmap;
                save.IsEnabled = true;
                note.Text = "Image generated.";
            }
            catch (Exception e) when (!_closed) { note.Text = Problem(e); }
            catch (Exception) when (_closed) { }
            finally
            {
                _generating = false;
                if (!_closed)
                {
                    Update();
                    _refreshSettingsConnectionActions?.Invoke();
                }
            }
        };
        save.Click += async (_, _) =>
        {
            if (_imageBytes is not { } bytes) return;
            var (extension, type) = ImageFormat(bytes);
            if (extension is null) { note.Text = "This image format cannot be saved in this version."; return; }
            try
            {
                var picker = new FileSavePicker { SuggestedFileName = "streaik-image", SuggestedStartLocation = PickerLocationId.PicturesLibrary };
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
                picker.FileTypeChoices.Add(type, new List<string> { extension });
                if (await picker.PickSaveFileAsync() is { } file) await FileIO.WriteBytesAsync(file, bytes);
            }
            catch (Exception e) when (!_closed) { note.Text = Problem(e); }
            catch (Exception) when (_closed) { }
        };
        panel.Children.Add(model);
        panel.Children.Add(prompt);
        panel.Children.Add(generate);
        panel.Children.Add(note);
        panel.Children.Add(image);
        panel.Children.Add(save);
        Update();

        void Update() => generate.IsEnabled = !_generating && !_connecting && _edition.Gateway is not null
            && _imageModel is not null && !string.IsNullOrWhiteSpace(prompt.Text);
    }

    private static (string? Extension, string Label) ImageFormat(byte[] bytes)
    {
        if (bytes.AsSpan().StartsWith(new byte[] { 0x89, 0x50, 0x4e, 0x47 })) return (".png", "PNG image");
        if (bytes.AsSpan().StartsWith(new byte[] { 0xff, 0xd8, 0xff })) return (".jpg", "JPEG image");
        if (bytes.Length > 12 && bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8) && bytes.AsSpan(8, 4).SequenceEqual("WEBP"u8)) return (".webp", "WebP image");
        return (null, "");
    }
}

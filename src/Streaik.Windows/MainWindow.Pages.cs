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
    private string? _imageModelOverride;
    private byte[]? _imageBytes;
    private BitmapImage? _imagePreview;
    private bool _generating;
    private string? _imageStatus;
    private Action? _refreshImagePage;

    // Measure against the arranged content pane, outside any ScrollViewer. Applying
    // MaxWidth to a stretched ScrollViewer child does not reliably center it in WinUI.
    private static Grid CenterColumn(FrameworkElement column, double maxWidth)
    {
        var viewport = new Grid();
        column.HorizontalAlignment = HorizontalAlignment.Center;
        viewport.Children.Add(column);
        viewport.SizeChanged += (_, e) => column.Width = Math.Min(maxWidth, e.NewSize.Width);
        return viewport;
    }

    private FrameworkElement BuildPage(string id)
    {
        var title = MainPages.Concat(MorePages).First(p => p.Id == id).Label;
        var heading = BodyText(title);
        heading.Style = (Style)Application.Current.Resources["TitleTextBlockStyle"];
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level1);
        if (id is "models" or "providers") return BuildCardCatalog(id, heading);
        if (id == "agents") return BuildAgentsPage(heading);

        var panel = new StackPanel { Padding = new(22, 16, 22, 22), Spacing = 14 };
        panel.Children.Add(heading);

        DropDownButton? headerPicker = null;
        if (id == "images") headerPicker = BuildImages(panel);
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
            panel.Children.Add(SettingsGroup(header, "Not available in this version", BodyText(detail)));
        }
        var content = CenterColumn(new ScrollViewer { Content = panel, HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalContentAlignment = HorizontalAlignment.Stretch }, 960);
        if (headerPicker is null) return content;

        // Like the chat picker, this belongs in the main pane header, not in the scrolling form.
        var page = new Grid();
        page.RowDefinitions.Add(new() { Height = GridLength.Auto });
        page.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        page.Children.Add(headerPicker);
        Grid.SetRow(content, 1);
        page.Children.Add(content);
        return page;
    }

    private void StartCatalogChat(ChatTarget target, CatalogItem item)
    {
        if (!CanChangeConnection) return;
        _preferences.Target = target;
        ResetConversation();
        _conversation.Model = item.Id;
        SavePreferences();
        ShowPage("chat");
        _prompt.Focus(FocusState.Programmatic);
    }

    private static bool ChatOptionsForGateway(CatalogItem model) => string.IsNullOrEmpty(model.Type)
        || model.Type is "language" or "chat" || model.Id.Contains("/agent/", StringComparison.Ordinal);

    private DropDownButton BuildImages(StackPanel panel)
    {
        var options = _models.Where(m => m.Type == "image").ToArray();
        var assigned = ResolveAppAgent(AppAgentRole.Image);
        var defaultModel = AppAgentCatalog.PickModel(assigned, options);
        var manualModel = options.FirstOrDefault(m => m.Id == _imageModelOverride);
        _imageModelOverride = manualModel?.Id;
        _imageModel = manualModel ?? defaultModel ?? options.FirstOrDefault();
        var model = new DropDownButton { Margin = new(12, 8, 12, 8), HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetName(model, "Select image model");
        var prompt = new TextBox { Header = "Prompt", PlaceholderText = "Describe a new image", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 84, Text = _imagePrompt };
        AutomationProperties.SetName(prompt, "Image prompt");
        var generate = new Button { Content = "Generate", Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        var note = BodyText("");
        AutomationProperties.SetLiveSetting(note, AutomationLiveSetting.Polite);
        var image = new Image { Source = _imagePreview, MaxHeight = 450, HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetName(image, "Generated image");
        var save = new Button { Content = "Save image", IsEnabled = _imageBytes is not null };
        var resetModel = new Button { Content = "Use app default", IsEnabled = _imageModelOverride is not null };
        resetModel.Click += (_, _) => { _imageModelOverride = null; _imageModel = defaultModel ?? options.FirstOrDefault(); Update(); };
        model.Flyout = CatalogPicker("Search image models", () => options, entry =>
        { _imageModel = entry; _imageModelOverride = entry.Id; Update(); }, resetModel);
        prompt.TextChanged += (_, _) => { _imagePrompt = prompt.Text; Update(); };
        generate.Click += async (_, _) =>
        {
            if (_generating || _edition.Gateway is not { } gateway || _imageModel is not { } selected) return;
            _generating = true;
            _imageStatus = "Generating images…";
            _refreshImagePage?.Invoke();
            try
            {
                var instructions = _imageModelOverride is null && selected.Id == defaultModel?.Id ? assigned?.Definition.Instructions : null;
                var input = string.IsNullOrWhiteSpace(instructions) ? prompt.Text.Trim() : $"{instructions}\n\n{prompt.Text.Trim()}";
                var bytes = await gateway.GenerateImageAsync(selected, input, _lifetime.Token);
                using var stream = new InMemoryRandomAccessStream();
                await stream.WriteAsync(bytes.AsBuffer());
                stream.Seek(0);
                var bitmap = new BitmapImage { DecodePixelWidth = 1600 };
                await bitmap.SetSourceAsync(stream);
                if (_closed) return;
                _imageBytes = bytes;
                _imagePreview = bitmap;
                _imageStatus = "Image generated.";
            }
            catch (Exception e) when (!_closed) { _imageStatus = Problem(e); }
            catch (Exception) when (_closed) { }
            finally
            {
                _generating = false;
                if (!_closed)
                {
                    _refreshImagePage?.Invoke();
                    _refreshSettingsConnectionActions?.Invoke();
                }
            }
        };
        save.Click += async (_, _) =>
        {
            if (_imageBytes is not { } bytes) return;
            var (extension, type) = ImageFormat(bytes);
            if (extension is null) { _imageStatus = "This image format cannot be saved in this version."; Update(); return; }
            try
            {
                var picker = new FileSavePicker { SuggestedFileName = "streaik-image", SuggestedStartLocation = PickerLocationId.PicturesLibrary };
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
                picker.FileTypeChoices.Add(type, new List<string> { extension });
                if (await picker.PickSaveFileAsync() is { } file) await FileIO.WriteBytesAsync(file, bytes);
            }
            catch (Exception e) when (!_closed) { _imageStatus = Problem(e); _refreshImagePage?.Invoke(); }
            catch (Exception) when (_closed) { }
        };
        panel.Children.Add(prompt);
        panel.Children.Add(generate);
        panel.Children.Add(note);
        panel.Children.Add(image);
        panel.Children.Add(save);
        _refreshImagePage = Update;
        Update();
        return model;

        void Update()
        {
            model.Content = _imageModel?.Name ?? "Select image model";
            model.IsEnabled = !_generating && !_connecting && _edition.Gateway is not null && options.Length > 0;
            resetModel.IsEnabled = _imageModelOverride is not null && !_generating && !_connecting;
            generate.IsEnabled = !_generating && !_connecting && _edition.Gateway is not null
                && _imageModel is not null && !string.IsNullOrWhiteSpace(prompt.Text);
            note.Text = _imageStatus ?? (options.Length == 0 ? "No image models are available. Connect a Gateway with an image-capable provider." : "");
            note.Visibility = note.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            image.Source = _imagePreview;
            save.IsEnabled = _imageBytes is not null;
        }
    }

    private static (string? Extension, string Label) ImageFormat(byte[] bytes)
    {
        if (bytes.AsSpan().StartsWith(new byte[] { 0x89, 0x50, 0x4e, 0x47 })) return (".png", "PNG image");
        if (bytes.AsSpan().StartsWith(new byte[] { 0xff, 0xd8, 0xff })) return (".jpg", "JPEG image");
        if (bytes.Length > 12 && bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8) && bytes.AsSpan(8, 4).SequenceEqual("WEBP"u8)) return (".webp", "WebP image");
        return (null, "");
    }
}

using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private sealed class ImageSettingsEdit(ImageSettings settings, ImageFile? mask, ImageFile? markup)
    {
        public ImageSettings Settings = settings;
        public ImageFile? Mask = mask;
        public ImageFile? Markup = markup;
        public List<Func<string?>> ReadFields { get; } = [];
    }

    private async Task ShowImageSettingsAsync()
    {
        if (!CanEditImageDraft || !CanShowSettings) return;
        var profile = _edition.Profile;
        var route = _imagePreferences.Route;
        var models = ImageModelChoices();
        var edit = new ImageSettingsEdit(_imagePreferences.Settings, _imageMask, _imageMarkup);
        var body = new Grid();
        body.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var sections = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch, IsTabStop = false };
        Place(body, sections, 0);
        var footer = new StackPanel { Spacing = 6 };
        var note = new InfoBar { Severity = InfoBarSeverity.Warning, IsClosable = false };
        footer.Children.Add(note);
        var reset = new Button().Localize(ContentControl.ContentProperty, "RestoreDefaults");
        reset.Click += (_, _) =>
        {
            edit = new(new(), null, null);
            BuildSections();
            note.IsOpen = false;
        };
        footer.Children.Add(reset);
        Place(body, footer, 1);
        BuildSections();

        var save = false;
        await ShowSettingsDialogAsync(L.Text("ImageSettings"), body, 520, 545, dialog =>
        {
            dialog.CloseButtonText = L.Text("Cancel");
            dialog.PrimaryButtonText = L.Text("Save");
            dialog.PrimaryButtonClick += (_, args) =>
            {
                foreach (var read in edit.ReadFields)
                {
                    if (read() is not { } issue) continue;
                    args.Cancel = true;
                    Report(issue);
                    return;
                }
                save = true;
            };
        });
        if (!save || !CanEditImageDraft || route != _imagePreferences.Route || profile != _edition.Profile) return;
        _imagePreferences = _imagePreferences with { Settings = edit.Settings };
        _imageMask = edit.Mask;
        _imageMarkup = edit.Markup;
        _imageError = _imageStatus = null;
        SaveImagePreferences();
        _refreshImagePage?.Invoke();

        void Report(string message)
        {
            note.Message = message;
            note.IsOpen = true;
        }

        void BuildSections()
        {
            var draft = edit;
            var general = new StackPanel { Spacing = 10 };
            var tabs = new List<(string Label, FrameworkElement Panel)> { ("General", general) };
            if (route == ImageRoute.ApiImages)
            {
                AddVercelImageFields(general, draft);
                // Provider forms cover all matching candidates. Native routes use OpenAI in General.
                var openAI = models.Where(model => ImageRoutes.Provider(model.Id) == "openai" && ProviderDirectory.Form(model, "image", "/" + route.Path()) is not null)
                    .Select(model => model.Id).ToArray();
                if (openAI.Length > 0)
                {
                    var panel = new StackPanel { Spacing = 10 };
                    AddOpenAIImageFields(panel, draft, route, openAI, Report);
                    AddNativeOptions(panel, draft);
                    tabs.Add(("OpenAI", panel));
                }
            }
            else
            {
                AddOpenAIImageFields(general, draft, route, models.Select(model => model.Id).ToArray(), Report,
                    showOptions: models.Any(model => ImageRoutes.Provider(model.Id) == "openai" && ProviderDirectory.Form(model, "image", "/" + route.Path()) is not null));
                AddNativeOptions(general, draft);
            }

            foreach (var form in models.Select(model => ProviderDirectory.Form(model, "image", "/" + route.Path()))
                .OfType<ProviderFormDefinition>().Where(form => form.Provider != "openai").DistinctBy(form => form.Provider))
            {
                ProviderSchemaEditor? editor = null;
                editor = new(form.Schema, draft.Settings.ByProvider?.GetValueOrDefault(form.Provider) ?? new(), () =>
                {
                    var configs = new Dictionary<string, System.Text.Json.Nodes.JsonObject>(draft.Settings.ByProvider ?? [], StringComparer.Ordinal)
                    { [form.Provider] = editor!.Draft };
                    draft.Settings = draft.Settings with { ByProvider = configs };
                });
                tabs.Add((ModelPickerPresentation.ProviderLabel(form.Provider), editor.View));
            }

            if (route != ImageRoute.Generations || draft.Mask is not null)
                general.Children.Add(ImageFileField(L.Text("EditMask"), () => draft.Mask, next => draft.Mask = next, Report,
                    canPick: route != ImageRoute.Generations, pngOnly: true));

            if (tabs.Count > 1) sections.Content = TopSections(L.Text("ImageSettingsSections"), tabs.ToArray());
            else
            {
                general.Children.Insert(0, SettingsHeading(L.Text("General")));
                sections.Content = SettingsScroll(general);
            }
        }

        void AddNativeOptions(StackPanel panel, ImageSettingsEdit draft)
        {
            foreach (var form in models.Select(model => ProviderDirectory.Form(model, "image", "/" + route.Path()))
                .OfType<ProviderFormDefinition>().Where(form => form.Provider == "openai").DistinctBy(form => form.Id))
            {
                // These leaves already have typed controls in General or the OpenAI override.
                // Leave newly published schema fields to the native editor rather than binding them twice.
                var schema = System.Text.Json.Nodes.JsonNode.Parse(form.Schema.GetRawText())!.AsObject();
                if (schema["properties"] is not System.Text.Json.Nodes.JsonObject properties) continue;
                foreach (var key in new[] { "size", "n", "output_format", "quality", "style", "background", "moderation", "complexity",
                    "input_fidelity", "output_compression", "frame_count", "frame_duration_ms" }) properties.Remove(key);
                if (properties["svg"]?["properties"] is System.Text.Json.Nodes.JsonObject svg)
                {
                    svg.Remove("model");
                    if (svg["reasoning"]?["properties"] is System.Text.Json.Nodes.JsonObject reasoning)
                    {
                        reasoning.Remove("effort");
                        if (reasoning.Count == 0) svg.Remove("reasoning");
                    }
                    if (svg.Count == 0) properties.Remove("svg");
                }
                if (properties.Count == 0) continue;
                var section = new Expander { Header = models.Length > 1 ? form.Schema.GetProperty("title").GetString() : "Native options",
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
                section.Expanding += (_, _) =>
                {
                    ProviderSchemaEditor? editor = null;
                    editor = new(System.Text.Json.JsonSerializer.SerializeToElement(schema), draft.Settings.ByProvider?.GetValueOrDefault(form.Provider) ?? new(), () =>
                    {
                        var configs = new Dictionary<string, System.Text.Json.Nodes.JsonObject>(draft.Settings.ByProvider ?? [], StringComparer.Ordinal)
                        { [form.Provider] = editor!.Draft };
                        draft.Settings = draft.Settings with { ByProvider = configs };
                    });
                    section.Content = editor.View;
                };
                panel.Children.Add(section);
            }
        }
    }

    private static void AddVercelImageFields(StackPanel panel, ImageSettingsEdit draft)
    {
        var value = draft.Settings.Vercel;
        void Set(Func<VercelImageSettings, VercelImageSettings> change) => draft.Settings = draft.Settings with { Vercel = change(draft.Settings.Vercel) };
        panel.Children.Add(ImageTextField(draft, L.Text("ImageSize"), value.Size, size => Set(s => s with { Size = size }), "Default (e.g. 1024x1024)", ImageRoutes.ValidSize,
            "Enter an image size like 1024x1024, auto, or leave it blank."));
        panel.Children.Add(ImageTextField(draft, L.Text("AspectRatio"), value.AspectRatio, ratio => Set(s => s with { AspectRatio = ratio }), "Default (e.g. 16:9)", ImageRoutes.ValidAspectRatio,
            "Enter an aspect ratio like 16:9 or leave it blank."));
        panel.Children.Add(ImageNumberField(draft, L.Text("NumberOfImages"), value.Count, 1, ImageRoutes.VercelLimit, count => Set(s => s with { Count = count ?? 1 }), required: true));
        panel.Children.Add(ImageNumberField(draft, L.Text("MaxImagesPerCall"), value.MaxPerCall, 1, ImageRoutes.VercelLimit, count => Set(s => s with { MaxPerCall = count })));
        panel.Children.Add(ImageNumberField(draft, L.Text("Seed"), value.Seed, int.MinValue, int.MaxValue, seed => Set(s => s with { Seed = seed })));
    }

    private void AddOpenAIImageFields(StackPanel panel, ImageSettingsEdit draft, ImageRoute route, string[] models, Action<string> report, bool showOptions = true)
    {
        var value = draft.Settings.OpenAI;
        if (route != ImageRoute.ApiImages)
        {
            var native = draft.Settings.Native;
            void SetNative(Func<NativeImageSettings, NativeImageSettings> change) => draft.Settings = draft.Settings with { Native = change(draft.Settings.Native) };
            panel.Children.Add(ImageTextField(draft, L.Text("ImageSize"), native.Size, size => SetNative(s => s with { Size = size }), "Default (e.g. 1024x1024)", ImageRoutes.ValidSize,
                "Enter an image size like 1024x1024, auto, or leave it blank."));
            panel.Children.Add(ImageNumberField(draft, L.Text("NumberOfImages"), native.Count, 1, ImageRoutes.NativeLimit, count => SetNative(s => s with { Count = count ?? 1 }), required: true));
        }

        if (!showOptions) return;
        void Set(Func<OpenAIImageSettings, OpenAIImageSettings> change) => draft.Settings = draft.Settings with { OpenAI = change(draft.Settings.OpenAI) };
        void Choice(string label, string? initial, string[] choices, Func<OpenAIImageSettings, string?, OpenAIImageSettings> change) =>
            panel.Children.Add(ImageChoiceField(draft, label, initial, choices, next => Set(s => change(s, next))));

        var generalModels = models.Where(model => !ImageRoutes.IsDallE(model)).ToArray();
        if (models.Contains("openai/dall-e-3", StringComparer.Ordinal) && route != ImageRoute.Edits)
        {
            var shared = generalModels.Length > 0;
            Choice(shared ? "DALL·E 3 quality" : L.Text("Quality"), value.DallEQuality, ["standard", "hd"], (s, next) => s with { DallEQuality = next });
            Choice(shared ? "DALL·E 3 style" : L.Text("Style"), value.DallEStyle, ["vivid", "natural"], (s, next) => s with { DallEStyle = next });
        }
        else if (route == ImageRoute.ApiImages && generalModels.Length == 0)
            panel.Children.Add(Caption("The selected OpenAI models use the General image settings."));
        if (models.Length != 0 && generalModels.Length == 0)
            return;

        var format = ImageChoiceField(draft, L.Text("OutputFormat"), value.Format, ["png", "jpeg", "webp", "gif", "svg"], next => Set(s => s with { Format = next }));
        panel.Children.Add(format);
        bool FormatIs(string name) => ChoiceValue(format) == name;
        bool Compressible() => FormatIs("jpeg") || FormatIs("webp");
        Choice(L.Text("Quality"), value.Quality, ["auto", "low", "medium", "high", "xhigh", "max"], (s, next) => s with { Quality = next });
        Choice(L.Text("Background"), value.Background, ["auto", "transparent", "opaque"], (s, next) => s with { Background = next });
        Choice(L.Text("Moderation"), value.Moderation, ["auto", "low"], (s, next) => s with { Moderation = next });
        Choice(L.Text("Complexity"), value.Complexity, ["low", "medium", "high"], (s, next) => s with { Complexity = next });
        var compression = ImageNumberField(draft, L.Text("OutputCompression"), value.Compression, 0, 100, next => Set(s => s with { Compression = next }), active: Compressible);
        panel.Children.Add(compression);
        var editing = route == ImageRoute.Edits || generalModels.Any(model => ImageRoutes.CanEdit(route, model));
        var fidelities = models.Length == 0 ? ["low", "high"] : generalModels.Where(model => ImageRoutes.CanEdit(route, model))
            .SelectMany(ImageRoutes.Fidelities).Distinct(StringComparer.Ordinal).ToArray();
        if (editing && fidelities.Length > 0)
            Choice(L.Text("InputFidelity"), value.Fidelity, fidelities, (s, next) => s with { Fidelity = next });

        var gif = new StackPanel { Spacing = 8 };
        gif.Children.Add(ImageNumberField(draft, L.Text("FrameCount"), value.FrameCount, 2, 16, next => Set(s => s with { FrameCount = next }), active: () => FormatIs("gif")));
        gif.Children.Add(ImageNumberField(draft, L.Text("FrameDurationMs"), value.FrameDuration, 20, int.MaxValue, next => Set(s => s with { FrameDuration = next }), active: () => FormatIs("gif")));
        panel.Children.Add(gif);

        var svg = new StackPanel { Spacing = 8 };
        svg.Children.Add(ImageTextField(draft, L.Text("SVGModel"), value.SvgModel, next => Set(s => s with { SvgModel = next }), "Default"));
        svg.Children.Add(ImageChoiceField(draft, L.Text("ReasoningEffort"), value.SvgEffort, ["none", "minimal", "low", "medium", "high", "xhigh", "max"],
            next => Set(s => s with { SvgEffort = next })));
        panel.Children.Add(svg);
        draft.ReadFields.Add(() => FormatIs("svg") && route == ImageRoute.Generations && draft.Settings.OpenAI.SvgEffort is not null
            && string.IsNullOrWhiteSpace(draft.Settings.OpenAI.SvgModel) ? "Choose an SVG model to use SVG reasoning." : null);
        format.SelectionChanged += (_, _) => ShowFormatFields();
        ShowFormatFields();

        if (editing && (models.Length == 0 || generalModels.Any(model => ImageRoutes.CanUseMarkup(route, model))))
            panel.Children.Add(ImageFileField(L.Text("MarkupImage"), () => draft.Markup, next => draft.Markup = next, report));

        void ShowFormatFields()
        {
            compression.Visibility = Compressible() ? Visibility.Visible : Visibility.Collapsed;
            gif.Visibility = FormatIs("gif") ? Visibility.Visible : Visibility.Collapsed;
            svg.Visibility = FormatIs("svg") ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private static ComboBox ImageChoiceField(ImageSettingsEdit draft, string label, string? initial, string[] choices, Action<string?> set)
    {
        var box = new ComboBox { Header = label, HorizontalAlignment = HorizontalAlignment.Stretch, ItemsSource = new[] { "Default" }.Concat(choices).ToArray(),
            SelectedIndex = Array.IndexOf(choices, initial) + 1 };
        draft.ReadFields.Add(() => { set(ChoiceValue(box)); return null; });
        return box;
    }

    private static string? ChoiceValue(ComboBox box) => box.SelectedIndex > 0 ? box.SelectedItem as string : null;

    private static TextBox ImageTextField(ImageSettingsEdit draft, string label, string? initial, Action<string?> set, string placeholder,
        Func<string?, bool>? valid = null, string? issue = null)
    {
        var box = new TextBox { Header = label, PlaceholderText = placeholder, Text = initial ?? "" };
        draft.ReadFields.Add(() =>
        {
            var text = box.Text.Trim();
            var next = text.Length == 0 ? null : text;
            if (valid?.Invoke(next) == false) return issue;
            set(next);
            return null;
        });
        return box;
    }

    private static TextBox ImageNumberField(ImageSettingsEdit draft, string label, int? initial, int min, int max, Action<int?> set,
        bool required = false, Func<bool>? active = null)
    {
        var box = new TextBox { Header = label,  Text = initial?.ToString(CultureInfo.InvariantCulture) ?? "" }.Localize(TextBox.PlaceholderTextProperty, "Default");
        AutomationProperties.SetHelpText(box, L.Text("UseAWholeNumberFromTo", min, max));
        draft.ReadFields.Add(() =>
        {
            if (active?.Invoke() == false) return null;
            if (!required && string.IsNullOrWhiteSpace(box.Text)) { set(null); return null; }
            if (!int.TryParse(box.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) || number < min || number > max)
                return $"{label}: use a whole number from {min} to {max}.";
            set(number);
            return null;
        });
        return box;
    }

    private StackPanel ImageFileField(string label, Func<ImageFile?> current, Action<ImageFile?> set, Action<string> report,
        bool canPick = true, bool pngOnly = false)
    {
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(BodyText(label));
        var fileName = Caption("");
        panel.Children.Add(fileName);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        panel.Children.Add(actions);
        var remove = IconButton(L.Ref("Remove", label.ToLowerInvariant()), Icon.Dismiss);
        remove.Click += (_, _) => { set(null); Update(); };
        if (canPick)
        {
            var choose = new Button().Localize(ContentControl.ContentProperty, "ChooseFile");
            AutomationProperties.SetName(choose, L.Text("ChooseFilebf753", label.ToLowerInvariant()));
            choose.Click += async (_, _) =>
            {
                choose.IsEnabled = false;
                try
                {
                    if (await ImagePicker(pngOnly).PickSingleFileAsync() is { } file)
                    {
                        set(await ReadImageFileAsync(file));
                        Update();
                    }
                }
                catch (Exception error) when (!_closed) { report(Problem(error)); }
                catch (Exception) when (_closed) { }
                finally { if (!_closed) choose.IsEnabled = true; }
            };
            actions.Children.Add(choose);
        }
        actions.Children.Add(remove);
        Update();
        return panel;

        void Update()
        {
            fileName.Text = current()?.FileName ?? (pngOnly ? L.Text("NoPNGMaskSelected") : L.Text("NoFileSelected"));
            remove.Visibility = current() is null ? Visibility.Collapsed : Visibility.Visible;
        }
    }
}

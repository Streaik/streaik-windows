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

    private sealed record ImageProviderForm(string Provider, string Label, Action<StackPanel> Render);

    private async Task ShowImageSettingsAsync()
    {
        if (!CanEditImageDraft || !CanShowSettings) return;
        var profile = _edition.Profile;
        var route = _imagePreferences.Route;
        var model = _imageModel?.Id;
        var edit = new ImageSettingsEdit(_imagePreferences.Settings, _imageMask, _imageMarkup);
        var body = new Grid();
        body.RowDefinitions.Add(new() { Height = GridLength.Auto });
        body.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var endpoint = Caption("/" + route.Path());
        Place(body, endpoint, 0);
        var sections = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch, IsTabStop = false };
        Place(body, sections, 1);
        var footer = new StackPanel { Spacing = 6 };
        var note = new InfoBar { Severity = InfoBarSeverity.Warning, IsClosable = false };
        footer.Children.Add(note);
        var reset = new Button { Content = "Restore defaults" };
        reset.Click += (_, _) =>
        {
            edit = new(new(), null, null);
            BuildSections();
            note.IsOpen = false;
        };
        footer.Children.Add(reset);
        Place(body, footer, 2);
        BuildSections();

        var save = false;
        await ShowSettingsDialogAsync("Image settings", body, 520, 545, dialog =>
        {
            dialog.CloseButtonText = "Cancel";
            dialog.PrimaryButtonText = "Save";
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
                // Register independent provider sections here. Native routes use OpenAI in General.
                ImageProviderForm[] providerForms = [new("openai", "OpenAI", panel => AddOpenAIImageFields(panel, draft, route, model, Report))];
                if (model is not null)
                    foreach (var form in providerForms.Where(form => form.Provider == ImageRoutes.Provider(model)))
                    {
                        var panel = new StackPanel { Spacing = 10 };
                        form.Render(panel);
                        tabs.Add((form.Label, panel));
                    }
            }
            else AddOpenAIImageFields(general, draft, route, model, Report);

            if (route != ImageRoute.Generations || draft.Mask is not null)
                general.Children.Add(ImageFileField("Edit mask", () => draft.Mask, next => draft.Mask = next, Report,
                    canPick: route != ImageRoute.Generations, pngOnly: true));

            if (tabs.Count > 1) sections.Content = TopSections("Image settings sections", tabs.ToArray());
            else
            {
                general.Children.Insert(0, SettingsHeading("General"));
                sections.Content = SettingsScroll(general);
            }
        }
    }

    private static void AddVercelImageFields(StackPanel panel, ImageSettingsEdit draft)
    {
        var value = draft.Settings.Vercel;
        void Set(Func<VercelImageSettings, VercelImageSettings> change) => draft.Settings = draft.Settings with { Vercel = change(draft.Settings.Vercel) };
        panel.Children.Add(ImageTextField(draft, "Image size", value.Size, size => Set(s => s with { Size = size }), "Default (e.g. 1024x1024)", ImageRoutes.ValidSize,
            "Enter an image size like 1024x1024, auto, or leave it blank."));
        panel.Children.Add(ImageTextField(draft, "Aspect ratio", value.AspectRatio, ratio => Set(s => s with { AspectRatio = ratio }), "Default (e.g. 16:9)", ImageRoutes.ValidAspectRatio,
            "Enter an aspect ratio like 16:9 or leave it blank."));
        panel.Children.Add(ImageNumberField(draft, "Number of images", value.Count, 1, ImageRoutes.VercelLimit, count => Set(s => s with { Count = count ?? 1 }), required: true));
        panel.Children.Add(ImageNumberField(draft, "Max images per call", value.MaxPerCall, 1, ImageRoutes.VercelLimit, count => Set(s => s with { MaxPerCall = count })));
        panel.Children.Add(ImageNumberField(draft, "Seed", value.Seed, int.MinValue, int.MaxValue, seed => Set(s => s with { Seed = seed })));
    }

    private void AddOpenAIImageFields(StackPanel panel, ImageSettingsEdit draft, ImageRoute route, string? model, Action<string> report)
    {
        var value = draft.Settings.OpenAI;
        if (route != ImageRoute.ApiImages)
        {
            var native = draft.Settings.Native;
            void SetNative(Func<NativeImageSettings, NativeImageSettings> change) => draft.Settings = draft.Settings with { Native = change(draft.Settings.Native) };
            panel.Children.Add(ImageTextField(draft, "Image size", native.Size, size => SetNative(s => s with { Size = size }), "Default (e.g. 1024x1024)", ImageRoutes.ValidSize,
                "Enter an image size like 1024x1024, auto, or leave it blank."));
            panel.Children.Add(ImageNumberField(draft, "Number of images", native.Count, 1, ImageRoutes.NativeLimit, count => SetNative(s => s with { Count = count ?? 1 }), required: true));
        }

        void Set(Func<OpenAIImageSettings, OpenAIImageSettings> change) => draft.Settings = draft.Settings with { OpenAI = change(draft.Settings.OpenAI) };
        void Choice(string label, string? initial, string[] choices, Func<OpenAIImageSettings, string?, OpenAIImageSettings> change) =>
            panel.Children.Add(ImageChoiceField(draft, label, initial, choices, next => Set(s => change(s, next))));

        if (model is not null && ImageRoutes.IsDallE(model))
        {
            if (model == "openai/dall-e-3" && route != ImageRoute.Edits)
            {
                Choice("Quality", value.DallEQuality, ["standard", "hd"], (s, next) => s with { DallEQuality = next });
                Choice("Style", value.DallEStyle, ["vivid", "natural"], (s, next) => s with { DallEStyle = next });
            }
            else if (route == ImageRoute.ApiImages) panel.Children.Add(Caption("This model uses the General image settings."));
            return;
        }

        var format = ImageChoiceField(draft, "Output format", value.Format, ["png", "jpeg", "webp", "gif", "svg"], next => Set(s => s with { Format = next }));
        panel.Children.Add(format);
        bool FormatIs(string name) => ChoiceValue(format) == name;
        bool Compressible() => FormatIs("jpeg") || FormatIs("webp");
        Choice("Quality", value.Quality, ["auto", "low", "medium", "high", "xhigh", "max"], (s, next) => s with { Quality = next });
        Choice("Background", value.Background, ["auto", "transparent", "opaque"], (s, next) => s with { Background = next });
        Choice("Moderation", value.Moderation, ["auto", "low"], (s, next) => s with { Moderation = next });
        Choice("Complexity", value.Complexity, ["low", "medium", "high"], (s, next) => s with { Complexity = next });
        var compression = ImageNumberField(draft, "Output compression", value.Compression, 0, 100, next => Set(s => s with { Compression = next }), active: Compressible);
        panel.Children.Add(compression);
        var editing = route == ImageRoute.Edits || (route == ImageRoute.ApiImages && model is not null && ImageRoutes.CanEdit(route, model));
        var fidelities = model is null ? new[] { "low", "high" } : ImageRoutes.Fidelities(model);
        if (editing && fidelities.Length > 0)
            Choice("Input fidelity", value.Fidelity, fidelities, (s, next) => s with { Fidelity = next });

        var gif = new StackPanel { Spacing = 8 };
        gif.Children.Add(ImageNumberField(draft, "Frame count", value.FrameCount, 2, 16, next => Set(s => s with { FrameCount = next }), active: () => FormatIs("gif")));
        gif.Children.Add(ImageNumberField(draft, "Frame duration (ms)", value.FrameDuration, 20, int.MaxValue, next => Set(s => s with { FrameDuration = next }), active: () => FormatIs("gif")));
        panel.Children.Add(gif);

        var svg = new StackPanel { Spacing = 8 };
        svg.Children.Add(ImageTextField(draft, "SVG model", value.SvgModel, next => Set(s => s with { SvgModel = next }), "Default"));
        svg.Children.Add(ImageChoiceField(draft, "Reasoning effort", value.SvgEffort, ["none", "minimal", "low", "medium", "high", "xhigh", "max"],
            next => Set(s => s with { SvgEffort = next })));
        panel.Children.Add(svg);
        draft.ReadFields.Add(() => FormatIs("svg") && route == ImageRoute.Generations && draft.Settings.OpenAI.SvgEffort is not null
            && string.IsNullOrWhiteSpace(draft.Settings.OpenAI.SvgModel) ? "Choose an SVG model to use SVG reasoning." : null);
        format.SelectionChanged += (_, _) => ShowFormatFields();
        ShowFormatFields();

        if (editing && (model is null || ImageRoutes.CanUseMarkup(route, model)))
            panel.Children.Add(ImageFileField("Markup image", () => draft.Markup, next => draft.Markup = next, report));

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
        var box = new TextBox { Header = label, PlaceholderText = "Default", Text = initial?.ToString(CultureInfo.InvariantCulture) ?? "" };
        AutomationProperties.SetHelpText(box, $"Use a whole number from {min} to {max}.");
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
        var remove = IconButton($"Remove {label.ToLowerInvariant()}", Icon.Dismiss);
        remove.Click += (_, _) => { set(null); Update(); };
        if (canPick)
        {
            var choose = new Button { Content = "Choose file…" };
            AutomationProperties.SetName(choose, $"Choose {label.ToLowerInvariant()} file");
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
            fileName.Text = current()?.FileName ?? (pngOnly ? "No PNG mask selected" : "No file selected");
            remove.Visibility = current() is null ? Visibility.Collapsed : Visibility.Visible;
        }
    }
}

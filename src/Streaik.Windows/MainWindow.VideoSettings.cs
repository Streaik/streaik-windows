using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private async Task ShowVideoSettingsAsync()
    {
        if (!CanEditVideoDraft || !CanShowSettings || _pickingVideoMedia) return;
        var session = _videoSession;
        var draft = _videoSettings;
        var first = _firstVideoFrame;
        var last = _lastVideoFrame;
        var body = new Grid();
        body.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var host = new ContentControl { IsTabStop = false, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
        Place(body, host, 0);
        var footer = new StackPanel { Spacing = 8 };
        var feedback = new InfoBar { IsClosable = false, Severity = InfoBarSeverity.Error };
        var reset = new Button().Localize(ContentControl.ContentProperty, "RestoreDefaults");
        footer.Children.Add(feedback);
        footer.Children.Add(reset);
        Place(body, footer, 1);
        var read = new List<Func<string?>>();
        var pickingFrame = false;
        var open = true;
        ContentDialog? dialog = null;
        var save = false;
        bool Current() => CanEditVideoDraft && ReferenceEquals(session, _videoSession);
        reset.Click += (_, _) =>
        {
            draft = new();
            first = last = null;
            feedback.IsOpen = false;
            BuildSections();
        };
        BuildSections();
        try
        {
            await ShowSettingsDialogAsync(L.Text("VideoSettings"), body, 540, 545, modal =>
            {
                dialog = modal;
                modal.PrimaryButtonText = L.Text("Save");
                modal.CloseButtonText = L.Text("Cancel");
                modal.PrimaryButtonClick += (_, args) =>
                {
                    if (!Current() || pickingFrame) { args.Cancel = true; return; }
                    foreach (var field in read)
                        if (field() is { } error)
                        {
                            ShowNotice(feedback, error);
                            args.Cancel = true;
                            return;
                        }
                    save = true;
                };
            });
        }
        finally { open = false; }
        if (!save || !Current()) return;
        _videoSettings = draft;
        _firstVideoFrame = first;
        _lastVideoFrame = last;
        _videoError = null;
        if (session is not null)
            try { _state.SaveVideoSettings(session.Profile, draft); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { _videoStorageError = "Windows could not save your video settings. They apply for this session."; }
        _refreshVideoReferences?.Invoke();

        void BuildSections()
        {
            read.Clear();
            var general = new StackPanel { Spacing = 10 };
            general.Children.Add(SettingsHeading(L.Text("Format")));
            AddFormat(L.Text("Resolution"), draft.Resolution, VideoSettings.Resolutions, value => draft = draft with { Resolution = value },
                VideoSettings.NormalizeResolution, "Enter a resolution like 1280x720, or leave it blank.");
            AddFormat(L.Text("AspectRatio"), draft.AspectRatio, VideoSettings.AspectRatios, value => draft = draft with { AspectRatio = value },
                value => VideoSettings.ValidAspectRatio(value) ? value : null, "Enter an aspect ratio like 16:9, or leave it blank.");
            general.Children.Add(SettingsHeading(L.Text("Output")));
            AddNumber(L.Text("NumberOfVideos"), draft.Count, 1, VideoSettings.MaxCount, whole: true, n => draft = draft with { Count = (int?)n }, "1");
            AddNumber(L.Text("MaxVideosPerRequest"), draft.MaxVideosPerCall, 1, VideoSettings.MaxCount, whole: true, n => draft = draft with { MaxVideosPerCall = (int?)n });
            general.Children.Add(SettingsHeading(L.Text("Properties")));
            AddNumber(L.Text("DurationSeconds"), draft.Duration, 0.001, double.MaxValue, whole: false, n => draft = draft with { Duration = n });
            AddNumber(L.Text("FramesPerSecond"), draft.Fps, 0.001, double.MaxValue, whole: false, n => draft = draft with { Fps = n });
            AddNumber(L.Text("Seed"), draft.Seed, int.MinValue, int.MaxValue, whole: true, n => draft = draft with { Seed = (int?)n });
            var audio = new ComboBox {  HorizontalAlignment = HorizontalAlignment.Stretch, ItemsSource = new[] { "Default", "On", "Off" },
                SelectedIndex = draft.GenerateAudio switch { true => 1, false => 2, _ => 0 } }.Localize(ComboBox.HeaderProperty, "GenerateAudio");
            general.Children.Add(audio);
            read.Add(() => { draft = draft with { GenerateAudio = audio.SelectedIndex switch { 1 => true, 2 => false, _ => null } }; return null; });

            var frames = new StackPanel { Spacing = 12 };
            frames.Children.Add(Caption("Use image files to guide the start or end of the video. Frames and composer attachments share a 10 MB limit."));
            frames.Children.Add(FrameField(L.Text("FirstFrame"), () => first, () => last, file => first = file));
            frames.Children.Add(FrameField(L.Text("LastFrame"), () => last, () => first, file => last = file));
            var sections = new List<(string, FrameworkElement)> { ("General", general), ("Frames", frames) };
            foreach (var form in VideoModelChoices().Select(model => ProviderDirectory.Form(model, "video", "/api/videos"))
                .OfType<ProviderFormDefinition>().DistinctBy(form => form.Provider))
            {
                ProviderSchemaEditor? editor = null;
                editor = new(form.Schema, draft.ByProvider.GetValueOrDefault(form.Provider) ?? new(), () =>
                {
                    var options = new Dictionary<string, System.Text.Json.Nodes.JsonObject>(draft.ByProvider, StringComparer.Ordinal)
                    { [form.Provider] = editor!.Draft };
                    draft = draft with { ByProvider = options };
                });
                sections.Add((ModelPickerPresentation.ProviderLabel(form.Provider), editor.View));
            }
            host.Content = TopSections(L.Text("VideoSettingsSections"), sections.ToArray());

            void AddFormat(string label, string? initial, IReadOnlyList<string> choices, Action<string?> set, Func<string, string?> parse, string error)
            {
                var field = new ComboBox { Header = label, IsEditable = true, HorizontalAlignment = HorizontalAlignment.Stretch,
                    ItemsSource = choices,  Text = initial ?? "" }.Localize(ComboBox.PlaceholderTextProperty, "Default");
                general.Children.Add(field);
                read.Add(() =>
                {
                    var value = field.Text?.Trim();
                    if (string.IsNullOrEmpty(value)) { set(null); return null; }
                    if (parse(value) is not { } normalized) return error;
                    set(normalized);
                    return null;
                });
            }

            void AddNumber(string label, double? initial, double min, double max, bool whole, Action<double?> set, string placeholder = "Default")
            {
                var field = new TextBox { Header = label, PlaceholderText = placeholder, Text = initial?.ToString(CultureInfo.CurrentCulture) ?? "" };
                general.Children.Add(field);
                read.Add(() =>
                {
                    if (string.IsNullOrWhiteSpace(field.Text)) { set(null); return null; }
                    if (!double.TryParse(field.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var value) || !double.IsFinite(value)
                        || value < min || value > max || whole && Math.Truncate(value) != value)
                        return whole ? $"{label}: enter a whole number from {min} to {max}." : $"{label}: enter a number of at least {min}.";
                    set(value);
                    return null;
                });
            }
        }

        FrameworkElement FrameField(string label, Func<VideoFile?> current, Func<VideoFile?> other, Action<VideoFile?> set)
        {
            var panel = new StackPanel { Spacing = 6 };
            panel.Children.Add(SettingsHeading(label));
            var name = Caption(current()?.Name ?? L.Text("NoFileSelected"));
            AutomationProperties.SetLiveSetting(name, AutomationLiveSetting.Polite);
            panel.Children.Add(name);
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var choose = new Button().Localize(ContentControl.ContentProperty, "ChooseImage");
            AutomationProperties.SetName(choose, L.Text("ChooseImage67f02", label.ToLowerInvariant()));
            var remove = IconButton(L.Ref("Remove", label.ToLowerInvariant()), Icon.Dismiss);
            actions.Children.Add(choose);
            actions.Children.Add(remove);
            panel.Children.Add(actions);
            remove.Click += (_, _) => { if (!pickingFrame) { set(null); Refresh(); } };
            choose.Click += async (_, _) =>
            {
                if (pickingFrame || !Current()) return;
                pickingFrame = true;
                choose.IsEnabled = reset.IsEnabled = false;
                if (dialog is not null) dialog.IsPrimaryButtonEnabled = false;
                try
                {
                    if (await ImagePicker().PickSingleFileAsync() is not { } file || !open || !Current()) return;
                    var remaining = VideoDraft.ByteLimit - _videoReferences.OfType<VideoFile>().Sum(item => item.Bytes.LongLength) - (other()?.Bytes.LongLength ?? 0L);
                    var media = await ReadVideoFileAsync(file, remaining);
                    if (open && Current()) { set(media); feedback.IsOpen = false; }
                }
                catch (Exception error) { if (open && Current()) ShowNotice(feedback, Problem(error)); }
                finally
                {
                    pickingFrame = false;
                    if (open)
                    {
                        choose.IsEnabled = reset.IsEnabled = true;
                        if (dialog is not null) dialog.IsPrimaryButtonEnabled = Current();
                        Refresh();
                    }
                }
            };
            Refresh();
            return panel;

            void Refresh()
            {
                name.Text = current()?.Name ?? L.Text("NoFileSelected");
                remove.Visibility = current() is null ? Visibility.Collapsed : Visibility.Visible;
            }
        }
    }
}

using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using Windows.System;
using Icon = FluentIcons.Common.Icon;
using static Streaik.Client.AgentFields;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private async Task<bool> ShowAgentDialogAsync(AppAgentEntry? entry = null, CatalogItem? hosted = null, bool edit = false)
    {
        if (hosted is not null) edit = false;
        if (!CanShowSettings || (edit && (!CanChangeConnection || _agentLibraryIssue is not null))) return false;
        if (entry is not null)
        {
            if (FindLocalAgent(entry.Key) is not { } current) return false;
            entry = current;
        }
        var profile = _edition.Profile;
        var directory = hosted is null ? null : _edition.AgentDirectory;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var form = new AgentForm(this, entry, hosted, edit, lifetime.Token);
        var saved = false;
        var switchToEdit = false;
        var task = ShowSettingsDialogAsync(edit ? L.Text("Agent") : entry?.Definition.Name ?? hosted?.Name ?? "",
            form.View, 750, 540, dialog =>
            {
                if (!edit && (entry is null || !CanChangeConnection || _agentLibraryIssue is not null)) return;
                if (edit) dialog.CloseButtonText = L.Text("Cancel");
                dialog.PrimaryButtonText = L.Text(edit ? "Save" : "AgentEditAction");
                dialog.PrimaryButtonClick += (_, args) =>
                {
                    if (_closed || !CanChangeConnection || profile != _edition.Profile)
                    { args.Cancel = true; form.Error(L.Text("AgentProfileChanged")); return; }
                    if (!edit) { switchToEdit = true; return; }
                    if (!form.TryBuild(out var definition)) { args.Cancel = true; return; }
                    try
                    {
                        ChangeAgentLibrary(profile, library => library.Save(_appAgentCatalog, entry, definition!));
                        saved = true;
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or ClientFailure or JsonException)
                    { args.Cancel = true; form.Error(L.Text("SaveAgentFailed")); return; }
                };
            });
        var load = hosted is null ? Task.CompletedTask : LoadHostedAsync(hosted.Id);
        try { await task; }
        finally { lifetime.Cancel(); await load; }
        return switchToEdit ? await ShowAgentDialogAsync(entry, edit: true) : saved;

        async Task LoadHostedAsync(string id)
        {
            if (directory is null) { form.Status(L.Text("AgentDetailsUnavailable")); return; }
            form.Status(L.Text("LoadingAgentDetails"));
            try
            {
                var item = await directory.AgentDetailsAsync(id, lifetime.Token);
                if (!IsCurrent()) return;
                var data = item.ValueKind == JsonValueKind.Object ? JsonObject.Create(item) : null;
                form.SetHostedDetails(data);
                form.Status(data?["agent"] is JsonObject ? "" : L.Text("AgentDetailsUnavailable"));
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (Exception error) when (error is ClientFailure or HttpRequestException or IOException or JsonException or OperationCanceledException)
            { if (IsCurrent()) form.Status(Problem(error)); }
        }

        bool IsCurrent() => !_closed && !lifetime.IsCancellationRequested && directory == _edition.AgentDirectory && profile == _edition.Profile;
    }

    private sealed partial class AgentForm
    {
        private const string General = "General", ModelsSection = "Models", Details = "AgentDetailsTab", Realtime = "Realtime", ModelContext = "ModelContext",
            Skills = "Skills", Tools = "Tools", Configuration = "Configuration", Plugins = "Plugins";
        private static readonly string[] EditSections = [General, ModelsSection, Details, Realtime, ModelContext, Tools, Configuration, Skills, Plugins];
        private static readonly string[] DetailsSections = [General, ModelsSection, Details, Realtime, ModelContext, Skills, Tools, Configuration];
        private readonly MainWindow _window;
        private readonly AppAgentEntry? _entry;
        private readonly CatalogItem? _hosted;
        private readonly bool _edit;
        private readonly CancellationToken _token;
        private readonly NavigationView _tabs;
        private readonly string[] _sectionOrder;
        private readonly Dictionary<string, StackPanel> _sections = new(StringComparer.Ordinal);
        private readonly InfoBar _feedback = new() { IsClosable = false };
        private readonly CatalogItem[] _catalog;
        private JsonObject _data;
        private JsonObject? _hostedDetails;
        private readonly Dictionary<string, (TextBox Input, string Initial, JsonNode? Original)> _requiredInputs = new(StringComparer.Ordinal);
        private readonly List<(string Section, Func<string?> Validate)> _validation = [];
        private readonly List<Action> _commit = [];
        public Grid View { get; } = new();

        public AgentForm(MainWindow window, AppAgentEntry? entry, CatalogItem? hosted, bool edit, CancellationToken token)
        {
            (_window, _entry, _hosted, _edit, _token) = (window, entry, hosted, edit, token);
            _data = Read(entry?.Definition);
            _catalog = window._models.Concat(window._directModels).DistinctBy(model => (model.Id, model.Type))
                .OrderBy(model => model.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
            if (hosted is not null) { _data["name"] = hosted.Name; _data["description"] = hosted.Description; }
            _tabs = SectionNavigation(L.Text("AgentDetailsSections"));
            _sectionOrder = edit ? EditSections : DetailsSections;
            foreach (var section in _sectionOrder)
            {
                var panel = new StackPanel { Spacing = 10 };
                _sections.Add(section, panel);
                var icon = section switch
                {
                    General => Icon.Settings, ModelsSection => Icon.Box, Details => Icon.Info, Realtime => Icon.Pulse,
                    ModelContext => ModelContextIcon, Skills => SkillsIcon, Tools => Icon.Wrench, _ => Icon.Options
                };
                AddSection(_tabs, L.Text(section), SettingsScroll(panel), edit ? null : FluentIconOf(icon));
            }
            View.RowDefinitions.Add(new() { Height = GridLength.Auto });
            View.RowDefinitions.Add(new() { Height = GridLength.Auto });
            View.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
            Place(View, _tabs, 0);
            Place(View, _feedback, 1);
            Place(View, SectionContent(_tabs), 2);
            Render();
        }

        public void SetHostedDetails(JsonObject? details)
        {
            _hostedDetails = details;
            if (details?["agent"] is JsonObject agent) _data = agent;
            Render();
        }

        private void Render()
        {
            _validation.Clear();
            _commit.Clear();
            _requiredInputs.Clear();
            foreach (var panel in _sections.Values) panel.Children.Clear();
            BuildGeneral(_sections[General]);
            BuildModels(_sections[ModelsSection]);
            BuildDetails(_sections[Details]);
            BuildRealtime(_sections[Realtime]);
            BuildModelContext(_sections[ModelContext]);
            BuildSkills(_sections[Skills]);
            BuildTools(_sections[Tools]);
            BuildConfiguration(_sections[Configuration]);
            if (_edit) BuildPlugins(_sections[Plugins]);
            RefreshProviders();
        }

        public void Status(string text) => Feedback(text, InfoBarSeverity.Informational);
        public void Error(string text) => Feedback(text, InfoBarSeverity.Error);

        private void Feedback(string text, InfoBarSeverity severity)
        {
            _feedback.Severity = severity;
            _feedback.Message = text;
            _feedback.IsOpen = text.Length > 0;
        }

        public bool TryBuild(out AppAgentDefinition? definition)
        {
            definition = null;
            if (_attachingSkill) return Invalid(Skills, L.Text("AttachingAgentSkill"));
            if (_attachingPlugin) return Invalid(Plugins, L.Text("AttachingAgentPlugin"));
            foreach (var (key, (input, initial, original)) in _requiredInputs)
            {
                if (!input.IsReadOnly) Set(_data, key, input.Text == initial ? original?.DeepClone()
                    : JsonValue.Create(key == "name" ? input.Text.Trim() : input.Text));
            }
            if (new[] { "name", "description", "instructions" }.Any(key => string.IsNullOrWhiteSpace(Text(_data[key]))))
                return Invalid(General, L.Text("AgentRequiredFields"));
            foreach (var (section, validate) in _validation)
                if (validate() is { } issue) return Invalid(section, issue);
            foreach (var commit in _commit) commit();
            try { definition = ToDefinition(_data); }
            catch (JsonException) { return Invalid(General, L.Text("SaveAgentFailed")); }
            return true;
        }

        private bool Invalid(string section, string message)
        {
            _tabs.SelectedItem = _tabs.MenuItems[Array.IndexOf(_sectionOrder, section)];
            Error(message);
            return false;
        }

        private void BuildGeneral(StackPanel panel)
        {
            if (!_edit)
            {
                Display(panel, "ID", _entry?.Id ?? _hosted?.Id ?? "");
                Display(panel, "Source", AgentSource(_entry));
            }
            Required("Name", "name", fallback: _hosted?.Name, editable: _entry?.IsLocal != false);
            if (_edit && _window._edition.Profile is null) panel.Children.Add(BodyText(L.Text("GuestAgentEditHint")));
            Required("Description", "description", lines: 2, fallback: _hosted?.Description);
            Required("Instructions", "instructions", lines: 5);
            StringField(panel, "ArgumentHint", _data, "argumentHint", trim: true);

            void Required(string label, string key, int lines = 1, string? fallback = null, bool editable = true)
            {
                if (Field(panel, label, NonEmpty(Text(_data[key])) ?? fallback ?? "", apply: null, lines, editable) is { } input)
                    _requiredInputs.Add(key, (input, input.Text, _data[key]?.DeepClone()));
            }
        }

        private void BuildModels(StackPanel panel)
        {
            var rows = new StackPanel { Spacing = 6 };
            panel.Children.Add(rows);
            var removed = new List<JsonObject>();
            var available = Array.Empty<CatalogItem>();
            Button? add = null;
            if (_edit)
            {
                add = new Button { Content = L.Text("AddModel"), Flyout = AgentModelPicker(() => available, model =>
                {
                    var saved = removed.FindIndex(item => Matches(item, model));
                    var next = saved >= 0 ? removed[saved] : ModelData(model);
                    if (saved >= 0) removed.RemoveAt(saved);
                    Changed([..Models(_data), next]);
                }) };
                panel.Children.Add(add);
            }
            RefreshModels();

            void RefreshModels()
            {
                rows.Children.Clear();
                var list = Models(_data);
                for (var i = 0; i < list.Length; i++)
                {
                    var index = i;
                    var model = list[i];
                    var id = Text(model["id"]);
                    var type = Text(model["type"]);
                    var row = Group(rows, ModelPickerPresentation.Label(AgentCatalogModel(model)), raw: true);
                    if (id.Length > 0) ToolTipService.SetToolTip(row, id);
                    if (type.Length > 0) row.Children.Add(BodyText(type));
                    if (!_edit) continue;
                    var actions = new StackPanel { Spacing = 6, Orientation = Orientation.Horizontal };
                    row.Children.Add(actions);
                    ActionButton(actions, "MoveUp", () => Move(index, index - 1)).IsEnabled = i > 0;
                    ActionButton(actions, "MoveDown", () => Move(index, index + 1)).IsEnabled = i + 1 < list.Length;
                    ActionButton(actions, "Remove", () =>
                    {
                        removed.Add(model);
                        Changed(list.Where((_, j) => j != index).ToArray());
                    });
                }
                if (list.Length == 0) Empty(rows, "NoAgentModels");
                if (add is null) return;
                available = _catalog.Where(model => !model.Tags.Contains("realtime") && model.Type is
                    ("language" or "decision" or "transcription" or "image" or "video" or "speech" or "text-to-speech")
                    && !list.Any(saved => Matches(saved, model))).ToArray();
                add.Visibility = available.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
                if (available.Length == 0) Empty(rows, "NoAvailableAgentModels");

                void Move(int from, int to) { (list[to], list[from]) = (list[from], list[to]); Changed(list); }
            }

            void Changed(JsonObject[] next) { SetModels(_data, next); RefreshModels(); RefreshProviders(); }
        }

        private static bool Matches(JsonObject saved, CatalogItem model) => Text(saved["id"]) == model.Id
            && (Text(saved["type"]) is "" || Text(saved["type"]) == model.Type);

        private CatalogItem AgentCatalogModel(JsonObject model)
        {
            var id = Text(model["id"]);
            var type = Text(model["type"]);
            var catalog = _catalog.FirstOrDefault(item => item.Id == id && item.Type == (type.Length == 0 ? "language" : type))
                ?? (type.Length == 0 ? _catalog.FirstOrDefault(item => item.Id == id) : null)
                ?? new CatalogItem(id, id, null, [], type.Length == 0 ? "language" : type);
            return string.IsNullOrEmpty(catalog.Type) ? catalog with { Type = "language" } : catalog;
        }

        private static JsonObject ModelData(CatalogItem model) => new() { ["id"] = model.Id, ["type"] = model.Type };
        private static string ModelName(CatalogItem model) => model.Id == model.Name ? model.Id : $"{model.Name} ({model.Id})";

        private void BuildDetails(StackPanel panel)
        {
            if (!_edit && _hostedDetails?["created"] is JsonValue created && created.TryGetValue<long>(out var seconds)
                && seconds is >= -62135596800 and <= 253402300799)
                Display(panel, "Created", DateTimeOffset.FromUnixTimeSeconds(seconds).ToLocalTime().ToString("d"));
            Field(panel, "Owner", NonEmpty(Text(_data["owned_by"])) ?? Text(_hostedDetails?["owned_by"]),
                value => Set(_data, "owned_by", NonEmpty(value.Trim())));
            var routes = Enum.GetValues<ChatProtocol>().Where(route => route is not ChatProtocol.ApiChat)
                .Select(route => (route.Path(), "/" + route.Path()));
            var transport = Text(_data["transport"]);
            Choice(panel, "Route", transport.TrimStart('/'), [("", L.Text("Default")), ..routes], value => Set(_data, "transport", NonEmpty(value)));
            BuildTags(Group(panel, "Tags"));
            BuildIcons(Group(panel, "Icons"));
        }

        private void BuildTags(StackPanel panel)
        {
            var tags = Strings(_data["tags"]).ToList();
            if (tags.Count == 0 && _hosted is not null) tags.AddRange(_hosted.Tags);
            var chips = new ObservableCollection<FrameworkElement>();
            var list = new ItemsRepeater
            {
                ItemsSource = chips,
                Layout = new LinedFlowLayout { LineHeight = 34, LineSpacing = 6, MinItemSpacing = 6 }
            };
            panel.Children.Add(list);
            var input = Input("AgentTag", "", 1);
            input.Header = null;
            input.PlaceholderText = L.Text("AgentTag");
            var add = new Button { Content = L.Text("AddAgentTag"), IsEnabled = false, VerticalAlignment = VerticalAlignment.Center };
            foreach (var tag in tags) chips.Add(Chip(tag));
            if (!_edit) { if (tags.Count == 0) Empty(panel, "NoAgentSettings"); return; }

            var addRow = new Grid { ColumnSpacing = 8 };
            addRow.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            addRow.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            addRow.Children.Add(input);
            Grid.SetColumn(add, 1);
            addRow.Children.Add(add);
            panel.Children.Add(addRow);
            add.Click += (_, _) => AddTag();
            input.TextChanged += (_, _) => add.IsEnabled = CanAdd();
            input.KeyDown += (_, args) =>
            {
                if (args.Key != VirtualKey.Enter) return;
                args.Handled = true;
                AddTag();
            };

            bool CanAdd() => input.Text.Trim() is { Length: > 0 } tag && !tags.Contains(tag, StringComparer.OrdinalIgnoreCase);

            void AddTag()
            {
                if (!CanAdd()) return;
                var tag = input.Text.Trim();
                tags.Add(tag);
                chips.Add(Chip(tag));
                _data["tags"] = ArrayOf(tags);
                input.Text = "";
                input.Focus(FocusState.Programmatic);
            }

            FrameworkElement Chip(string tag)
            {
                var text = new TextBlock { Text = tag, MaxWidth = 240, TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center };
                if (!_edit) return new Border { Child = text, Padding = new(8, 4, 8, 4) };
                var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                content.Children.Add(text);
                content.Children.Add(new TextBlock { Text = "×", VerticalAlignment = VerticalAlignment.Center });
                var chip = new Button { Content = content, Padding = new(10, 4, 8, 4), CornerRadius = new(16) };
                var removeLabel = L.Text("Remove", tag);
                AutomationProperties.SetName(chip, removeLabel);
                ToolTipService.SetToolTip(chip, removeLabel);
                chip.Click += (_, _) =>
                {
                    var index = chips.IndexOf(chip);
                    if (index < 0) return;
                    input.Focus(FocusState.Programmatic);
                    chips.RemoveAt(index);
                    tags.RemoveAt(index);
                    _data["tags"] = ArrayOf(tags);
                    add.IsEnabled = CanAdd();
                };
                return chip;
            }
        }

        private void BuildIcons(StackPanel panel)
        {
            var list = _data["icons"] as JsonArray ?? new();
            var rows = new StackPanel { Spacing = 8 };
            panel.Children.Add(rows);
            Refresh();
            if (!_edit) return;
            var url = Input("IconUrl", "", 1);
            panel.Children.Add(url);
            var pickedTheme = "";
            Choice(panel, "IconTheme", "", Themes(), value => pickedTheme = value);
            ActionButton(panel, "AddIcon", () =>
            {
                var src = url.Text.Trim();
                if (!Uri.TryCreate(src, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length > 0)
                { Error(L.Text("AgentIconUrlInvalid")); return; }
                if (list.Parent is null) _data["icons"] = list;
                var icon = new JsonObject { ["src"] = src };
                Set(icon, "theme", NonEmpty(pickedTheme));
                list.Add(icon);
                url.Text = "";
                Feedback("", InfoBarSeverity.Informational);
                Refresh();
            });

            void Refresh()
            {
                rows.Children.Clear();
                foreach (var icon in list.OfType<JsonObject>())
                {
                    var src = Text(icon["src"]);
                    if (src.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) src = L.Text("EmbeddedIcon");
                    var row = Group(rows, src, raw: true);
                    Choice(row, "IconTheme", Text(icon["theme"]), Themes(), value => Set(icon, "theme", NonEmpty(value)));
                    if (_edit) ActionButton(row, "RemoveIcon", () => { list.Remove(icon); Refresh(); });
                }
                if (!_edit && rows.Children.Count == 0) Empty(rows, "NoAgentSettings");
            }

            static (string, string)[] Themes() => [("", L.Text("AnyTheme")), ("light", L.Text("Light")), ("dark", L.Text("Dark"))];
        }

        private void BuildRealtime(StackPanel panel)
        {
            var transcription = Group(panel, "Transcription");
            var savedTranscription = _data["transcription"] as JsonObject;
            var sensitivity = new NumberBox { Header = "Turn sensitivity", Minimum = 0, Maximum = 1, SmallChange = 0.01,
                LargeChange = 0.1, PlaceholderText = "0.5", IsEnabled = _edit };
            void ShowSensitivity()
            {
                var current = _data["transcription"] as JsonObject;
                sensitivity.Visibility = Text(current?["id"]).StartsWith("vatistech/vatis_ro_", StringComparison.Ordinal) ? Visibility.Visible : Visibility.Collapsed;
                sensitivity.Value = (current?["providerMetadata"] as JsonObject)?["vatistech"] is JsonObject settings
                    && settings["turn_sensitivity"] is JsonValue value && value.TryGetValue<double>(out var number) ? number : double.NaN;
            }
            AudioModel(transcription, "TranscriptionModel", Text(savedTranscription?["id"]).StartsWith("speechall/", StringComparison.Ordinal) ? null : savedTranscription,
                model => { Set(_data, "transcription", model); ShowSensitivity(); }, model => model.Type == "transcription" && model.Tags.Contains("realtime")
                    && !model.Id.StartsWith("superagentslabs/", StringComparison.Ordinal)
                    && (!model.Id.StartsWith("vatistech/", StringComparison.Ordinal) || model.Id.StartsWith("vatistech/vatis_ro_", StringComparison.Ordinal))
                    && !model.Id.StartsWith("speechall/", StringComparison.Ordinal));
            ShowSensitivity();
            transcription.Children.Add(sensitivity);
            if (_edit) _commit.Add(() =>
            {
                if (sensitivity.Visibility != Visibility.Visible || _data["transcription"] is not JsonObject current) return;
                var metadata = current["providerMetadata"] as JsonObject ?? new();
                var options = metadata["vatistech"] as JsonObject ?? new();
                if (double.IsFinite(sensitivity.Value)) options["turn_sensitivity"] = sensitivity.Value;
                else options.Remove("turn_sensitivity");
                SetChild(metadata, "vatistech", options);
                SetChild(current, "providerMetadata", metadata);
            });
            var speech = Group(panel, "Speech");
            var speechData = _data["speech"] as JsonObject ?? new();
            void CommitSpeech() { SetChild(_data, "speech", speechData); }
            AudioModel(speech, "SpeechModel", speechData["model"],
                model => { Set(speechData, "model", model); CommitSpeech(); }, model => model.Type is "speech" or "text-to-speech");
            StringField(speech, "Voice", speechData, "voice", changed: CommitSpeech);
            StringField(speech, "SpeechInstructions", speechData, "instructions", lines: 3, changed: CommitSpeech);
            StringField(speech, "Language", speechData, "language", changed: CommitSpeech);
            var format = speechData["outputFormat"] as JsonObject ?? new();
            void CommitFormat() { SetChild(speechData, "outputFormat", format); CommitSpeech(); }
            NumericField(speech, "Speed", speechData, "speed", CommitSpeech, integer: false);
            var type = StringField(speech, "AudioFormat", format, "type", trim: true, changed: CommitFormat);
            var rate = NumericField(speech, "SampleRateHz", format, "rate", CommitFormat, integer: true);
            if (_edit && type is not null && rate is not null)
            {
                var initialType = type.Text;
                var initialRate = rate.Text;
                _validation.Add((Realtime, () =>
                {
                    var mime = type.Text.Trim();
                    if (type.Text != initialType && mime.Length > 0 && (!System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(mime, out var parsed)
                        || !mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) || parsed.Parameters.Count > 0 || mime.Contains('*')))
                        return L.Text("AgentAudioFormatInvalid");
                    if ((type.Text != initialType || rate.Text != initialRate) && mime.Length == 0 && !string.IsNullOrWhiteSpace(rate.Text))
                        return L.Text("AgentAudioFormatRequired");
                    return null;
                }));
            }
        }

        private void AudioModel(StackPanel panel, string label, JsonNode? saved, Action<JsonNode?> apply, Func<CatalogItem, bool> filter)
        {
            var initial = saved as JsonObject;
            var id = Text(initial?["id"]);
            var choices = _catalog.Where(filter).DistinctBy(model => model.Id).ToDictionary(model => model.Id, StringComparer.Ordinal);
            Choice(panel, label, id, [("", L.Text("None")), ..choices.Values.Select(model => (model.Id, ModelName(model)))],
                value => apply(value.Length == 0 ? null : value == id ? initial?.DeepClone() : ModelData(choices[value])));
        }

        private TextBox? NumericField(StackPanel panel, string label, JsonObject obj, string key, Action commit, bool integer)
        {
            var initial = Scalar(obj[key]);
            var original = obj[key]?.DeepClone();
            var value = Field(panel, label, initial, apply: null);
            if (value is null) return null;
            JsonNode? next = original;
            var touched = false;
            _validation.Add((Realtime, () =>
            {
                if (value.Text == initial) { next = original; return null; }
                var text = value.Text.Trim();
                if (text.Length == 0) next = null;
                else if (integer && int.TryParse(text, NumberStyles.Integer, CultureInfo.CurrentCulture, out var whole) && whole > 0) next = JsonValue.Create(whole);
                else if (!integer && double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out var number) && double.IsFinite(number) && number > 0) next = JsonValue.Create(number);
                else return L.Text(integer ? "AgentSampleRateInvalid" : "AgentSpeechSpeedInvalid");
                return null;
            }));
            _commit.Add(() =>
            {
                if (!touched && value.Text == initial) return;
                touched = true;
                Set(obj, key, next?.DeepClone());
                commit();
            });
            return value;
        }

        private static string Scalar(JsonNode? node) => node is JsonValue value && value.TryGetValue<double>(out var number)
            ? number.ToString(CultureInfo.CurrentCulture) : Text(node);

        private static void SetChild(JsonObject parent, string key, JsonObject child)
        {
            if (child.Count == 0) parent.Remove(key);
            else if (child.Parent is null) parent[key] = child;
        }

        private TextBox? StringField(StackPanel panel, string label, JsonObject data, string key, int lines = 1, bool trim = false, Action? changed = null)
            => Field(panel, label, Text(data[key]), value => { Set(data, key, NonEmpty(trim ? value.Trim() : value)); changed?.Invoke(); }, lines);

        private TextBox? Field(StackPanel panel, string label, string value, Action<string>? apply, int lines = 1, bool editable = true)
        {
            if (!_edit) { Display(panel, label, value); return null; }
            var box = Input(label, value, lines);
            box.IsReadOnly = !editable;
            panel.Children.Add(box);
            if (editable && apply is not null) box.TextChanged += (_, _) => apply(box.Text);
            return box;
        }

        private static TextBox Input(string label, string value, int lines)
        {
            var box = new TextBox { Header = L.Text(label), Text = value, AcceptsReturn = lines > 1,
                TextWrapping = lines > 1 ? TextWrapping.Wrap : TextWrapping.NoWrap, MinHeight = lines > 1 ? 32 + lines * 19 : 0,
                HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 0 };
            AutomationProperties.SetName(box, L.Text(label));
            return box;
        }

        private ComboBox? Choice(StackPanel panel, string label, string value, (string Key, string Label)[] choices,
            Action<string> change, bool enabled = true)
        {
            if (!_edit) { Display(panel, label, choices.FirstOrDefault(item => item.Key == value).Label ?? value); return null; }
            var box = new ComboBox { Header = L.Text(label), HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 0, IsEnabled = enabled };
            AutomationProperties.SetName(box, L.Text(label));
            if (!choices.Any(item => item.Key == value)) choices = [..choices, (value, value)];
            foreach (var choice in choices) box.Items.Add(new ComboBoxItem { Content = choice.Label, Tag = choice.Key });
            box.SelectedIndex = Array.FindIndex(choices, item => item.Key == value);
            box.SelectionChanged += (_, _) => { if (box.SelectedItem is ComboBoxItem { Tag: string selected }) change(selected); };
            panel.Children.Add(box);
            return box;
        }

        private static void Display(StackPanel panel, string label, string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            panel.Children.Add(new SettingsCard { Header = L.Text(label), Content = ReadOnlyText(value), ContentAlignment = ContentAlignment.Vertical });
        }

        private static StackPanel Group(StackPanel parent, string label, bool raw = false)
        {
            var group = SettingsPanel(raw ? label : L.Text(label));
            parent.Children.Add(group);
            return group;
        }

        private static Button ActionButton(StackPanel parent, string label, Action click)
        {
            var button = new Button { Content = L.Text(label) };
            button.Click += (_, _) => click();
            parent.Children.Add(button);
            return button;
        }

        private void StringList(StackPanel panel, string label, string[] initial, Action<string[]> apply)
        {
            if (!_edit) { if (initial.Length > 0) panel.Children.Add(ReadOnlyText(string.Join(" · ", initial))); else Empty(panel, "NoAgentSettings"); return; }
            var input = Input(label, string.Join("\r\n", initial), 3);
            input.TextChanged += (_, _) => apply(Lines(input.Text));
            panel.Children.Add(input);
        }

        private static string[] Lines(string text) => text.Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        private static JsonArray ArrayOf(IEnumerable<string> values) => new(values.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray());
        private static string? NonEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;
        private static void Empty(StackPanel panel, string key) => panel.Children.Add(BodyText(L.Text(key)));
    }
}

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace Streaik.Windows;

internal sealed record NativeField(Func<JsonNode?> Read, Action<JsonNode?> Write)
{
    public string? Text => Read() is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    public bool? Flag => Read() is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;
    public JsonObject? Object => Read() as JsonObject;
    public JsonArray? Array => Read() as JsonArray;
    public NativeField At(string key) => new(() => Object?[key], next =>
    {
        var parent = Object;
        if (parent is null)
        {
            if (next is null) return;
            Write(parent = new JsonObject());
        }
        Set(parent, key, next);
    });

    public static void Set(JsonObject parent, string key, JsonNode? value)
    {
        if (value is null) parent.Remove(key);
        else parent[key] = value;
    }

    public void ToggleMember(string key, bool enabled)
    {
        var values = Array ?? new();
        for (var i = values.Count - 1; i >= 0; i--)
            if (values[i] is JsonValue v && v.TryGetValue<string>(out var text) && text == key) values.RemoveAt(i);
        if (enabled) values.Add(key);
        if (values.Count == 0) Write(null);
        else if (!ReferenceEquals(Array, values)) Write(values);
    }

    public bool HasMember(string key) => Array?.Any(value => value is JsonValue v && v.TryGetValue<string>(out var text) && text == key) == true;

    public NativeField Typed(string type) => new(() => Find(type).Item, next =>
    {
        var (index, _) = Find(type);
        var items = Array ?? new();
        if (next is JsonObject item)
        {
            item["type"] = type;
            if (index < 0) items.Add(item);
            else items[index] = item;
        }
        else if (index >= 0) items.RemoveAt(index);
        if (items.Count == 0) Write(null);
        else if (!ReferenceEquals(Array, items)) Write(items);
    });

    private (int Index, JsonObject? Item) Find(string type)
    {
        if (Array is { } array)
            foreach (var (index, value) in array.Index())
                if (value is JsonObject item && item["type"] is JsonValue v && v.TryGetValue<string>(out var text) && text == type)
                    return (index, item);
        return (-1, null);
    }
}

/// <summary>Native reusable settings surface. Only structural regions rebuild; typing never recreates a field.</summary>
internal sealed class ChatProviderFields(StackPanel panel, Action<Action> edit)
{
    private readonly List<Action> _refresh = [];
    public StackPanel Panel => panel;
    public void Refresh() { foreach (var action in _refresh) action(); }
    public ChatProviderFields Into(StackPanel body)
    {
        var child = new ChatProviderFields(body, edit);
        _refresh.Add(child.Refresh);
        return child;
    }

    public ChatProviderFields Card(string name, string title, ToggleSwitch? header = null, bool expandable = true, bool expanded = false)
    {
        var body = new StackPanel { Spacing = 10 };
        if (expandable)
        {
            var expander = new SettingsExpander
            {
                Name = name, Header = title, ItemsHeader = new Border { Padding = new(16, 12, 16, 16), Child = body },
                IsExpanded = expanded, HorizontalContentAlignment = HorizontalAlignment.Stretch, HorizontalAlignment = HorizontalAlignment.Stretch
            };
            if (header is not null)
            {
                expander.Content = header;
                header.Toggled += (_, _) => { if (header.IsOn) expander.IsExpanded = true; };
            }
            panel.Children.Add(expander);
        }
        else panel.Children.Add(new SettingsCard { Name = name, Header = title, Content = header });
        return Into(body);
    }

    public void Group(string heading, Action<ChatProviderFields> build)
    {
        var section = new StackPanel { Spacing = 8 };
        var title = new TextBlock { Text = heading, TextWrapping = TextWrapping.Wrap, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level3);
        section.Children.Add(title);
        panel.Children.Add(section);
        build(Into(section));
    }

    public void Pair(Action<ChatProviderFields> left, Action<ChatProviderFields> right)
    {
        var grid = new Grid { ColumnSpacing = 12, RowSpacing = 8 };
        var first = new StackPanel { Spacing = 8 };
        var second = new StackPanel { Spacing = 8 };
        grid.Children.Add(first);
        grid.Children.Add(second);
        Arrange(false);
        grid.SizeChanged += (_, args) => Arrange(args.NewSize.Width >= 420);
        panel.Children.Add(grid);
        left(Into(first));
        right(Into(second));

        void Arrange(bool wide)
        {
            if (grid.ColumnDefinitions.Count == (wide ? 2 : 1)) return;
            grid.ColumnDefinitions.Clear();
            grid.RowDefinitions.Clear();
            grid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            if (wide) grid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            else grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            Grid.SetColumn(second, wide ? 1 : 0);
            Grid.SetRow(second, wide ? 0 : 1);
        }
    }

    public void Region<TKey>(Func<TKey> key, Action<ChatProviderFields, TKey> build)
    {
        var slot = new StackPanel();
        panel.Children.Add(slot);
        ChatProviderFields? child = null;
        TKey last = default!;
        void Update()
        {
            var next = key();
            if (child is null || !EqualityComparer<TKey>.Default.Equals(next, last))
            {
                last = next;
                slot.Children.Clear();
                var body = new StackPanel { Spacing = 10 };
                child = new(body, edit);
                build(child, next);
                slot.Visibility = body.Children.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
                slot.Children.Add(body);
            }
            child.Refresh();
        }
        _refresh.Add(Update);
        Update();
    }

    public void When(Func<bool> condition, Action<ChatProviderFields> build) => Region(condition, (fields, active) => { if (active) build(fields); });

    // Rebuild on toggle so fields reflect defaults on enable and cannot edit the draft on disable.
    public void EditableRegion(Func<bool> isEnabled, Action<ChatProviderFields, bool> build) =>
        Region(isEnabled, (region, enabled) =>
        {
            var body = new StackPanel { Spacing = 10 };
            region.Panel.Children.Add(new ContentControl { Content = body, IsEnabled = enabled, IsTabStop = false,
                HorizontalContentAlignment = HorizontalAlignment.Stretch });
            var fields = new ChatProviderFields(body, action => { if (enabled && isEnabled()) edit(action); });
            region._refresh.Add(fields.Refresh);
            build(fields, enabled);
        });

    public void ObjectEditor(NativeField field, Func<JsonObject> starter, Action<ChatProviderFields, NativeField> build) =>
        EditableRegion(() => field.Object is not null, (fields, enabled) =>
        {
            if (enabled) build(fields, field);
            else
            {
                var preview = starter();
                build(fields, new(() => preview, _ => { }));
            }
        });

    public ToggleSwitch Toggle(string title, Func<bool> read, Action<bool> write, bool add = true, Func<bool>? enabled = null)
    {
        var toggle = new ToggleSwitch { OnContent = "", OffContent = "", MinWidth = 0 };
        if (add) toggle.Header = title;
        AutomationProperties.SetName(toggle, title);
        if (add) panel.Children.Add(toggle);
        bool updating = false;
        void Update()
        {
            updating = true;
            toggle.IsOn = read();
            toggle.IsEnabled = enabled?.Invoke() != false;
            updating = false;
        }
        Update();
        _refresh.Add(Update);
        toggle.Toggled += (_, _) => { if (!updating && toggle.IsOn != read()) edit(() => write(toggle.IsOn)); };
        return toggle;
    }

    public void ToolMethod(NativeField callers, params string[] choices)
    {
        var title = L.Text("Method");
        var menu = new MenuFlyout();
        var summary = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis };
        var dropdown = new DropDownButton { Flyout = menu, Content = summary, HorizontalAlignment = HorizontalAlignment.Left,
            MinWidth = 100, MaxWidth = 260 };
        AutomationProperties.SetName(dropdown, title);
        panel.Children.Add(new TextBlock { Text = title });
        panel.Children.Add(dropdown);
        var saved = callers.Array?.OfType<JsonValue>().Select(value => value.TryGetValue<string>(out var text) ? text : null)
            .OfType<string>() ?? [];
        var items = choices.Concat(saved).Distinct(StringComparer.Ordinal).Select(value =>
        {
            const string prefix = "code_execution_";
            var item = new ToggleMenuFlyoutItem { Tag = value, Text = value switch
            {
                "direct" => L.Text("Direct"),
                "programmatic" => L.Text("ToolMethodCode"),
                _ when value.StartsWith(prefix, StringComparison.Ordinal) && value.Length == prefix.Length + 8
                    && value[prefix.Length..].All(char.IsAsciiDigit) => $"{L.Text("ToolMethodCode")} ({value[prefix.Length..]})",
                _ => value
            } };
            item.Click += (_, _) => edit(() => callers.ToggleMember(value, item.IsChecked));
            menu.Items.Add(item);
            return (value, item);
        }).ToArray();
        void Update()
        {
            foreach (var (value, item) in items) item.IsChecked = callers.HasMember(value);
            var selected = string.Join(", ", items.Where(entry => entry.item.IsChecked).Select(entry => entry.item.Text));
            summary.Text = selected.Length > 0 ? selected : L.Text("Default");
            AutomationProperties.SetHelpText(dropdown, summary.Text);
            ToolTipService.SetToolTip(dropdown, summary.Text);
        }
        Update();
        _refresh.Add(Update);
    }

    public void Choice(string label, NativeField field, params string[] choices) =>
        Choice(label, () => field.Text, value => field.Write(value), choices.Select(value => (value, value)).ToArray());

    public void Choice(string label, Func<string?> read, Action<string?> write, (string Value, string Label)[] choices,
        bool optional = true, string defaultLabel = "Provider default")
    {
        var box = new ComboBox { Header = label, HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 0 };
        AutomationProperties.SetName(box, label);
        panel.Children.Add(box);
        if (optional) box.Items.Add(new ComboBoxItem { Content = defaultLabel, Tag = "" });
        foreach (var (value, text) in choices) box.Items.Add(new ComboBoxItem { Content = text, Tag = value });
        bool updating = false;
        void Update()
        {
            var current = read() ?? "";
            if (box.SelectedItem is ComboBoxItem selected && (string)selected.Tag == current) return;
            var item = box.Items.OfType<ComboBoxItem>().FirstOrDefault(option => (string)option.Tag == current);
            updating = true;
            if (item is null && current.Length > 0)
            {
                item = new ComboBoxItem { Content = current, Tag = current };
                box.Items.Add(item);
            }
            box.SelectedItem = item;
            updating = false;
        }
        Update();
        _refresh.Add(Update);
        box.SelectionChanged += (_, _) =>
        {
            if (!updating && box.SelectedItem is ComboBoxItem { Tag: string value }) edit(() => write(value.Length == 0 ? null : value));
        };
    }

    public void Text(string label, NativeField field, bool multiline = false) =>
        Input(label, field.Text ?? "", multiline, text => edit(() => field.Write(text.Length == 0 ? null : JsonValue.Create(text))));

    public void List(string label, NativeField field, bool keepEmpty = false, bool sync = false)
    {
        string Display() => string.Join('\n', field.Array?.OfType<JsonValue>()
            .Select(value => value.TryGetValue<string>(out var text) ? text : null).OfType<string>() ?? []);
        var last = Display();
        var input = Input(label, last, true);
        bool updating = false;
        input.TextChanged += (_, _) =>
        {
            if (updating) return;
            var values = input.Text.Split(['\r', '\n', ','], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).ToArray();
            edit(() =>
            {
                field.Write(values.Length == 0 && !keepEmpty ? null : new JsonArray(values.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()));
                last = Display();
            });
        };
        if (sync) _refresh.Add(() =>
        {
            var next = Display();
            if (next == last) return;
            updating = true;
            input.Text = last = next;
            updating = false;
        });
    }

    public void Password(string label, NativeField field)
    {
        var box = new PasswordBox { Header = label, Password = field.Text ?? "", PasswordRevealMode = PasswordRevealMode.Hidden };
        AutomationProperties.SetName(box, label);
        panel.Children.Add(box);
        box.PasswordChanged += (_, _) => edit(() => field.Write(box.Password.Length == 0 ? null : JsonValue.Create(box.Password)));
    }

    public void Integer(string label, NativeField field, long min, long max = 9_007_199_254_740_991, bool required = false, long? defaultValue = null)
    {
        var defaultText = defaultValue?.ToString(CultureInfo.InvariantCulture);
        var input = Input(label, field.Read() is JsonValue number && number.GetValueKind() == JsonValueKind.Number
            ? number.ToJsonString() : defaultText ?? "", false);
        if (defaultText is not null) input.PlaceholderText = defaultText;
        input.InputScope = new Microsoft.UI.Xaml.Input.InputScope { Names = { new() { NameValue = Microsoft.UI.Xaml.Input.InputScopeNameValue.Number } } };
        var warning = Note(max == 9_007_199_254_740_991 ? $"Enter a whole number of at least {min}." : $"Enter a whole number from {min} to {max}.");
        warning.Visibility = Visibility.Collapsed;
        input.TextChanged += (_, _) =>
        {
            var valid = long.TryParse(input.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && number >= min && number <= max;
            var clear = input.Text.Length == 0 && !required;
            warning.Visibility = valid || clear ? Visibility.Collapsed : Visibility.Visible;
            if (valid || clear) edit(() => field.Write(valid ? JsonValue.Create(number) : null));
        };
    }

    public void JsonObjectInput(string label, NativeField field) => JsonInput(label, field, allowClear: false);

    public void JsonInput(string label, NativeField field, bool array = false, bool allowClear = true)
    {
        JsonNode? initial = array ? field.Array : field.Object;
        var input = Input(label, initial?.ToJsonString(new JsonSerializerOptions(JsonSerializerOptions.Default) { WriteIndented = true })
            ?? (allowClear ? "" : "{}"), true);
        input.MinHeight = 110;
        var note = Note($"Enter a valid JSON {(array ? "array" : "object")}. Invalid changes will not be saved.");
        note.Visibility = Visibility.Collapsed;
        input.TextChanged += (_, _) =>
        {
            JsonNode? value = null;
            try { value = JsonNode.Parse(input.Text); }
            catch (JsonException) { }
            var valid = array ? value is JsonArray : value is JsonObject;
            var clear = allowClear && string.IsNullOrWhiteSpace(input.Text);
            note.Visibility = valid || clear ? Visibility.Collapsed : Visibility.Visible;
            if (valid || clear) edit(() => field.Write(valid ? value : null));
        };
    }

    public TextBox Input(string label, string text, bool multiline, Action<string>? write = null)
    {
        var box = new TextBox { Header = label, Text = text, AcceptsReturn = multiline, TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap };
        if (multiline) { box.MinHeight = 74; box.MaxHeight = 220; }
        AutomationProperties.SetName(box, label);
        panel.Children.Add(box);
        if (write is not null) box.TextChanged += (_, _) => write(box.Text);
        return box;
    }

    public TextBlock Note(string text)
    {
        var note = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetLiveSetting(note, AutomationLiveSetting.Polite);
        panel.Children.Add(note);
        return note;
    }

    public Button Button(string text, Action action, Panel? parent = null)
    {
        var button = new Button { Content = text, HorizontalAlignment = HorizontalAlignment.Left };
        button.Click += (_, _) => action();
        (parent ?? panel).Children.Add(button);
        return button;
    }
}

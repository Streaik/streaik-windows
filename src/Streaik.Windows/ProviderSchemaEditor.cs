using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace Streaik.Windows;

internal sealed class ProviderSchemaEditor : IChatProviderForm
{
    private readonly StackPanel _view = new() { Spacing = 10 };
    internal ProviderSchemaEditor(JsonElement schema, JsonObject options, Action changed)
    {
        Draft = (JsonObject)options.DeepClone();
        AddFields(_view, schema, schema, () => Draft, _ => { }, changed);
    }

    public FrameworkElement View => _view;
    public JsonObject Draft { get; }

    private static void AddFields(StackPanel panel, JsonElement root, JsonElement schema,
        Func<JsonObject?> read, Action<JsonObject> create, Action changed)
    {
        if (Property(schema, "properties").ValueKind != JsonValueKind.Object) return;
        foreach (var property in schema.GetProperty("properties").EnumerateObject())
        {
            var name = property.Name;
            var field = Resolve(root, property.Value);
            if (Property(field, "readOnly").ValueKind == JsonValueKind.True) continue;
            var label = Text(field, "title") ?? Text(property.Value, "title") ?? name;
            var type = Text(field, "type");
            var initial = read()?[name];
            var exists = read()?.ContainsKey(name) == true;
            var simple = new[] { "oneOf", "anyOf", "allOf", "if" }.All(key => Property(field, key).ValueKind == JsonValueKind.Undefined);
            void Edit(bool present, JsonNode? value)
            {
                var target = read();
                if (target is null && !present) return;
                if (target is null) create(target = new JsonObject());
                if (present) target[name] = value; else target.Remove(name);
                changed();
            }
            var choices = Property(field, "enum");
            var alternatives = Property(field, "oneOf");
            var titled = alternatives.ValueKind == JsonValueKind.Array && alternatives.GetArrayLength() > 0 &&
                alternatives.EnumerateArray().All(item => Text(item, "title") is { Length: > 0 } && Property(item, "const").ValueKind != JsonValueKind.Undefined)
                ? alternatives.EnumerateArray().ToArray() : null;
            if (titled is not null || choices.ValueKind == JsonValueKind.Array || type == "boolean")
            {
                var values = titled is not null ? titled.Select(item => JsonNode.Parse(Property(item, "const").GetRawText())).ToArray()
                    : choices.ValueKind == JsonValueKind.Array
                    ? choices.EnumerateArray().Select(value => JsonNode.Parse(value.GetRawText())).ToArray()
                    : [JsonValue.Create(true), JsonValue.Create(false)];
                var match = exists ? Array.FindIndex(values, value => JsonNode.DeepEquals(value, initial)) : -1;
                var legacy = exists && match < 0;
                var labels = new List<string> { "Provider default" };
                labels.AddRange(titled is not null ? titled.Select(item => Text(item, "title")!) : values.Select(Display));
                if (legacy) labels.Add(Display(initial));
                var select = new ComboBox { Header = label, ItemsSource = labels, SelectedIndex = legacy ? values.Length + 1 : match + 1,
                    HorizontalAlignment = HorizontalAlignment.Stretch };
                select.SelectionChanged += (_, _) =>
                {
                    var index = select.SelectedIndex;
                    if (index == 0) Edit(false, null);
                    else if (index > 0 && index <= values.Length) Edit(true, values[index - 1]?.DeepClone());
                };
                panel.Children.Add(select);
            }
            else if (simple && type == "object" && Property(field, "properties") is { ValueKind: JsonValueKind.Object } props && props.EnumerateObject().Any() &&
                (!exists || initial is JsonObject))
            {
                var group = new StackPanel { Spacing = 6 };
                group.Children.Add(new TextBlock { Text = label });
                AddFields(group, root, field, () => read()?[name] as JsonObject, value =>
                {
                    var target = read();
                    if (target is null) create(target = new JsonObject());
                    target[name] = value;
                }, changed);
                panel.Children.Add(group);
            }
            else
            {
                var stringField = simple && type == "string" && (!exists || initial?.GetValueKind() == JsonValueKind.String);
                var numberField = simple && type is "integer" or "number" && (!exists || initial?.GetValueKind() == JsonValueKind.Number);
                var box = new TextBox { Header = label, AcceptsReturn = !stringField && !numberField,
                    Text = stringField ? initial?.GetValue<string>() ?? "" : exists ? initial?.ToJsonString() ?? "null" : "",
                    PlaceholderText = "Provider default" };
                var issue = new TextBlock { Text = "Enter a valid value.", Visibility = Visibility.Collapsed };
                AutomationProperties.SetLiveSetting(issue, AutomationLiveSetting.Polite);
                box.TextChanged += (_, _) =>
                {
                    issue.Visibility = Visibility.Collapsed;
                    if (box.Text.Length == 0) { Edit(false, null); return; }
                    if (stringField) { Edit(true, JsonValue.Create(box.Text)); return; }
                    try
                    {
                        var next = JsonNode.Parse(box.Text);
                        if (numberField && (next is not JsonValue number || !double.TryParse(number.ToJsonString(),
                            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var n) ||
                            !double.IsFinite(n) || type == "integer" && n != Math.Truncate(n) ||
                            Bound(field, "minimum") is { } min && n < min || Bound(field, "maximum") is { } max && n > max)) throw new JsonException();
                        if (type == "object" && next is not JsonObject || type == "array" && next is not JsonArray) throw new JsonException();
                        Edit(true, next);
                    }
                    catch (JsonException) { issue.Visibility = Visibility.Visible; }
                };
                panel.Children.Add(box);
                panel.Children.Add(issue);
            }
        }
    }

    private static JsonElement Resolve(JsonElement root, JsonElement schema) => Text(schema, "$ref") is { } reference &&
        reference.StartsWith("#/definitions/", StringComparison.Ordinal) && Property(Property(root, "definitions"),
            reference[14..].Replace("~1", "/").Replace("~0", "~")) is { ValueKind: JsonValueKind.Object } definition ? definition : schema;
    private static JsonElement Property(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;
    private static string? Text(JsonElement value, string name) => Property(value, name) is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;
    private static double? Bound(JsonElement value, string name) => Property(value, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetDouble(out var n) ? n : null;
    private static string Display(JsonNode? value) => value is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : value?.ToJsonString() ?? "null";
}

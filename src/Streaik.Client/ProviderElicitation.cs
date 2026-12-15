using System.Globalization;
using System.Text;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Client.PortableConversations;

namespace Streaik.Client;

public sealed record ProviderInputForm(string Message, IReadOnlyList<ProviderInputField> Fields)
{
    internal const string ToolName = "ai_input_required";
    internal const string HostedPrefix = "call_streaik_form_";

    internal static bool IsCall(ToolInvocationPart call) => call.Type == "tool-" + ToolName
        || call.Type == "dynamic-tool" && call.ToolName == ToolName;

    internal static bool IsHostedCall(ToolInvocationPart call) => IsCall(call) && call.ToolCallId.StartsWith(HostedPrefix, StringComparison.Ordinal);

    internal static ProviderInputForm? Parse(ToolInvocationPart call)
    {
        return IsCall(call) && call.Input is JsonElement input ? ParseForm(input) : null;
    }

    internal static ProviderInputForm? ParseForm(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object || input.TryGetProperty("url", out _)
            || Value(input, "mode").ValueKind != JsonValueKind.Undefined && String(input, "mode") != "form"
            || String(input, "message") is not { } message || string.IsNullOrWhiteSpace(message)) return null;
        var schema = Value(input, "requestedSchema");
        if (String(schema, "type") != "object" || Value(schema, "properties") is not { ValueKind: JsonValueKind.Object } properties) return null;
        var required = new HashSet<string>(StringComparer.Ordinal);
        var names = Value(schema, "required");
        if (names.ValueKind == JsonValueKind.Array)
        {
            foreach (var name in names.EnumerateArray())
                if (name.ValueKind != JsonValueKind.String || !properties.TryGetProperty(name.GetString()!, out _)) return null;
                else required.Add(name.GetString()!);
        }
        else if (names.ValueKind != JsonValueKind.Undefined) return null;
        var fields = new List<ProviderInputField>();
        foreach (var property in properties.EnumerateObject())
        {
            if (ProviderInputField.Parse(property.Name, property.Value, required.Contains(property.Name)) is not { } field) return null;
            fields.Add(field);
        }
        return new(message, fields);
    }

    // Store only the MCP result. Declining/cancelling never returns a draft.
    internal JsonElement Result(ProviderInputAnswer answer)
    {
        if (answer.Action is "decline" or "cancel") return JsonSerializer.SerializeToElement(new { action = answer.Action });
        if (answer.Action != "accept" || answer.Content is not { } content || !Valid(content))
            throw new ClientFailure("The provider input answer does not match the requested form.");
        return JsonSerializer.SerializeToElement(new { action = answer.Action, content });
    }

    public bool Valid(IReadOnlyDictionary<string, JsonElement> values) => values.Keys.All(name => Fields.Any(field => field.Name == name))
        && Fields.All(field => values.TryGetValue(field.Name, out var value) ? field.Valid(value) : !field.Required);
}

public sealed record ProviderInputAnswer(string Action, IReadOnlyDictionary<string, JsonElement>? Content = null);
public sealed record ProviderInputChoice(string Value, string Label);

public sealed record ProviderInputField(string Name, string Type, string Label, string? Description, bool Required,
    IReadOnlyList<ProviderInputChoice>? Choices, JsonElement Schema)
{
    public JsonElement Default => Value(Schema, "default") is var value && Valid(value) ? value : default;

    internal static ProviderInputField? Parse(string name, JsonElement schema, bool required)
    {
        var type = String(schema, "type");
        if (type is not ("string" or "boolean" or "number" or "integer" or "array")) return null;
        var source = type == "array" ? Value(schema, "items") : schema;
        var simple = Value(source, "enum");
        var titled = Value(source, type == "array" ? "anyOf" : "oneOf");
        List<ProviderInputChoice>? choices = null;
        if (simple.ValueKind != JsonValueKind.Undefined || titled.ValueKind != JsonValueKind.Undefined)
        {
            if (type is not ("string" or "array")) return null;
            choices = [];
            if (titled.ValueKind == JsonValueKind.Array)
            {
                foreach (var option in titled.EnumerateArray())
                    if (String(option, "const") is { } value && String(option, "title") is { } title) choices.Add(new(value, title));
                    else return null;
            }
            else if (simple.ValueKind == JsonValueKind.Array && (type != "array" || String(source, "type") == "string"))
            {
                var titles = Value(source, "enumNames");
                var index = 0;
                foreach (var option in simple.EnumerateArray())
                {
                    if (option.ValueKind != JsonValueKind.String) return null;
                    var value = option.GetString()!;
                    var title = titles.ValueKind == JsonValueKind.Array && index < titles.GetArrayLength() && titles[index].ValueKind == JsonValueKind.String
                        ? titles[index].GetString()! : value;
                    choices.Add(new(value, title));
                    index++;
                }
            }
            else return null;
            if (choices.Count == 0 || choices.Select(option => option.Value).Distinct(StringComparer.Ordinal).Count() != choices.Count) return null;
        }
        if (type == "array" && choices is null) return null;
        foreach (var keyword in type switch
        {
            "string" => new[] { "minLength", "maxLength" }, "array" => new[] { "minItems", "maxItems" },
            "integer" or "number" => new[] { "minimum", "maximum" }, _ => []
        })
        {
            var value = Value(schema, keyword);
            if (value.ValueKind != JsonValueKind.Undefined && (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var limit)
                || !double.IsFinite(limit) || (type is "string" or "array") && (limit < 0 || Math.Truncate(limit) != limit))) return null;
        }
        if (type == "string" && Value(schema, "format").ValueKind != JsonValueKind.Undefined &&
            String(schema, "format") is not ("email" or "uri" or "date" or "date-time")) return null;
        return new(name, type, String(schema, "title") ?? name, String(schema, "description"), required, choices, schema);
    }

    public bool Valid(JsonElement value)
    {
        bool HasChoice(string? item) => Choices?.Any(option => option.Value == item) == true;
        bool Bounds(double count, string min, string max) => Bound(min, true) <= count && count <= Bound(max, false);
        double Bound(string key, bool lower) => Value(Schema, key) is { ValueKind: JsonValueKind.Number } bound && bound.TryGetDouble(out var number)
            ? number : lower ? double.NegativeInfinity : double.PositiveInfinity;
        switch (Type, value.ValueKind)
        {
            case ("boolean", JsonValueKind.True or JsonValueKind.False): return true;
            case ("integer" or "number", JsonValueKind.Number):
                return value.TryGetDouble(out var number) && double.IsFinite(number) && (Type != "integer" || Math.Truncate(number) == number)
                    && Bounds(number, "minimum", "maximum");
            case ("array", JsonValueKind.Array):
                var selected = new HashSet<string>(StringComparer.Ordinal);
                return Bounds(value.GetArrayLength(), "minItems", "maxItems") && value.EnumerateArray().All(item =>
                    item.ValueKind == JsonValueKind.String && HasChoice(item.GetString()) && selected.Add(item.GetString()!));
            case ("string", JsonValueKind.String):
                var text = value.GetString()!;
                if (Choices is not null) return HasChoice(text);
                return Bounds(text.EnumerateRunes().Count(), "minLength", "maxLength") && String(Schema, "format") switch
                {
                    "email" => System.Net.Mail.MailAddress.TryCreate(text, out var address) && address.Address == text && text.Split('@')[^1].Contains('.'),
                    "uri" => !text.Any(char.IsWhiteSpace) && Uri.TryCreate(text, UriKind.Absolute, out _),
                    "date" => DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
                    "date-time" => System.Text.RegularExpressions.Regex.IsMatch(text, @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:\d{2})$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                        && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
                    _ => true
                };
            default: return false;
        }
    }
}

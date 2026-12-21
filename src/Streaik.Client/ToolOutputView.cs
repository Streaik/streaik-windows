using System.Text.Json;
using static Streaik.Client.PortableConversations;

namespace Streaik.Client;

public sealed record ToolImage(string MimeType, string Base64);
public sealed record ToolAudio(string MimeType, string Base64);
public sealed record ToolCsv(string Uri, string? Name, string? Text, string? Base64);

/// <summary>Splits recognized MCP payloads into tabs, retaining unhandled blocks and metadata in Output.</summary>
public sealed record ToolOutputView(JsonElement Structured, IReadOnlyList<ToolCsv> Csv, IReadOnlyList<string> Text,
    IReadOnlyList<ToolImage> Images, JsonElement Output)
{
    public IReadOnlyList<ToolAudio> Audio { get; init; } = [];

    private static bool ErrorFlag(JsonElement result) => Value(result, "isError").ValueKind == JsonValueKind.True
        || Value(result, "is_error").ValueKind == JsonValueKind.True;

    internal static bool IsErrorResult(JsonElement value) => ErrorFlag(value) || IsEnvelope(value)
        && (Value(value, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) || ErrorFlag(Embedded(value)));

    public static ToolOutputView From(JsonElement value)
    {
        var result = NormalizedResult(value);
        var key = BlocksKey(result);
        if (key is null) return new(default, [], [], [], value);
        var read = key == "contents";
        var blocks = Value(result, key).EnumerateArray().ToArray();
        var structured = !read && Value(result, "structuredContent") is { ValueKind: JsonValueKind.Object } data ? data : default;
        var isError = ErrorFlag(result);
        var csv = isError ? [] : FindCsv(result, blocks, read);
        var csvIndices = csv.SelectMany(file => file.Indices).ToHashSet();
        var text = new List<string>();
        var images = new List<ToolImage>();
        var audio = new List<ToolAudio>();
        var unhandled = new List<object>();

        foreach (var (index, block) in blocks.Index())
        {
            var resource = Resource(block, read);
            var type = String(block, "type");
            var blob = String(resource, "blob");
            if (resource.ValueKind == JsonValueKind.Object && (String(resource, "text") is not null || blob is not null))
            {
                if (csvIndices.Contains(index)) { /* The CSV tab owns this body. */ }
                else if (String(resource, "text") is { } resourceText && blob is null) text.Add(resourceText);
                else if (!isError && images.Count < 4 && Value(resource, "text").ValueKind == JsonValueKind.Undefined
                    && Image(resource, blob) is { } image) images.Add(image);
                else { unhandled.Add(block); continue; }
                var metadata = Fields(resource, "text", "blob");
                if (read) unhandled.Add(metadata);
                else
                {
                    var wrapper = Fields(block, "resource");
                    wrapper["resource"] = metadata;
                    unhandled.Add(wrapper);
                }
            }
            else if (!read && type == "text" && String(block, "text") is { } body)
            {
                text.Add(body);
                var metadata = Fields(block, "text");
                if (metadata.Count > 1) unhandled.Add(metadata);
            }
            else if (!read && !isError && type == "image" && images.Count < 4 && Image(block, String(block, "data")) is { } image)
            {
                images.Add(image);
                var metadata = Fields(block, "data");
                if (metadata.Count > 2) unhandled.Add(metadata);
            }
            else if (!read && !isError && type == "audio" && audio.Count < 4 && Mime(block) is ("audio/wav" or "audio/mpeg" or "audio/aac" or "audio/flac" or "audio/ogg") and var mime
                && String(block, "data") is { Length: > 0 and <= 35_000_000 } encoded && ValidBase64(encoded))
            {
                audio.Add(new(mime, encoded));
                var metadata = Fields(block, "data");
                if (metadata.Count > 2) unhandled.Add(metadata);
            }
            else unhandled.Add(block);
        }

        if (structured.ValueKind == JsonValueKind.Undefined && text.Count == 0 && images.Count == 0 && csv.Count == 0 && audio.Count == 0)
            return new(default, [], [], [], value);
        var remainder = Fields(result, key);
        if (structured.ValueKind != JsonValueKind.Undefined) remainder.Remove("structuredContent");
        if (Value(result, "isError").ValueKind is JsonValueKind.True or JsonValueKind.False) remainder.Remove("isError");
        if (unhandled.Count > 0) remainder[key] = unhandled;
        return new(structured, csv.Select(file => file.Value).ToArray(), text, images,
            remainder.Count > 0 ? JsonSerializer.SerializeToElement(remainder) : default) { Audio = audio };
    }

    private static bool IsEnvelope(JsonElement value) => String(value, "type") == "mcp_call"
        || String(value, "type") == "call" && String(value, "serverLabel") is not null;

    private static JsonElement Embedded(JsonElement value)
    {
        var output = Value(value, "output");
        if (output.ValueKind != JsonValueKind.String) return output;
        var text = output.GetString()!;
        if (text.AsSpan().TrimStart() is not [ '{' or '[', .. ]) return default;
        try { using var document = JsonDocument.Parse(text); return document.RootElement.Clone(); }
        catch (JsonException) { return default; }
    }

    internal static JsonElement NormalizedResult(JsonElement value)
    {
        if (IsEnvelope(value))
        {
            var inside = Embedded(value);
            if (inside.ValueKind == JsonValueKind.Array || BlocksKey(inside) is not null)
            {
                var fields = Fields(value, "output");
                if (inside.ValueKind == JsonValueKind.Array) fields["content"] = inside;
                else foreach (var field in inside.EnumerateObject()) fields[field.Name] = field.Value;
                if (Value(value, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)) fields["isError"] = true;
                return JsonSerializer.SerializeToElement(fields);
            }
        }
        if (value.ValueKind == JsonValueKind.Array && value.EnumerateArray().Any(block => Resource(block, false).ValueKind == JsonValueKind.Object))
            return JsonSerializer.SerializeToElement(new { content = value });
        return value;
    }

    internal static string? BlocksKey(JsonElement result) => Value(result, "content").ValueKind == JsonValueKind.Array ? "content"
        : Value(result, "contents") is { ValueKind: JsonValueKind.Array } contents && contents.EnumerateArray().Any(block =>
            Resource(block, true).ValueKind == JsonValueKind.Object && (String(block, "text") is not null || String(block, "blob") is not null)) ? "contents" : null;

    internal static JsonElement Resource(JsonElement block, bool read)
    {
        var resource = read ? block : String(block, "type") == "resource" ? Value(block, "resource") : default;
        return String(resource, "uri") is not null ? resource : default;
    }

    internal static Dictionary<string, object> Fields(JsonElement value, params string[] except)
    {
        var fields = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var field in value.EnumerateObject())
            if (!except.Contains(field.Name)) fields[field.Name] = field.Value;
        return fields;
    }

    internal static string? Mime(JsonElement value) => String(value, "mimeType")?.Split(';', 2)[0].Trim().ToLowerInvariant();

    private static ToolImage? Image(JsonElement block, string? data)
    {
        var mime = Mime(block);
        return mime is ("image/png" or "image/jpeg" or "image/webp") && data is { Length: > 0 and <= 7_000_000 }
            && ValidBase64(data) ? new(mime, data) : null;
    }

    internal static bool ValidBase64(ReadOnlySpan<char> data)
    {
        var body = data.TrimEnd('=');
        var padding = data.Length - body.Length;
        if (padding > 2 || data.Length % 4 == 1 || padding > 0 && data.Length % 4 != 0) return false;
        foreach (var ch in body)
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is '+' or '/')) return false;
        return true;
    }

    private sealed record CsvEntry(ToolCsv Value, bool IsCsv, List<int> Indices);

    private static List<CsvEntry> FindCsv(JsonElement result, JsonElement[] blocks, bool read)
    {
        var files = new Dictionary<string, CsvEntry>(StringComparer.Ordinal);
        var structured = Value(result, "structuredContent");
        foreach (var (index, block) in blocks.Index())
        {
            var resource = Resource(block, read);
            if (String(resource, "uri") is not { Length: > 0 } uri) continue;
            var text = String(resource, "text");
            var blob = String(resource, "blob");
            if (blob is not null && !ValidBase64(blob)) blob = null;
            if (text is null && blob is null) continue;
            var name = String(resource, "name") ?? String(resource, "filename") ?? String(block, "name") ?? String(block, "filename")
                ?? (String(structured, "uri") == uri ? String(structured, "filename") : null)
                ?? (Uri.TryCreate(uri, UriKind.Absolute, out var address) && address.Scheme is not ("urn" or "data") ? address.Segments.LastOrDefault() : null);
            name = name?.Split('/', '\\').LastOrDefault()?.Trim();
            if (name?.Length > 180) name = name[..180];
            var isCsv = Mime(resource) is "text/csv" or "application/csv" or "text/x-csv" or "application/x-csv" or "text/comma-separated-values"
                || name?.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) == true;
            var entry = files.GetValueOrDefault(uri) ?? new(new(uri, name, null, null), false, []);
            entry.Indices.Add(index);
            files[uri] = entry with { IsCsv = entry.IsCsv || isCsv, Value = entry.Value with
            {
                Name = entry.Value.Name ?? name, Text = entry.Value.Text ?? text, Base64 = entry.Value.Base64 ?? blob
            } };
        }
        return files.Values.Where(file => file.IsCsv).ToList();
    }
}

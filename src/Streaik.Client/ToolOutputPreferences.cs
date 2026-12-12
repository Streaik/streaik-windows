using System.Text.Json;
using static Streaik.Client.PortableConversations;

namespace Streaik.Client;

public sealed record ToolOutputPreferences
{
    public bool Text { get; set; } = true;
    public bool Links { get; set; } = true;
    public bool Images { get; set; }
    public bool Audio { get; set; }
    public bool Video { get; set; }
    public bool Documents { get; set; }

    // Used only after the existing trusted replay checks. The local result remains intact in history.
    internal JsonElement Filter(JsonElement output, bool structuredText = false)
    {
        var key = Value(output, "content").ValueKind == JsonValueKind.Array ? "content"
            : Value(output, "contents").ValueKind == JsonValueKind.Array ? "contents" : null;
        if (key is null) return output;
        var read = key == "contents";
        var blocks = Value(output, key);
        var plainResources = blocks.EnumerateArray().Select(block => ToolOutputView.Resource(block, read))
            .Where(resource => String(resource, "text") is not null && Value(resource, "blob").ValueKind == JsonValueKind.Undefined)
            .Select(Identity).OfType<(string, string?)>().ToHashSet();
        var filtered = new List<object>();
        var hideStructuredText = structuredText && !Text && output.TryGetProperty("structuredContent", out _);
        var changed = hideStructuredText;
        foreach (var block in blocks.EnumerateArray())
        {
            var resource = ToolOutputView.Resource(block, read);
            if (String(resource, "blob") is not null && Value(resource, "text").ValueKind == JsonValueKind.Undefined
                && Identity(resource) is { } identity && plainResources.Contains(identity))
            {
                changed = true;
                continue;
            }
            if (!read && OmittedCategory(block) is { } label)
            {
                filtered.Add(new { type = "text", text = $"{label} content omitted by user settings." });
                changed = true;
            }
            else filtered.Add(block);
        }
        if (!changed) return output;
        var fields = ToolOutputView.Fields(output, key);
        if (hideStructuredText) fields.Remove("structuredContent");
        fields[key] = filtered;
        return JsonSerializer.SerializeToElement(fields);
    }

    private static (string, string?)? Identity(JsonElement resource) => String(resource, "uri") is { Length: > 0 } uri
        ? (uri, String(resource, "mimeType")?.Trim().ToLowerInvariant()) : null;

    private string? OmittedCategory(JsonElement block)
    {
        var type = String(block, "type");
        if (type == "text") return Text ? null : "Text";
        if (type == "resource_link") return Links ? null : "Link";
        if (ToolOutputView.Mime(type == "resource" ? Value(block, "resource") : block) is not { Length: > 0 } mime) return null;
        if (mime.StartsWith("text/", StringComparison.Ordinal) || mime.EndsWith("+json", StringComparison.Ordinal)
            || mime.EndsWith("+xml", StringComparison.Ordinal)
            || mime is "application/json" or "application/xml" or "application/javascript" or "application/x-javascript" or "application/graphql")
            return Text ? null : "Text";
        if (mime.StartsWith("image/", StringComparison.Ordinal)) return Images ? null : "Image";
        if (mime.StartsWith("audio/", StringComparison.Ordinal)) return Audio ? null : "Audio";
        if (mime.StartsWith("video/", StringComparison.Ordinal)) return Video ? null : "Video";
        return mime.StartsWith("application/", StringComparison.Ordinal) && !Documents ? "Document" : null;
    }
}

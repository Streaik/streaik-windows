using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Streaik.Vercel.Models;
using static Streaik.Client.McpCatalog;

namespace Streaik.Client;

public static class McpComposerItems
{
    private static readonly Regex Slot = new(@"\{([A-Za-z0-9_-]+)\}");
    public sealed record Argument(string Name, bool Required);
    public sealed record Item(ChatMcpServer Entry, string Label, string Reference, bool Prompt, bool Template, Argument[] Arguments)
    {
        public string Uri(IReadOnlyDictionary<string, string> values)
        {
            var uri = Template ? Slot.Replace(Reference, match => values.TryGetValue(match.Groups[1].Value, out var value) &&
                value.Length is > 0 and <= McpChatConnection.ArgumentLimit ? System.Uri.EscapeDataString(value)
                : throw new ClientFailure("Fill in the resource template values.")) : Reference;
            return McpChatConnection.ResourceUri(uri) ? uri : throw new ClientFailure("Invalid MCP resource URI.");
        }
    }

    public static IEnumerable<Item> For(ChatMcpServer entry, bool prompts)
    {
        if (entry.Discovery is not { } discovery) yield break;
        if (prompts)
        {
            foreach (var prompt in discovery.Prompts)
            {
                if (String(prompt, "name", 512) is not { Length: > 0 } name) continue;
                var args = Array(prompt, "arguments").Select(arg => (Name: String(arg, "name", 512), Required: Get(arg, "required").ValueKind == JsonValueKind.True)).ToArray();
                if (args.Length > 32 || args.Any(arg => string.IsNullOrWhiteSpace(arg.Name) || arg.Name.Any(char.IsControl)) ||
                    args.Select(arg => arg.Name).Distinct(StringComparer.Ordinal).Count() != args.Length) continue;
                yield return new(entry, Label(prompt, name), name, true, false, args.Select(arg => new Argument(arg.Name!, arg.Required)).ToArray());
            }
            yield break;
        }

        foreach (var resource in discovery.ManualResources ?? discovery.Resources)
            if (ForUser(resource) && String(resource, "uri") is { } uri)
                yield return new(entry, Label(resource, uri), uri, false, false, []);
        foreach (var template in discovery.ManualTemplates ?? discovery.Templates)
            if (ForUser(template) && String(template, "uriTemplate") is { } uri && Slot.Replace(uri, "").IndexOfAny(['{', '}']) < 0)
            {
                var args = Slot.Matches(uri).Select(match => match.Groups[1].Value).Distinct(StringComparer.Ordinal).Take(33).ToArray();
                if (args.Length <= 32) yield return new(entry, Label(template, uri), uri, false, true, args.Select(name => new Argument(name, true)).ToArray());
            }
    }

    private static bool ForUser(JsonElement item) => Get(item, "annotations").ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ||
        Array(Get(item, "annotations"), "audience").Any(value => value.ValueKind == JsonValueKind.String && value.ValueEquals("user"));

    private static string Label(JsonElement item, string fallback) => String(item, "title", 256) is { Length: > 0 } title ? title :
        String(item, "name", 512) is { Length: > 0 } name ? name : fallback;

    public static ChatMcpResourceAttachment Attachment(Item item, string uri, JsonElement result)
    {
        List<UIMessagePart> parts = [];
        long bytes = 0;
        var contents = Array(result, "contents").ToArray();
        var text = string.Join("\n\n", contents.Select(value => String(value, "text", 256 * 1024)).Where(value => !string.IsNullOrEmpty(value)));
        if (text.Length > 128 * 1024) text = text[..(128 * 1024)];
        if (!string.IsNullOrWhiteSpace(text))
        {
            text = $"\n\nMCP resource: {JsonSerializer.Serialize(item.Label)}\n{text}";
            parts.Add(new TextUIPart { Text = text,
                ProviderMetadata = new() { ["streaik"] = new Dictionary<string, string> { ["attachmentName"] = item.Label } } });
            bytes += Encoding.UTF8.GetByteCount(text);
        }
        foreach (var value in contents)
        {
            var type = String(value, "mimeType", 32)?.ToLowerInvariant();
            if (type is not ("image/png" or "image/jpeg" or "image/gif" or "image/webp") ||
                Get(value, "blob") is not { ValueKind: JsonValueKind.String } blob || !blob.TryGetBytesFromBase64(out var image) || image.Length == 0) continue;
            parts.Add(new FileUIPart { Filename = item.Label, MediaType = type, Url = $"data:{type};base64,{Convert.ToBase64String(image)}" });
            bytes += image.Length;
            if (parts.OfType<FileUIPart>().Count() == 4) break;
        }
        if (parts.Count == 0) throw new ClientFailure("The resource has no supported content.");
        return new(item.Label, item.Entry.Connection, uri, parts, bytes);
    }
}

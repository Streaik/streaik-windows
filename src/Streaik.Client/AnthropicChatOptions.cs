using System.Text.Json.Nodes;

namespace Streaik.Client;

/// <summary>The Streaik Web Anthropic Chat defaults and feature-specific protocol headers.</summary>
public static class AnthropicChatOptions
{
    public const int DefaultMaxTokens = 128000;
    public const string DefaultVersion = "2026-10-21";
    public const string VersionHeader = "anthropic-version";
    public const string BetaHeader = "anthropic-beta";
    public const string ContextManagementBeta = "context-management-2025-06-27";
    public const string CompactionBeta = "compact-2026-09-04";
    public const string AdvisorBeta = "advisor-tool-2026-03-01";

    public static string? ReadHeader(JsonObject saved, string name) => saved
        .Where(entry => entry.Key.Equals(name, StringComparison.OrdinalIgnoreCase))
        .Select(entry => Text(entry.Value)?.Trim()).FirstOrDefault(value => !string.IsNullOrEmpty(value));

    public static string[] SplitBetas(string? value) => value?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? [];

    public static IEnumerable<string> RequiredBetas(JsonObject body)
    {
        if (body["context_management"] is JsonObject context && context["edits"] is JsonArray { Count: > 0 })
            yield return ContextManagementBeta;
        if (body["compaction"] is JsonObject compaction && Text(compaction["type"]) == "summarize")
            yield return CompactionBeta;
        if (body["tools"] is JsonArray tools && tools.OfType<JsonObject>().Any(tool => Text(tool["name"]) == "advisor"))
            yield return AdvisorBeta;
    }

    internal static JsonObject ForChat(JsonObject saved)
    {
        var body = (JsonObject)saved.DeepClone();
        foreach (var key in body.Select(entry => entry.Key).Where(key => key.Equals(VersionHeader, StringComparison.OrdinalIgnoreCase)
            || key.Equals(BetaHeader, StringComparison.OrdinalIgnoreCase)).ToArray()) body.Remove(key);
        body["max_tokens"] ??= DefaultMaxTokens;
        return body;
    }

    internal static IReadOnlyDictionary<string, string> Headers(JsonObject saved, JsonObject body)
    {
        var headers = new Dictionary<string, string> { [VersionHeader] = ReadHeader(saved, VersionHeader) ?? DefaultVersion };
        var betas = SplitBetas(ReadHeader(saved, BetaHeader)).Concat(RequiredBetas(body)).Distinct(StringComparer.Ordinal).ToArray();
        if (betas.Length > 0) headers[BetaHeader] = string.Join(',', betas);
        return headers;
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}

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
    public const string McpClientBeta = "mcp-client-2026-11-21";
    public const string ThinkingTitlesBeta = "thinking-display-titles-2026-12-01";
    public const string ThinkingTokenCountBeta = "thinking-token-count-2026-05-13";
    public const string ResumptionBeta = "resumption-2026-10-08";
    public const string MaxResumptionsKey = "max_resumptions";
    public const int DefaultMaxResumptions = 3;

    internal static int MaxResumptions(JsonObject? saved) => saved?[MaxResumptionsKey] is JsonValue value
        && value.TryGetValue<int>(out var count) && count >= 0 ? count : DefaultMaxResumptions;

    public static string? ReadHeader(JsonObject saved, string name) => saved
        .Where(entry => entry.Key.Equals(name, StringComparison.OrdinalIgnoreCase))
        .Select(entry => Text(entry.Value)?.Trim()).FirstOrDefault(value => !string.IsNullOrEmpty(value));

    public static string[] SplitBetas(string? value) => (value ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Select(beta => beta is "mcp-client-2025-11-20" or "mcp-client-2026-09-15" ? McpClientBeta : beta).Distinct(StringComparer.Ordinal).ToArray();

    public static IEnumerable<string> RequiredBetas(JsonObject body)
    {
        if (body["context_management"] is JsonObject context && context["edits"] is JsonArray { Count: > 0 })
            yield return ContextManagementBeta;
        if (body["compaction"] is JsonObject compaction && Text(compaction["type"]) == "summarize")
            yield return CompactionBeta;
        if (body["resumption"] is JsonObject resumption && Text(resumption["type"]) == "enabled")
            yield return ResumptionBeta;
        if (body["thinking"] is JsonObject thinking && Text(thinking["display"]) == "titles" && Text(thinking["type"]) != "disabled" &&
            !(body["stream"] is JsonValue stream && stream.TryGetValue<bool>(out var enabled) && !enabled))
            yield return ThinkingTitlesBeta;
        if (body["tools"] is JsonArray tools && tools.OfType<JsonObject>().Any(tool => Text(tool["name"]) == "advisor"))
            yield return AdvisorBeta;
    }

    internal static void ForChat(JsonObject body)
    {
        foreach (var key in body.Select(entry => entry.Key).Where(key => key.Equals(VersionHeader, StringComparison.OrdinalIgnoreCase)
            || key.Equals(BetaHeader, StringComparison.OrdinalIgnoreCase) || key.Equals(MaxResumptionsKey, StringComparison.OrdinalIgnoreCase)).ToArray()) body.Remove(key);
        body["max_tokens"] ??= DefaultMaxTokens;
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

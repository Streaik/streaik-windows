using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Streaik.Client;

/// <summary>Provider documents use native names and values; only request-specific policy lives here.</summary>
public static class ChatProviderSettings
{
    private sealed record Adapter(ChatProtocol[] Routes, Func<JsonObject, JsonObject> Persist,
        Action<JsonObject, bool> Request, Func<JsonObject, JsonObject, IReadOnlyDictionary<string, string>?> Headers,
        bool ApplyWhenUnset = false);

    private static readonly Dictionary<string, Adapter> Adapters = new(StringComparer.OrdinalIgnoreCase)
    {
        ["openai"] = new([ChatProtocol.ApiChat, ChatProtocol.Responses], options => OpenAIChatOptions.Persistent(options),
            OpenAIChatOptions.ForChat, (_, body) => OpenAIChatOptions.Headers(body)),
        ["anthropic"] = new([ChatProtocol.ApiChat, ChatProtocol.Messages], options => (JsonObject)options.DeepClone(),
            (options, _) => AnthropicChatOptions.ForChat(options), AnthropicChatOptions.Headers, ApplyWhenUnset: true)
    };

    public static string? ProviderId(string? modelId)
    {
        if (modelId is null) return null;
        var separator = modelId.IndexOf('/');
        return separator > 0 && separator < modelId.Length - 1 ? modelId[..separator].ToLowerInvariant() : null;
    }

    public static bool Supports(string provider, ChatProtocol protocol) =>
        Adapters.TryGetValue(provider, out var adapter) && adapter.Routes.Contains(protocol);

    internal static bool HasConfiguredOptions(string modelId, IReadOnlyDictionary<string, JsonObject>? settings) =>
        ProviderId(modelId) is { } provider && settings?.GetValueOrDefault(provider) is { Count: > 0 }
        && Prepare(ChatTarget.Gateway, ChatProtocol.ApiChat, modelId, settings) is not null;

    public static IReadOnlyDictionary<string, JsonObject>? AgentOptions(AppAgentDefinition? agent, string modelId, bool direct = false)
    {
        if (ProviderId(modelId) is not { } provider) return null;
        var model = agent?.ConfiguredModels.FirstOrDefault(model => model.Id == modelId && model.Type is null or "language");
        return model?.Extra?.GetValueOrDefault("providerMetadata") is { ValueKind: JsonValueKind.Object } options
            ? new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase) { [provider] = JsonNode.Parse(options.GetRawText())!.AsObject() } : null;
    }

    // The request only carries one document per provider, so unresolved candidates must agree.
    public static IReadOnlyDictionary<string, JsonObject> WithAgentDefaults(AppAgentDefinition? agent,
        IReadOnlyDictionary<string, JsonObject> saved, IReadOnlyList<string> candidates)
    {
        if (candidates.Count == 0 || ProviderId(candidates[0]) is not { } provider || saved.ContainsKey(provider) ||
            AgentOptions(agent, candidates[0])?.GetValueOrDefault(provider) is not { } options ||
            candidates.Skip(1).Any(id => !JsonNode.DeepEquals(options, AgentOptions(agent, id)?.GetValueOrDefault(provider)))) return saved;
        return new Dictionary<string, JsonObject>(saved, StringComparer.OrdinalIgnoreCase) { [provider] = options };
    }

    internal static Dictionary<string, JsonObject> Persistent(Dictionary<string, JsonObject>? source)
    {
        var result = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        if (source is not null)
            foreach (var (provider, options) in source)
                if (options is not null)
                    result[provider.ToLowerInvariant()] = Adapters.TryGetValue(provider, out var adapter)
                        ? adapter.Persist(options) : (JsonObject)options.DeepClone();
        return result;
    }

    internal static ChatProviderRequest? Prepare(ChatTarget target, ChatProtocol protocol, string modelId,
        IReadOnlyDictionary<string, JsonObject>? settings, bool hostedToolSearch = false)
    {
        if (ProviderId(modelId) is not { } provider) return null;
        var saved = settings?.GetValueOrDefault(provider);
        var (options, adapter) = RequestOptions(target, protocol, modelId, provider, saved, hostedToolSearch: hostedToolSearch);
        return options is { Count: > 0 } ? new(provider, JsonSerializer.SerializeToElement(options), adapter?.Headers(saved ?? new(), options),
            provider == "anthropic" && AnthropicResumption.Enabled(options) ? AnthropicChatOptions.MaxResumptions(saved) : null) : null;
    }

    private static (JsonObject? Options, Adapter? Adapter) RequestOptions(ChatTarget target, ChatProtocol protocol, string modelId,
        string provider, JsonObject? saved, Action<int>? onTool = null, bool hostedToolSearch = false)
    {
        if (target is not (ChatTarget.Gateway or ChatTarget.Direct)) return default;
        if (!Adapters.TryGetValue(provider, out var adapter))
        {
            if (target == ChatTarget.Gateway && protocol is not (ChatProtocol.ApiChat or ChatProtocol.ChatCompletions)
                && provider is not ("ditfa" or "speko")) return default;
            if (onTool is not null && saved?["tools"] is JsonArray passthrough)
                for (var i = 0; i < passthrough.Count; i++) onTool(i);
            return (saved, null);
        }
        if (saved is null && !adapter.ApplyWhenUnset) return default;
        saved ??= new();
        if (modelId == "openai/gpt-audio-1.5")
        {
            if (protocol is not (ChatProtocol.ApiChat or ChatProtocol.Responses)) return default;
            var audioOptions = new JsonObject();
            if (saved["modalities"] is JsonArray modalities)
            {
                audioOptions["modalities"] = modalities.DeepClone();
                if (modalities.Any(item => item is JsonValue value && value.TryGetValue<string>(out var mode) && mode == "audio"))
                    audioOptions["audio"] = saved["audio"]?.DeepClone();
            }
            return (audioOptions, null);
        }
        if (target == ChatTarget.Gateway && provider == "openai" && OpenAIManagedChat.Options(saved, modelId) is { } managed)
            return (managed, null);
        if (!adapter.Routes.Contains(protocol)) return default;
        var options = (JsonObject)saved.DeepClone();
        if (provider == "openai") { options.Remove("modalities"); options.Remove("audio"); }
        // Match the rows that survive request preparation by identity, not type or normalized value.
        var tools = onTool is not null && options["tools"] is JsonArray rows ? rows.ToArray() : null;
        adapter.Request(options, target == ChatTarget.Gateway && hostedToolSearch);
        if (tools is not null && options["tools"] is JsonArray active)
            for (var i = 0; i < tools.Length; i++)
                if (tools[i] is { } row && ReferenceEquals(row.Parent, active)) onTool!(i);
        return (options, adapter);
    }

    public static IReadOnlyList<NativeToolBadge> ToolBadges(ChatTarget target, ChatProtocol protocol,
        IEnumerable<string> modelIds, IReadOnlyDictionary<string, JsonObject> settings)
    {
        var badges = new List<NativeToolBadge>();
        foreach (var models in modelIds.Where(id => ProviderId(id) is not null).GroupBy(id => ProviderId(id)!))
        {
            var provider = models.Key;
            if (settings.GetValueOrDefault(provider) is not { } saved || saved["tools"] is not JsonArray { Count: > 0 } tools) continue;
            var active = new HashSet<int>();
            foreach (var model in models.Distinct(StringComparer.Ordinal))
                RequestOptions(target, protocol, model, provider, saved, index => active.Add(index));
            foreach (var i in active.Order())
                if (tools[i] is { } row && (row is JsonObject || !string.IsNullOrWhiteSpace(ToolText(row))))
                    badges.Add(new(provider, i, row, ToolLabel(row)));
        }
        return badges;
    }

    public static Dictionary<string, JsonObject>? WithoutTool(IReadOnlyDictionary<string, JsonObject> settings, NativeToolBadge badge)
    {
        if (settings.GetValueOrDefault(badge.Provider) is not { } source || source["tools"] is not JsonArray tools
            || badge.Index < 0 || badge.Index >= tools.Count || !ReferenceEquals(tools[badge.Index], badge.Row)) return null;
        var next = new Dictionary<string, JsonObject>(settings, StringComparer.OrdinalIgnoreCase);
        var options = (JsonObject)source.DeepClone();
        var remaining = options["tools"]!.AsArray();
        remaining.RemoveAt(badge.Index);
        if (remaining.Count == 0) options.Remove("tools");
        if (options.Count == 0) next.Remove(badge.Provider);
        else next[badge.Provider] = options;
        return next;
    }

    private static string? ToolLabel(JsonNode value)
    {
        var tool = value as JsonObject;
        var label = new[] { ToolText(value), ToolText(tool?["name"]), ToolText((tool?["function"] as JsonObject)?["name"]),
            ToolText(tool?["server_label"]), ToolText(tool?["type"]), tool is { Count: 1 } ? tool.First().Key : null }
            .FirstOrDefault(text => !string.IsNullOrWhiteSpace(text));
        if (label is null) return null;
        var words = Regex.Replace(Regex.Replace(label, "([a-z0-9])([A-Z])", "$1 $2"), "[_-]+", " ").Trim();
        return words.Length == 0 ? null : char.ToUpperInvariant(words[0]) + words[1..];
    }

    private static string? ToolText(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}

public sealed record NativeToolBadge(string Provider, int Index, JsonNode Row, string? Label)
{
    public string? NativeType => (Row is JsonObject tool ? tool["type"] : Row) is JsonValue value
        && value.TryGetValue<string>(out var type) && !string.IsNullOrWhiteSpace(type) ? type : null;
}
internal sealed record ChatProviderRequest(string Provider, JsonElement Options, IReadOnlyDictionary<string, string>? Headers, int? MaxResumptions = null);

internal static class OpenAIChatOptions
{
    private const string EncryptedReasoning = "reasoning.encrypted_content";

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    private static bool? Flag(JsonNode? node) => node is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;

    public static JsonObject Persistent(JsonObject source, bool keepInlineShellSkills = false)
    {
        var options = (JsonObject)source.DeepClone();
        if (options["tools"] is JsonArray tools)
            foreach (var tool in tools.OfType<JsonObject>())
                if (Container(tool) is { } container)
                {
                    FilterSecrets(container, persist: true);
                    if (!keepInlineShellSkills && Text(tool["type"]) == "shell")
                        Filter(container, "skills", skill => skill is not JsonObject entry || Text(entry["type"]) != "inline");
                }
        return options;
    }

    internal static void ForChat(JsonObject options, bool hostedToolSearch = false)
    {
        // Those are fields of the managed session API, not of a Responses turn.
        options.Remove("agent");
        options.Remove("environment");
        var includeEnabled = Flag(options["includeEncryptedReasoning"]) != false;
        options.Remove("includeEncryptedReasoning");
        if (!includeEnabled)
        {
            var includes = options["include"] as JsonArray ?? new();
            for (var i = includes.Count - 1; i >= 0; i--)
                if (Text(includes[i]) == EncryptedReasoning) includes.RemoveAt(i);
            options["include"] = includes;
        }
        else if (options["include"] is JsonArray includes)
        {
            if (!includes.Any(item => Text(item) == EncryptedReasoning)) includes.Add(EncryptedReasoning);
        }
        else options.Remove("include");

        Filter(options, "tools", item =>
        {
            if (item is not JsonObject tool) return true;
            switch (Text(tool["type"]))
            {
                // Windows can forward client execution when the selected gateway hosts the search.
                case "tool_search": return Text(tool["execution"]) != "client" || hostedToolSearch;
                case "file_search": return tool["vector_store_ids"] is not JsonArray { Count: 0 };
                case "code_interpreter" when Text(tool["container"]) == "": return false;
                case "shell":
                    var environment = tool["environment"] as JsonObject;
                    if (Text(environment?["type"]) is "local" or "container_reference") return false;
                    if (environment is null) tool["environment"] = environment = new JsonObject();
                    Filter(environment, "skills", skill => skill is not JsonObject entry || Text(entry["type"]) != "skill_reference"
                        || !string.IsNullOrWhiteSpace(Text(entry["skill_id"])));
                    break;
            }
            if (Container(tool) is { } container) FilterSecrets(container, persist: false);
            return true;
        });
        if (options["tools"] is not JsonArray) options.Remove("tools");
        if (options["reasoning"] is JsonObject reasoning && HasPersistent(reasoning))
        {
            reasoning.Remove("effort");
            if (options["tools"] is not JsonArray tools) options["tools"] = tools = [];
            if (!tools.OfType<JsonObject>().Any(tool => Text(tool["type"]) == "clock")) tools.Add(new JsonObject { ["type"] = "clock" });
            if (options["include"] is not JsonArray include) options["include"] = include = [];
            if (!include.Any(item => Text(item) == EncryptedReasoning)) include.Add(EncryptedReasoning);
        }
    }

    internal static bool HasPersistent(JsonObject? reasoning) => reasoning?["experimental"] is JsonObject experimental
        && experimental["persistent"] is JsonObject;

    internal static bool HasPersistent(ChatProviderRequest? provider) => provider?.Provider == "openai"
        && PortableConversations.Value(PortableConversations.Value(PortableConversations.Value(provider.Options, "reasoning"), "experimental"),
            "persistent").ValueKind == JsonValueKind.Object;

    internal static bool HasClientToolSearch(ChatProviderRequest? provider) => provider?.Provider == "openai"
        && PortableConversations.Value(provider.Options, "tools") is { ValueKind: JsonValueKind.Array } tools
        && tools.EnumerateArray().Any(tool => PortableConversations.String(tool, "type") == "tool_search"
            && PortableConversations.String(tool, "execution") == "client");

    public static IReadOnlyDictionary<string, string>? Headers(JsonObject options) =>
        options["multi_agent"] is JsonObject multi && Flag(multi["enabled"]) == true
            ? new Dictionary<string, string> { ["OpenAI-Beta"] = "responses_multi_agent=v1" } : null;

    private static JsonObject? Container(JsonObject tool) => Text(tool["type"]) switch
    {
        "code_interpreter" => tool["container"] as JsonObject,
        "shell" => tool["environment"] as JsonObject,
        _ => null
    };

    private static void FilterSecrets(JsonObject container, bool persist)
    {
        if (container["network_policy"] is not JsonObject network) return;
        Filter(network, "domain_secrets", row =>
        {
            if (row is not JsonObject secret) return persist;
            if (!persist) return !string.IsNullOrWhiteSpace(Text(secret["domain"]))
                && !string.IsNullOrWhiteSpace(Text(secret["name"])) && Text(secret["value"]) is { Length: > 0 };
            secret.Remove("value");
            return true;
        });
    }

    private static void Filter(JsonObject parent, string key, Func<JsonNode?, bool> keep)
    {
        if (parent[key] is not JsonArray rows) return;
        for (var i = rows.Count - 1; i >= 0; i--)
            if (!keep(rows[i])) rows.RemoveAt(i);
        if (rows.Count == 0) parent.Remove(key);
    }
}

using System.Text.Json;
using System.Text.Json.Nodes;

namespace Streaik.Client;

/// <summary>Provider documents use native names and values; only request-specific policy lives here.</summary>
public static class ChatProviderSettings
{
    private sealed record Adapter(ChatProtocol[] Routes, Func<JsonObject, JsonObject> Persist,
        Func<JsonObject, JsonObject> Request, Func<JsonObject, JsonObject, IReadOnlyDictionary<string, string>?> Headers,
        bool ApplyWhenUnset = false);

    private static readonly Dictionary<string, Adapter> Adapters = new(StringComparer.OrdinalIgnoreCase)
    {
        ["openai"] = new([ChatProtocol.ApiChat, ChatProtocol.Responses], OpenAIChatOptions.Persistent,
            OpenAIChatOptions.ForChat, (_, body) => OpenAIChatOptions.Headers(body)),
        ["anthropic"] = new([ChatProtocol.ApiChat, ChatProtocol.Messages], options => (JsonObject)options.DeepClone(),
            AnthropicChatOptions.ForChat, AnthropicChatOptions.Headers, ApplyWhenUnset: true)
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
        if (ProviderId(modelId) is not { } provider || !direct && !Adapters.ContainsKey(provider)) return null;
        var model = agent?.ConfiguredModels.FirstOrDefault(model => model.Id == modelId && model.Type is null or "language");
        return model?.Extra?.GetValueOrDefault("providerMetadata") is { ValueKind: JsonValueKind.Object } options
            ? new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase) { [provider] = JsonNode.Parse(options.GetRawText())!.AsObject() } : null;
    }

    internal static Dictionary<string, JsonObject> Persistent(Dictionary<string, JsonObject>? source)
    {
        var result = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        if (source is not null)
            foreach (var (provider, options) in source)
                if (options is { Count: > 0 })
                    result[provider.ToLowerInvariant()] = Adapters.TryGetValue(provider, out var adapter)
                        ? adapter.Persist(options) : (JsonObject)options.DeepClone();
        return result;
    }

    internal static ChatProviderRequest? Prepare(ChatTarget target, ChatProtocol protocol, string modelId,
        IReadOnlyDictionary<string, JsonObject>? settings)
    {
        if (target is not (ChatTarget.Gateway or ChatTarget.Direct) || ProviderId(modelId) is not { } provider) return null;
        var saved = settings?.GetValueOrDefault(provider);
        if (!Adapters.TryGetValue(provider, out var adapter))
            return target == ChatTarget.Direct && saved is { Count: > 0 }
                ? new(provider, JsonSerializer.SerializeToElement(saved), null) : null;
        if (saved is null && !adapter.ApplyWhenUnset) return null;
        saved ??= new();
        if (target == ChatTarget.Gateway && provider == "openai" && OpenAIManagedChat.Options(saved, modelId) is { } managed)
            return new(provider, JsonSerializer.SerializeToElement(managed), null);
        if (!adapter.Routes.Contains(protocol)) return null;
        var options = adapter.Request(saved);
        return options.Count == 0 ? null : new(provider, JsonSerializer.SerializeToElement(options), adapter.Headers(saved, options));
    }
}

internal sealed record ChatProviderRequest(string Provider, JsonElement Options, IReadOnlyDictionary<string, string>? Headers);

internal static class OpenAIChatOptions
{
    private const string EncryptedReasoning = "reasoning.encrypted_content";

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    private static bool? Flag(JsonNode? node) => node is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;

    public static JsonObject Persistent(JsonObject source)
    {
        var options = (JsonObject)source.DeepClone();
        if (options["tools"] is JsonArray tools)
            foreach (var tool in tools.OfType<JsonObject>())
                if (Container(tool) is { } container)
                {
                    FilterSecrets(container, persist: true);
                    if (Text(tool["type"]) == "shell")
                        Filter(container, "skills", skill => skill is not JsonObject entry || Text(entry["type"]) != "inline");
                }
        return options;
    }

    public static JsonObject ForChat(JsonObject source)
    {
        var options = (JsonObject)source.DeepClone();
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
                // Windows does not have the browser's client tool-search handler.
                case "tool_search": return Text(tool["execution"]) != "client";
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
        return options;
    }

    internal static bool HasPersistent(JsonObject? reasoning) => reasoning?["experimental"] is JsonObject experimental
        && experimental["persistent"] is JsonObject;

    internal static bool HasPersistent(ChatProviderRequest? provider) => provider?.Provider == "openai"
        && PortableConversations.Value(PortableConversations.Value(PortableConversations.Value(provider.Options, "reasoning"), "experimental"),
            "persistent").ValueKind == JsonValueKind.Object;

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

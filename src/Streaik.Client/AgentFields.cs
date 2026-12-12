using System.Text.Json;
using System.Text.Json.Nodes;

namespace Streaik.Client;

// Edit only fields owned by the form. Keep unrecognized options and wire shapes on a round trip.
public static class AgentFields
{
    public static JsonObject Read(AppAgentDefinition? definition)
    {
        var data = definition is null ? new() : JsonObject.Create(definition.ToJson())!;
        MigrateMcpCapabilities(data);
        return data;
    }

    public static string Text(JsonNode? value) => value is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : "";

    public static string[] Strings(JsonNode? value) => value is JsonArray items
        ? items.Select(Text).Where(text => !string.IsNullOrWhiteSpace(text)).ToArray() : [];

    public static string? Owner(AppAgentDefinition definition) => definition.Extra?.GetValueOrDefault("owned_by") is { ValueKind: JsonValueKind.String } owner
        ? owner.GetString() : null;

    public static string[] Tags(AppAgentDefinition definition) => definition.Extra?.GetValueOrDefault("tags") is { ValueKind: JsonValueKind.Array } tags
        ? tags.EnumerateArray().Where(tag => tag.ValueKind == JsonValueKind.String).Select(tag => tag.GetString()!).ToArray() : [];

    public static JsonObject[] Models(JsonObject data) => data["models"] is JsonArray { Count: > 0 } models
        ? models.OfType<JsonObject>().ToArray() : data["model"] is JsonObject model ? [model] : [];

    public static void SetModels(JsonObject data, IReadOnlyList<JsonObject> models)
    {
        var legacy = data["model"] as JsonObject;
        var primary = models.FirstOrDefault(model => Text(model["type"]) != "decision") ?? models.FirstOrDefault();
        if (data["models"] is JsonArray || models.Count > 1)
        {
            var previous = Models(data);
            data["models"] = new JsonArray(models.Select(model => model.DeepClone()).ToArray());
            if (legacy is null) return;
            var oldId = Text(legacy["id"]);
            if (models.Count == 0 || previous.Any(model => Text(model["id"]) == oldId) && models.All(model => Text(model["id"]) != oldId))
                Set(data, "model", primary?.DeepClone());
        }
        else Set(data, "model", primary?.DeepClone());
    }

    public static void Set(JsonObject data, string key, JsonNode? value)
    {
        if (value is null) data.Remove(key);
        else data[key] = value;
    }

    public static AppAgentDefinition MigrateMcpCapabilities(AppAgentDefinition definition) => definition.Extra?.ContainsKey("mcpClient") == true
        ? ToDefinition(Read(definition)) : definition;

    public static void MigrateMcpCapabilities(JsonObject data)
    {
        if (data["mcpClient"] is not JsonObject client || !client.TryGetPropertyValue("capabilities", out var capabilities)) return;
        if (SupportsForm(capabilities) && data["tools"] is JsonArray tools)
            foreach (var tool in tools.OfType<JsonObject>().Where(tool => Text(tool["type"]) == "mcp"
                && Text(tool["execution"]) is "" or "client" or "server" && tool["disabled"]?.ToJsonString() != "true"
                && tool["async"]?.ToJsonString() != "true" && !tool.ContainsKey("capabilities")))
                SetMcpForm(tool, true);
        client.Remove("capabilities");
        if (client.Count == 0) data.Remove("mcpClient");
    }

    public static bool SupportsForm(JsonNode? capabilities) => capabilities is JsonObject cap
        && cap["elicitation"] is JsonObject elicitation && elicitation["form"] is JsonObject;

    public static void SetMcpForm(JsonObject tool, bool enabled) => Set(tool, "capabilities", enabled
        ? new JsonObject { ["elicitation"] = new JsonObject { ["form"] = new JsonObject() } } : null);

    public static AppAgentDefinition ToDefinition(JsonObject data) => data.Deserialize<AppAgentDefinition>(ChatWire.Json)
        ?? throw new JsonException("Invalid agent definition.");
}

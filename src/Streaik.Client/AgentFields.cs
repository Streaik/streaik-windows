using System.Text.Json;
using System.Text.Json.Nodes;

namespace Streaik.Client;

// Edit only fields owned by the form. Keep unrecognized options and wire shapes on a round trip.
public static class AgentFields
{
    public static JsonObject Read(AppAgentDefinition? definition) => definition is null ? new() : JsonObject.Create(definition.ToJson())!;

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

    public static void PruneEmptyElicitation(JsonObject data)
    {
        if (data["mcpClient"] is not JsonObject client || client["capabilities"] is not JsonObject capabilities
            || capabilities["elicitation"] is JsonObject elicitation && (elicitation["form"] is JsonObject || elicitation["url"] is JsonObject)
            || !capabilities.Remove("elicitation")) return;
        if (capabilities.Count == 0) client.Remove("capabilities");
        if (client.Count == 0) data.Remove("mcpClient");
    }

    public static AppAgentDefinition ToDefinition(JsonObject data) => data.Deserialize<AppAgentDefinition>(ChatWire.Json)
        ?? throw new JsonException("Invalid agent definition.");
}

using System.Text.Json;
using System.Text.Json.Nodes;

namespace Streaik.Client;

public static class AppAgentImport
{
    public const int CountLimit = 64;
    public const int BatchByteLimit = 80 * 1024 * 1024;

    // One raw, UTF-8 agent definition per file. This is not a catalog or API response.
    public static async Task<(AppAgentDefinition Definition, int Bytes)> ReadAsync(Stream stream, long byteBudget, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var length = stream.Length - stream.Position;
        if (length > Math.Min(byteBudget, BatchByteLimit)) throw new InvalidDataException("The agent import exceeds the size limit.");
        if (length <= 0) throw new JsonException("The agent file is empty.");

        var data = new byte[(int)length];
        await stream.ReadExactlyAsync(data, ct).ConfigureAwait(false);
        if (stream.Position != stream.Length) throw new IOException("The agent file changed while being read.");
        ct.ThrowIfCancellationRequested();
        ReadOnlySpan<byte> json = data;
        if (json.StartsWith("\uFEFF"u8)) json = json[3..];
        var definition = JsonSerializer.Deserialize<AppAgentDefinition>(json, ChatWire.Json);
        if (!AppAgentLibrary.ValidDefinition(definition)) throw new JsonException("Invalid agent definition.");
        var imported = JsonObject.Create(definition!.ToJson())!;
        if (imported.Remove("mcpServers", out var legacy) && legacy is not null) AddLegacyMcpServers(imported, legacy);
        AgentFields.MigrateMcpClient(imported);
        return (AgentFields.ToDefinition(imported), data.Length);
    }

    private static void AddLegacyMcpServers(JsonObject definition, JsonNode legacy)
    {
        if (legacy is not JsonObject servers || definition["tools"] is not (null or JsonArray))
            throw new JsonException("Invalid legacy MCP servers or agent tools.");
        var tools = definition["tools"] as JsonArray ?? new();
        foreach (var (label, value) in servers)
        {
            if (value is not JsonObject server) throw new JsonException("Invalid legacy MCP server.");
            if (server["disabled"]?.ToJsonString() == "true" || tools.OfType<JsonObject>().Any(tool =>
                AgentFields.Text(tool["type"]) == "mcp" && AgentFields.Text(tool["server_label"]) == label)) continue;
            var url = AgentFields.Text(server["url"]);
            if (string.IsNullOrWhiteSpace(label) || label.Any(char.IsControl) || McpCatalog.Endpoint(url) is not { UserInfo.Length: 0 } ||
                AgentFields.Text(server["type"]) is not ("" or "http" or "streamable-http"))
                throw new JsonException("Invalid legacy MCP server URL, label or transport.");
            var tool = new JsonObject { ["type"] = "mcp", ["server_label"] = label, ["server_url"] = url };
            foreach (var key in new[] { "allowed_tools", "allowed_callers", "defer_loading", "namespace", "headers" })
                if (server[key] is { } option) tool[key] = option.DeepClone();
            tools.Add(tool);
        }
        if (definition["tools"] is null && tools.Count > 0) definition["tools"] = tools;
    }
}

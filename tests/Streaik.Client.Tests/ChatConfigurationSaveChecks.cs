using System.Text.Json.Nodes;
using Streaik.Client;

internal static class ChatConfigurationSaveChecks
{
    public static async Task RunAsync(CancellationToken token)
    {
        var draft = JsonNode.Parse("""
            {"models":[{"id":"openai/test","type":"language","providerHeaders":{"Authorization":"fixture","X-Public":"yes"},
              "providerMetadata":{"tools":[{"type":"web_search"}]}}],"tools":[
              {"type":"mcp","server_label":"notes","server_url":"https://notes.example.test/mcp","execution":"server",
               "authorization":"fixture","headers":{"X-Api-Key":"fixture","X-Public":"yes"},"allowed_tools":["list_notes"]},
              {"type":"mcp","server_label":"notes again","server_url":"https://notes.example.test/mcp"},
              {"type":"date_time","execution":"server"}]}
            """)!.AsObject();
        var skill = new LocalSkill(Guid.NewGuid(), 1, [new(1, DateTimeOffset.UtcNow,
            new("outline", "Outline a document.", "Write an outline.", "", "", "", [new("references/guide.md", [1, 2, 3])]))]) { Enabled = true };
        var definition = await ChatConfigurationSave.AgentAsync("Saved agent", (JsonObject)draft.DeepClone(), [skill], [],
            SkillExecution.Default, [], false, token);
        var mcp = ChatConfigurationSave.Tools(definition, "mcp").First();
        Check(definition.Name == "Saved agent" && definition.ConfiguredModels.Single().Id == "openai/test" &&
            definition.ConfiguredModels.Single().Extra!["providerHeaders"].GetProperty("X-Public").GetString() == "yes" &&
            !definition.ConfiguredModels.Single().Extra!["providerHeaders"].TryGetProperty("Authorization", out _) &&
            !mcp.TryGetProperty("authorization", out _) && !mcp.GetProperty("headers").TryGetProperty("X-Api-Key", out _) &&
            mcp.GetProperty("allowed_tools")[0].GetString() == "list_notes", "The agent preserves portable settings, not credentials.");
        Check(ChatConfigurationSave.StandaloneCount(definition, [], 0) == 2,
            "A repeated MCP endpoint counts once alongside a standalone skill.");
        var (plugin, omitted) = await ChatConfigurationSave.PluginAsync("saved-plugin", draft, [skill], [], null,
            SkillExecution.Default, [], false, false, token);
        Check(omitted && plugin.Skills.SequenceEqual(["outline"]) && plugin.Data.Files.Any(file => file.Path == "skills/outline/references/guide.md") &&
            plugin.Servers.First().Configuration.GetProperty("headers").GetProperty("X-Public").GetString() == "yes" &&
            !plugin.Servers.First().Configuration.GetProperty("headers").TryGetProperty("X-Api-Key", out _),
            "The plugin carries the skill files and a portable MCP server, and reports omitted settings.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

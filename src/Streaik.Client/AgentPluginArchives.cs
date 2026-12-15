using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using static Streaik.Client.AgentFields;

namespace Streaik.Client;

public static class AgentPluginArchives
{
    private const int CountLimit = 32, TotalLimit = 50 * 1024 * 1024;

    internal static string Binding(JsonArray archives) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(archives)));

    public static bool IsDirectPluginTool(JsonObject tool) => Text(tool["type"]) == "plugins" &&
        (tool["allowed_callers"] is not JsonArray callers || callers.Any(caller => Text(caller) == "direct"));

    public static bool HasClientArchives(AppAgentDefinition? agent, ChatTarget target) =>
        ArchivesForChat(agent, target, hosted: false).Any();

    public static JsonArray ForChat(AppAgentDefinition? agent, ChatTarget target, bool hosted)
    {
        var result = new JsonArray();
        foreach (var entries in ArchivesForChat(agent, target, hosted))
            foreach (var entry in JsonArray.Create(entries)!) result.Add(entry?.DeepClone());
        Validate(result);
        return result;
    }

    private static IEnumerable<JsonElement> ArchivesForChat(AppAgentDefinition? agent, ChatTarget target, bool hosted)
    {
        if (target == ChatTarget.Agents || hosted && target != ChatTarget.Gateway ||
            agent?.Extra?.GetValueOrDefault("tools") is not { ValueKind: JsonValueKind.Array } tools) yield break;
        foreach (var tool in tools.EnumerateArray())
        {
            if (tool.ValueKind != JsonValueKind.Object || !tool.TryGetProperty("type", out var type) || !Is(type, "plugins") ||
                tool.TryGetProperty("allowed_callers", out var callers) && callers.ValueKind == JsonValueKind.Array && !callers.EnumerateArray().Any(caller => Is(caller, "direct")) ||
                (target == ChatTarget.Gateway && tool.TryGetProperty("execution", out var execution) && Is(execution, "server")) != hosted ||
                !tool.TryGetProperty("plugins", out var entries) || entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() == 0) continue;
            yield return entries;
        }

        static bool Is(JsonElement value, string text) => value.ValueKind == JsonValueKind.String && value.ValueEquals(text);
    }

    public static IEnumerable<KeyValuePair<string, SkillDraft>> PackagedSkills(AgentPluginPackage package)
    {
        foreach (var name in package.Skills)
        {
            var prefix = $"skills/{name}/";
            var files = package.Data.Files.Where(file => file.Data is not null && file.Path.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
            var manifest = files.Single(file => file.Path == prefix + "SKILL.md");
            SkillDraft skill;
            try
            {
                skill = LocalSkills.Validate(SkillImport.ParseManifest(manifest.Data!) with { Files = files.Where(file => file != manifest)
                    .Select(file => new SkillResource(file.Path[prefix.Length..], file.Data!)).ToArray() });
            }
            catch (ClientFailure) { continue; }
            yield return new($"plugin:{package.Manifest.Name}/{name}", skill);
        }
    }

    public static async Task<JsonObject> PackAsync(AgentPluginPackage package, CancellationToken token)
    {
        using var zip = new MemoryStream();
        await package.ExportZipAsync(zip, token);
        if (zip.Length > AgentPluginPackage.PackageLimit) throw new ClientFailure("A plugin archive cannot exceed 32 MiB.");
        return new() { ["type"] = "base64", ["media_type"] = "application/zip", ["data"] = Convert.ToBase64String(zip.GetBuffer(), 0, (int)zip.Length) };
    }

    public static async Task<AgentPluginPackage> UnpackAsync(JsonNode? entry, CancellationToken token)
    {
        Size(entry);
        try
        {
            using var zip = new MemoryStream(Convert.FromBase64String(Text(entry!["data"])));
            return await AgentPluginPackage.ImportZipAsync(zip, token);
        }
        catch (FormatException) { throw new ClientFailure("Invalid plugin archive encoding."); }
    }

    public static void Validate(IEnumerable<JsonNode?> entries)
    {
        int count = 0;
        long bytes = 0;
        foreach (var entry in entries)
        {
            if (++count > CountLimit) throw new ClientFailure("An agent supports at most 32 attached plugins.");
            if ((bytes += Size(entry)) > TotalLimit) throw new ClientFailure("Plugin archives exceed the 50 MiB total limit.");
        }
    }

    private static int Size(JsonNode? entry)
    {
        if (entry is not JsonObject archive || Text(archive["type"]) != "base64" || Text(archive["media_type"]) != "application/zip")
            throw new ClientFailure("Expected a base64 plugin ZIP archive.");
        var data = Text(archive["data"]);
        if (data.Length == 0 || data.Length % 4 != 0 || data.Length > ((AgentPluginPackage.PackageLimit + 2) / 3) * 4)
            throw new ClientFailure("Invalid plugin archive size.");
        var bytes = data.Length / 4 * 3 - (data.EndsWith("==", StringComparison.Ordinal) ? 2 : data.EndsWith('=') ? 1 : 0);
        if (bytes > AgentPluginPackage.PackageLimit) throw new ClientFailure("A plugin archive cannot exceed 32 MiB.");
        return bytes;
    }
}

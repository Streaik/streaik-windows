using System.IO.Compression;
using System.Text.Json;

namespace Streaik.Client;

public static partial class CatalogExport
{
    private static string UniqueName(HashSet<string> names, string name)
    {
        var candidate = name;
        for (var i = 2; !names.Add(candidate); i++) candidate = $"{name}-{i}";
        return candidate;
    }

    private static string AgentName(string name)
    {
        var clean = new string(name.Trim().Take(120).Select(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c) ? '_' : c).ToArray()).TrimEnd('.', ' ');
        if (clean.Length == 0) return "agent";
        var stem = clean.Split('.')[0].ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" || stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && char.IsDigit(stem[3])
            ? "_" + clean : clean;
    }

    public static async Task AgentsAsync(Stream destination, IEnumerable<AppAgentEntry> local, CancellationToken ct)
    {
        using var zip = new ZipArchive(destination, ZipArchiveMode.Create, leaveOpen: true);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var agent in local)
        {
            ct.ThrowIfCancellationRequested();
            var name = UniqueName(names, AgentName(agent.Definition.Name));
            var definition = Portable(agent.Definition.ToJson()).AsObject();
            await ChatConfigurationSave.CleanAgentAsync(definition, ct);
            using var entry = zip.CreateEntry(name + ".json").Open();
            await JsonSerializer.SerializeAsync(entry, definition, ChatWire.Json, ct);
        }
    }

    public static async Task SkillsAsync(Stream destination, IEnumerable<LocalSkill> local, CancellationToken ct)
    {
        using var zip = new ZipArchive(destination, ZipArchiveMode.Create, leaveOpen: true);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var skill in local)
        {
            var draft = LocalSkills.Validate(skill.Current.Draft);
            if (!names.Add(draft.Name)) throw new InvalidDataException("Duplicate local skill name.");
            if (draft.Metadata is not null)
                draft = draft with { Metadata = Portable(JsonSerializer.SerializeToElement(draft.Metadata)).Deserialize<Dictionary<string, string>>() };
            await LocalSkills.WriteEntriesAsync(zip, draft, ct);
        }
    }

    public static async Task PluginsAsync(Stream destination, IEnumerable<AgentPluginPackage> installed, CancellationToken ct)
    {
        using var zip = new ZipArchive(destination, ZipArchiveMode.Create, leaveOpen: true);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var plugin in installed)
            await plugin.WriteEntriesAsync(zip, UniqueName(names, plugin.Manifest.Name) + "/", ct);
    }

    internal static byte[] PortableConfig(byte[] data)
    {
        using var json = JsonDocument.Parse(data);
        var safe = JsonSerializer.SerializeToUtf8Bytes(Portable(json.RootElement));
        using var result = JsonDocument.Parse(safe);
        return JsonElement.DeepEquals(json.RootElement, result.RootElement) ? data : safe;
    }
}

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Streaik.Client;

public sealed record SkillResource(string Path, byte[] Data);
public sealed record SkillDraft(string Name, string Description, string Instructions, string License, string Compatibility,
    string AllowedTools, SkillResource[] Files);
public sealed record SkillVersion(int Number, DateTimeOffset Created, SkillDraft Draft);
public sealed record LocalSkill(Guid Id, int DefaultVersion, SkillVersion[] Versions)
{
    [JsonIgnore]
    public SkillVersion Current => Versions.Single(version => version.Number == DefaultVersion);
}

public static partial class LocalSkills
{
    public const int ManifestLimit = 256 * 1024;
    public const int BundleLimit = 16 * 1024 * 1024;

    [GeneratedRegex("\\A[a-z0-9]+(?:-[a-z0-9]+)*\\z", RegexOptions.CultureInvariant)]
    private static partial Regex SkillName();

    public static SkillDraft Validate(SkillDraft draft)
    {
        var name = draft.Name.Trim();
        if (name.Length > 64 || !SkillName().IsMatch(name))
            throw new ClientFailure("Use a name of 1–64 lowercase letters, numbers, and single hyphens.");
        var description = draft.Description.Trim();
        if (description.Length == 0 || description.EnumerateRunes().Count() > 1024)
            throw new ClientFailure("A description of 1–1024 characters is required.");
        var compatibility = draft.Compatibility.Trim();
        if (compatibility.EnumerateRunes().Count() > 500)
            throw new ClientFailure("Compatibility must be at most 500 characters.");
        var result = draft with { Name = name, Description = description, Instructions = draft.Instructions.Trim(),
            License = draft.License.Trim(), Compatibility = compatibility, AllowedTools = draft.AllowedTools.Trim() };

        var size = Encoding.UTF8.GetByteCount(Manifest(result));
        if (size > ManifestLimit) throw new ClientFailure("SKILL.md exceeds 256 KiB.");
        ValidateResources(result.Files, size);
        return result;
    }

    internal static string Manifest(SkillDraft draft)
    {
        // JSON-quoted scalars are valid YAML.
        var manifest = new StringBuilder("---\n");
        void Field(string key, string value) => manifest.Append(key).Append(": ").Append(JsonSerializer.Serialize(value)).Append('\n');
        Field("name", draft.Name);
        Field("description", draft.Description);
        if (draft.License.Length > 0) Field("license", draft.License);
        if (draft.Compatibility.Length > 0) Field("compatibility", draft.Compatibility);
        if (draft.AllowedTools.Length > 0) Field("allowed-tools", draft.AllowedTools);
        manifest.Append("---\n");
        if (draft.Instructions.Length > 0) manifest.Append('\n').Append(draft.Instructions).Append('\n');
        return manifest.ToString();
    }

    public static string ResourcePath(string path)
    {
        path = path.Trim();
        var segments = path.Split('/');
        if (path.Length > 512 || path.Any(c => char.IsControl(c) || c is '\\' or ':' or '<' or '>' or '"' or '|' or '?' or '*')
            || segments.Any(segment => string.IsNullOrWhiteSpace(segment) || segment.EndsWith('.') || segment.EndsWith(' ')))
            throw new ClientFailure("Use a safe path relative to the skill folder, such as references/guide.md.");
        if (segments[^1].Equals("SKILL.md", StringComparison.OrdinalIgnoreCase))
            throw new ClientFailure("Edit the manifest in the SKILL.md tab.");
        return path;
    }

    public static void ValidateResources(IReadOnlyList<SkillResource> files, long manifestSize = 0)
    {
        if (files.Count > 511) throw new ClientFailure("A skill can contain at most 512 files including SKILL.md.");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "SKILL.md" };
        var size = manifestSize;
        foreach (var file in files)
        {
            var path = ResourcePath(file.Path);
            if (path != file.Path || !paths.Add(path)) throw new ClientFailure("Duplicate or invalid skill resource path.");
            size += file.Data.LongLength;
            if (size > BundleLimit) throw new ClientFailure("The expanded skill exceeds 16 MiB.");
        }
        foreach (var path in paths)
            for (var slash = path.IndexOf('/'); slash >= 0; slash = path.IndexOf('/', slash + 1))
                if (paths.Contains(path[..slash])) throw new ClientFailure("A skill path cannot be both a file and a folder.");
    }

    public static LocalSkill[] SaveVersion(IReadOnlyList<LocalSkill> skills, SkillDraft draft, Guid? id = null)
    {
        draft = Validate(draft);
        CheckName(skills, draft.Name, id);
        var now = DateTimeOffset.UtcNow;
        if (id is null) return [.. skills, new(Guid.NewGuid(), 1, [new(1, now, draft)])];
        var skill = Find(skills, id.Value);
        var number = checked(skill.Versions.Max(v => v.Number) + 1);
        return skills.Select(item => item.Id == id ? item with { DefaultVersion = number,
            Versions = [.. item.Versions, new(number, now, draft)] } : item).ToArray();
    }

    public static LocalSkill[] SetDefault(IReadOnlyList<LocalSkill> skills, Guid id, int number)
    {
        var version = Find(skills, id).Versions.SingleOrDefault(v => v.Number == number)
            ?? throw new ClientFailure("This skill version no longer exists.");
        CheckName(skills, version.Draft.Name, id);
        return skills.Select(skill => skill.Id == id ? skill with { DefaultVersion = number } : skill).ToArray();
    }

    public static LocalSkill[] Delete(IReadOnlyList<LocalSkill> skills, Guid id) =>
        skills.Where(skill => skill.Id != id).ToArray();

    private static LocalSkill Find(IReadOnlyList<LocalSkill> skills, Guid id) =>
        skills.SingleOrDefault(skill => skill.Id == id) ?? throw new ClientFailure("This skill no longer exists.");

    private static void CheckName(IReadOnlyList<LocalSkill> skills, string name, Guid? id)
    {
        if (skills.Any(skill => skill.Id != id && skill.Current.Draft.Name == name))
            throw new ClientFailure("A local skill with this name already exists.");
    }
}

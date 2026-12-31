using System.IO.Compression;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.Serialization;

namespace Streaik.Client;

public sealed record SkillResource(string Path, byte[] Data);
public sealed record SkillDraft(string Name, string Description, string Instructions, string License, string Compatibility,
    string AllowedTools, SkillResource[] Files)
{
    public Dictionary<string, string>? Metadata { get; init; }
}
public sealed record SkillVersion(int Number, DateTimeOffset Created, SkillDraft Draft);
public sealed record LocalSkill(Guid Id, int DefaultVersion, SkillVersion[] Versions)
{
    public bool Enabled { get; init; }
    [JsonIgnore]
    public SkillVersion Current => Versions.Single(version => version.Number == DefaultVersion);
}

public static partial class LocalSkills
{
    internal static async Task WriteEntriesAsync(ZipArchive zip, SkillDraft draft, CancellationToken ct)
    {
        await AddAsync("SKILL.md", Encoding.UTF8.GetBytes(Manifest(draft)));
        foreach (var file in draft.Files) await AddAsync(file.Path, file.Data);

        async Task AddAsync(string path, byte[] data)
        {
            ct.ThrowIfCancellationRequested();
            using var stream = zip.CreateEntry(draft.Name + "/" + path, CompressionLevel.Fastest).Open();
            await stream.WriteAsync(data, ct);
        }
    }

    public const int ManifestLimit = 256 * 1024;
    public const int BundleLimit = 16 * 1024 * 1024;
    private static readonly ISerializer ManifestYaml = new SerializerBuilder().DisableAliases()
        .WithDefaultScalarStyle(ScalarStyle.DoubleQuoted).Build();

    [GeneratedRegex("\\A[a-z0-9]+(?:-[a-z0-9]+)*\\z", RegexOptions.CultureInvariant)]
    private static partial Regex SkillName();

    internal static bool IsName(string name) => name.Length <= 64 && SkillName().IsMatch(name);

    public static SkillDraft Validate(SkillDraft draft)
    {
        var name = draft.Name.Trim();
        if (!IsName(name))
            throw new ClientFailure("Use a name of 1–64 lowercase letters, numbers, and single hyphens.");
        var description = draft.Description.Trim();
        if (description.Length == 0 || description.EnumerateRunes().Count() > 1024)
            throw new ClientFailure("A description of 1–1024 characters is required.");
        var compatibility = draft.Compatibility.Trim();
        if (compatibility.EnumerateRunes().Count() > 500)
            throw new ClientFailure("Compatibility must be at most 500 characters.");
        if (draft.Metadata?.Values.Any(value => value is null) == true)
            throw new ClientFailure("Metadata must map text keys to text values.");
        var result = draft with { Name = name, Description = description, Instructions = draft.Instructions.Trim(),
            License = draft.License.Trim(), Compatibility = compatibility, AllowedTools = draft.AllowedTools.Trim() };

        var size = Encoding.UTF8.GetByteCount(Manifest(result));
        if (size > ManifestLimit) throw new ClientFailure("SKILL.md exceeds 256 KiB.");
        ValidateResources(result.Files, size);
        return result;
    }

    public static string Manifest(SkillDraft draft)
    {
        var fields = new Dictionary<string, object> { ["name"] = draft.Name, ["description"] = draft.Description };
        if (draft.License.Length > 0) fields["license"] = draft.License;
        if (draft.Compatibility.Length > 0) fields["compatibility"] = draft.Compatibility;
        if (draft.Metadata is not null) fields["metadata"] = draft.Metadata;
        if (draft.AllowedTools.Length > 0) fields["allowed-tools"] = draft.AllowedTools;
        var frontmatter = ManifestYaml.Serialize(fields).ReplaceLineEndings("\n");
        return $"---\n{frontmatter}---\n" + (draft.Instructions.Length > 0 ? $"\n{draft.Instructions}\n" : "");
    }

    public static string ResourcePath(string path)
    {
        path = path.Trim();
        if (!IsSafePath(path))
            throw new ClientFailure("Use a safe path relative to the skill folder, such as references/guide.md.");
        if (path.Split('/')[^1].Equals("SKILL.md", StringComparison.OrdinalIgnoreCase))
            throw new ClientFailure("Edit the manifest in the SKILL.md tab.");
        return path;
    }

    internal static bool IsSafePath(string path) => path.Length <= 512 && path == path.Trim()
        && !path.Any(c => char.IsControl(c) || c is '\\' or ':' or '<' or '>' or '"' or '|' or '?' or '*')
        && path.Split('/').All(segment => !string.IsNullOrWhiteSpace(segment) && !segment.EndsWith('.') && !segment.EndsWith(' '));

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
        if (id is null) return [.. skills, new LocalSkill(Guid.NewGuid(), 1, [new(1, now, draft)]) { Enabled = true }];
        var skill = Find(skills, id.Value);
        var number = checked(skill.Versions.Max(v => v.Number) + 1);
        return skills.Select(item => item.Id == id ? item with { DefaultVersion = number,
            Versions = [.. item.Versions, new(number, now, draft)] } : item).ToArray();
    }

    public static LocalSkill[] Import(IReadOnlyList<LocalSkill> skills, IReadOnlyList<SkillDraft> drafts)
    {
        var names = skills.Select(skill => skill.Current.Draft.Name).ToHashSet(StringComparer.Ordinal);
        var added = new List<LocalSkill>();
        var now = DateTimeOffset.UtcNow;
        foreach (var input in drafts)
        {
            var draft = Validate(input);
            if (!names.Add(draft.Name)) throw new ClientFailure($"The name “{draft.Name}” is already in the library or repeated in this import.");
            added.Add(new(Guid.NewGuid(), 1, [new(1, now, draft)]));
        }
        return [.. skills, .. added];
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

    public static LocalSkill[] SetEnabled(IReadOnlyList<LocalSkill> skills, Guid id, bool enabled)
    {
        Find(skills, id);
        return skills.Select(skill => skill.Id == id ? skill with { Enabled = enabled } : skill).ToArray();
    }

    private static LocalSkill Find(IReadOnlyList<LocalSkill> skills, Guid id) =>
        skills.SingleOrDefault(skill => skill.Id == id) ?? throw new ClientFailure("This skill no longer exists.");

    private static void CheckName(IReadOnlyList<LocalSkill> skills, string name, Guid? id)
    {
        if (skills.Any(skill => skill.Id != id && skill.Current.Draft.Name == name))
            throw new ClientFailure("A local skill with this name already exists.");
    }
}

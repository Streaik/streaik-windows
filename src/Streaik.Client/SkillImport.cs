using System.IO.Compression;
using System.IO.Hashing;
using System.Text;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Streaik.Client;

public sealed record SkillImportResult(SkillDraft[] Drafts, long ExpandedBytes);

public static partial class SkillImport
{
    public const int CountLimit = 64;
    private const int EntryLimit = 4096;
    private const string ManifestName = "SKILL.md";

    public static async Task<SkillImportResult> ReadAsync(Stream stream, string filename, long expandedBudget, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var budget = Math.Min(expandedBudget, LocalSkills.BundleLimit);
        switch (Path.GetExtension(filename).ToLowerInvariant())
        {
            case ".md":
                if (stream.Length is <= 0 or > LocalSkills.ManifestLimit) throw new ClientFailure("SKILL.md must be nonempty and at most 256 KiB.");
                if (stream.Length > budget) throw ExpandedLimit();
                var bytes = await ReadBytesAsync(stream, (int)stream.Length, ct);
                return new([LocalSkills.Validate(ParseManifest(bytes))], bytes.LongLength);
            case ".zip":
                if (stream.Length is <= 0 or > LocalSkills.BundleLimit) throw new ClientFailure("The skill ZIP must be between 1 byte and 16 MiB.");
                try { return await ReadZipAsync(stream, budget, ct); }
                catch (Exception error) when (error is InvalidDataException or EndOfStreamException)
                { throw new ClientFailure("The skill ZIP is corrupt or uses an unsupported format."); }
            default:
                throw new ClientFailure("Choose a skill Markdown (.md) or ZIP file.");
        }
    }

    private static async Task<SkillImportResult> ReadZipAsync(Stream stream, long budget, CancellationToken ct)
    {
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.Count > EntryLimit) throw new ClientFailure("The skill ZIP contains too many entries.");
        var paths = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var files = new List<ZipArchiveEntry>();
        long expanded = 0;
        foreach (var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var directory = entry.FullName.EndsWith('/');
            var path = directory ? entry.FullName[..^1] : entry.FullName;
            if (!LocalSkills.IsSafePath(path) || entry.IsEncrypted || (entry.ExternalAttributes >> 16 & 0xf000) == 0xa000
                || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                throw new ClientFailure("The skill ZIP contains an unsafe path, an encrypted entry, or a linked entry.");
            if (!paths.TryAdd(path, directory)) throw new ClientFailure("The skill ZIP contains duplicate paths.");
            if (entry.Length < 0 || entry.Length > budget - expanded) throw ExpandedLimit();
            if (directory)
            {
                if (entry.Length != 0) throw new ClientFailure("The skill ZIP contains an invalid directory entry.");
                continue;
            }
            expanded += entry.Length;
            files.Add(entry);
        }
        foreach (var path in paths.Keys)
            for (var slash = path.IndexOf('/'); slash >= 0; slash = path.IndexOf('/', slash + 1))
                if (paths.TryGetValue(path[..slash], out var directory) && !directory)
                    throw new ClientFailure("A skill path cannot be both a file and a folder.");

        var manifests = files.Where(entry => entry.Name.Equals(ManifestName, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (manifests.Length == 0 || manifests.Any(entry => entry.Name != ManifestName || entry.FullName.Count(c => c == '/') > 1))
            throw new ClientFailure("Place SKILL.md at the ZIP root or at the top of each named skill folder.");
        if (manifests.Length > CountLimit) throw new ClientFailure($"Import up to {CountLimit} skills at once.");
        var flat = manifests.Any(entry => entry.FullName == ManifestName);
        if (flat && manifests.Length != 1) throw new ClientFailure("Use either a root SKILL.md or separate named skill folders, not both.");
        var roots = flat ? [] : manifests.Select(entry => TopFolder(entry.FullName)).ToHashSet(StringComparer.Ordinal);
        if (!flat && paths.Keys.Any(path => !roots.Contains(TopFolder(path))))
            throw new ClientFailure("Every top-level item in the ZIP must belong to a named skill folder containing SKILL.md.");

        var drafts = new List<SkillDraft>();
        foreach (var manifest in manifests)
        {
            if (manifest.Length is <= 0 or > LocalSkills.ManifestLimit) throw new ClientFailure("SKILL.md must be nonempty and at most 256 KiB.");
            var draft = ParseManifest(await ReadEntryAsync(manifest, ct));
            var prefix = flat ? "" : TopFolder(manifest.FullName) + "/";
            if (!flat && prefix != draft.Name + "/") throw new ClientFailure($"The skill folder “{prefix[..^1]}” must match the name in SKILL.md.");
            var entries = files.Where(entry => entry != manifest && entry.FullName.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
            if (entries.Length > 511) throw new ClientFailure("A skill can contain at most 512 files including SKILL.md.");
            var resources = new List<SkillResource>();
            foreach (var entry in entries)
            {
                var relative = entry.FullName[prefix.Length..];
                if (LocalSkills.ResourcePath(relative) != relative) throw new ClientFailure("The skill ZIP contains an invalid resource path.");
                resources.Add(new(relative, await ReadEntryAsync(entry, ct)));
            }
            drafts.Add(LocalSkills.Validate(draft with { Files = resources.ToArray() }));
        }
        return new(drafts.ToArray(), expanded);
    }

    private static string TopFolder(string path)
    {
        var slash = path.IndexOf('/');
        return slash < 0 ? path : path[..slash];
    }

    private static async Task<byte[]> ReadEntryAsync(ZipArchiveEntry entry, CancellationToken ct)
    {
        using var stream = entry.Open();
        var bytes = await ReadBytesAsync(stream, (int)entry.Length, ct);
        if (Crc32.HashToUInt32(bytes) != entry.Crc32) throw new InvalidDataException("ZIP checksum mismatch.");
        return bytes;
    }

    private static async Task<byte[]> ReadBytesAsync(Stream stream, int length, CancellationToken ct)
    {
        var bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes.AsMemory(), ct);
        if (await stream.ReadAsync(new byte[1].AsMemory(), ct) != 0) throw new InvalidDataException("Unexpected file length.");
        return bytes;
    }

    private static ClientFailure ExpandedLimit() => new("The expanded import exceeds 16 MiB.");

    internal static SkillDraft ParseManifest(byte[] bytes)
    {
        try
        {
            var text = new UTF8Encoding(false, true).GetString(bytes);
            using var reader = new StringReader(text.StartsWith('\uFEFF') ? text[1..] : text);
            if (reader.ReadLine() != "---") throw new ClientFailure("SKILL.md must start with YAML frontmatter between --- delimiters.");
            var yaml = new StringBuilder();
            string? line;
            while ((line = reader.ReadLine()) is not null && line != "---") yaml.AppendLine(line);
            if (line is null) throw new ClientFailure("SKILL.md is missing the closing --- delimiter.");

            var parser = new Parser(new StringReader(yaml.ToString()));
            parser.Consume<StreamStart>();
            parser.Consume<DocumentStart>();
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            Dictionary<string, string>? metadata = null;
            StartMapping(parser);
            while (!parser.TryConsume<MappingEnd>(out _))
            {
                var key = ReadText(parser);
                if (key == "metadata" && metadata is null)
                {
                    metadata = new(StringComparer.Ordinal);
                    StartMapping(parser);
                    while (!parser.TryConsume<MappingEnd>(out _))
                        if (!metadata.TryAdd(ReadText(parser), ReadText(parser))) throw new ClientFailure("SKILL.md metadata contains a duplicate key.");
                }
                else if (key is "name" or "description" or "license" or "compatibility" or "allowed-tools")
                {
                    if (!fields.TryAdd(key, ReadText(parser))) throw new ClientFailure($"SKILL.md contains a duplicate {key} field.");
                }
                else throw new ClientFailure("SKILL.md contains an unknown or repeated frontmatter field.");
            }
            parser.Consume<DocumentEnd>();
            parser.Consume<StreamEnd>();

            string Field(string key) => fields.GetValueOrDefault(key, "");
            var name = Field("name");
            if (!LocalSkills.IsName(name)) throw new ClientFailure("SKILL.md needs a name of 1–64 lowercase letters, numbers, and single hyphens.");
            var description = Field("description");
            if (string.IsNullOrWhiteSpace(description) || description.EnumerateRunes().Count() > 1024)
                throw new ClientFailure("SKILL.md needs a description of 1–1024 characters.");
            var compatibility = Field("compatibility");
            if (fields.ContainsKey("compatibility") && (string.IsNullOrWhiteSpace(compatibility) || compatibility.EnumerateRunes().Count() > 500))
                throw new ClientFailure("Compatibility must be 1–500 characters when provided.");
            return new(name, description, reader.ReadToEnd(), Field("license"), compatibility, Field("allowed-tools"), []) { Metadata = metadata };
        }
        catch (Exception error) when (error is YamlException or DecoderFallbackException)
        { throw new ClientFailure("SKILL.md must be UTF-8 and contain a YAML mapping of text fields and optional text metadata."); }
    }

    private static void StartMapping(IParser parser)
    {
        var mapping = parser.Consume<MappingStart>();
        if (!mapping.Anchor.IsEmpty || (!mapping.Tag.IsEmpty && mapping.Tag.Value != "tag:yaml.org,2002:map"))
            throw new ClientFailure("SKILL.md frontmatter must be a plain YAML mapping.");
    }

    private static string ReadText(IParser parser)
    {
        var scalar = parser.Consume<Scalar>();
        if (!scalar.Anchor.IsEmpty || (!scalar.Tag.IsEmpty ? scalar.Tag.Value != "tag:yaml.org,2002:str"
            : scalar.Style == ScalarStyle.Plain && PlainNonText().IsMatch(scalar.Value)))
            throw new ClientFailure("SKILL.md frontmatter values and metadata keys must be text. Quote numbers and booleans.");
        return scalar.Value;
    }

    // YAML 1.2 core scalars that do not resolve to strings when unquoted.
    [GeneratedRegex(@"\A(?:|~|null|Null|NULL|true|True|TRUE|false|False|FALSE|[-+]?(?:0o[0-7]+|0x[0-9a-fA-F]+|\.(?:inf|Inf|INF)|(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][-+]?[0-9]+)?)|\.(?:nan|NaN|NAN))\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex PlainNonText();
}

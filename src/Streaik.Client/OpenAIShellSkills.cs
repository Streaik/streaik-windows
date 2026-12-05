using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Tools;

namespace Streaik.Client;

public static class OpenAIShellSkills
{
    public static bool TryCentralId(string id, out string provider, out string skill)
    {
        var parts = id.Split('/', 3);
        provider = parts[0];
        skill = parts.Length == 2 ? parts[1] : "";
        return provider.Length is > 0 and <= 80 && provider.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-')
            && skill.Length <= 512 && !string.IsNullOrWhiteSpace(skill) && skill is not ("." or "..")
            && !skill.Any(c => char.IsControl(c) || c == '\\');
    }

    public static JsonObject Reference(string id) => new() { ["type"] = "skill_reference", ["skill_id"] = id };

    public static async Task<JsonObject> InlineLocalAsync(SkillDraft draft, CancellationToken ct)
    {
        draft = LocalSkills.Validate(draft);
        using var archive = new MemoryStream();
        using (var zip = new ZipArchive(archive, ZipArchiveMode.Create, leaveOpen: true))
        {
            await AddAsync("SKILL.md", Encoding.UTF8.GetBytes(LocalSkills.Manifest(draft)));
            foreach (var file in draft.Files) await AddAsync(file.Path, file.Data);

            async Task AddAsync(string path, byte[] data)
            {
                ct.ThrowIfCancellationRequested();
                using var stream = zip.CreateEntry(draft.Name + "/" + path, CompressionLevel.Fastest).Open();
                await stream.WriteAsync(data, ct);
            }
        }
        return Inline(draft.Name, draft.Description, archive);
    }

    internal static async Task<JsonObject> InlineCentralAsync(MemoryStream archive, CancellationToken ct)
    {
        var (name, description) = await SkillArchiveValidation.ReadMetadataAsync(archive, LocalSkills.BundleLimit, ct);
        ct.ThrowIfCancellationRequested();
        return Inline(name, description, archive);
    }

    private static JsonObject Inline(string name, string description, MemoryStream archive)
    {
        if (archive.Length is <= 0 or > LocalSkills.BundleLimit) throw new ClientFailure("The skill ZIP must be between 1 byte and 16 MiB.");
        return new()
        {
            ["type"] = "inline", ["name"] = name, ["description"] = description,
            ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = "application/zip",
                ["data"] = Convert.ToBase64String(archive.GetBuffer(), 0, (int)archive.Length) }
        };
    }
}

using System.Text.Json;
using System.Text.Json.Nodes;

namespace Streaik.Client;

public sealed record CentralSkillVersion(string Version, string Description);
public sealed record CentralSkillVersionPage(IReadOnlyList<CentralSkillVersion> Versions, string? NextCursor);

public sealed partial class StreaikApi
{
    public async Task<CentralSkillVersionPage> ListSkillVersionsAsync(string id, string? after, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var (path, provider) = SkillPath(id);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(root,
            $"{path}/versions?limit=50" + (after is null ? "" : "&after=" + Uri.EscapeDataString(after))));
        using var response = await SendAsync(request, new(ApiOperation.Skill, Provider: provider), token);
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token), cancellationToken: token);
        var page = json.RootElement;
        var more = Property(page, "has_more").ValueKind;
        if (Property(page, "data") is not { ValueKind: JsonValueKind.Array } data || more is not (JsonValueKind.True or JsonValueKind.False))
            throw new ClientFailure("The gateway returned an invalid version list.");
        var next = more == JsonValueKind.True ? Text(page, "last_id") : null;
        if (next is not null && (string.IsNullOrWhiteSpace(next) || next == after || data.GetArrayLength() == 0))
            throw new ClientFailure("The gateway returned an invalid versions cursor.");
        var versions = data.EnumerateArray().Select(item => new CentralSkillVersion(Text(item, "version"), Text(item, "description"))).ToArray();
        if (versions.Any(item => !ValidSkillVersion(item.Version))) throw new ClientFailure("The gateway returned an invalid skill version.");
        return new(versions.DistinctBy(item => item.Version).ToArray(), next);
    }

    public async Task<SkillDraft> ReadSkillManifestAsync(string id, string? version, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        using var archive = new MemoryStream();
        await DownloadSkillArchiveAsync(id, version, archive, token);
        var result = await Task.Run(() => SkillImport.ReadAsync(archive, "skill.zip", LocalSkills.BundleLimit, token), token);
        if (result.Drafts is not [var skill]) throw new ClientFailure("Expected one skill in the provider ZIP.");
        return skill;
    }

    public async Task<JsonObject> EmbedAgentSkillAsync(string id, string? version, string? latestVersion, CancellationToken token)
    {
        var concrete = version;
        if (concrete == OpenAIShellSkills.Latest)
            concrete = latestVersion is { Length: > 0 } && latestVersion != OpenAIShellSkills.Latest ? latestVersion
                : (await ListSkillVersionsAsync(id, null, token)).Versions.FirstOrDefault()?.Version;
        var draft = await ReadSkillManifestAsync(id, concrete, token);
        return await Task.Run(() => OpenAIShellSkills.InlineAgentAsync(draft, new(id, version), token), token);
    }

    private async Task DownloadSkillArchiveAsync(string id, string? version, MemoryStream archive, CancellationToken token)
    {
        var (path, provider) = SkillPath(id);
        if (version is not null)
        {
            if (!ValidSkillVersion(version)) throw new ClientFailure("Invalid skill version.");
            path += "/versions/" + Uri.EscapeDataString(version);
        }
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(root, path + "/content"));
        request.Headers.Accept.ParseAdd("application/zip");
        using var response = await SendAsync(request, new(ApiOperation.Skill, Provider: provider), token);
        if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "application/zip", StringComparison.OrdinalIgnoreCase)
            || response.Content.Headers.ContentLength is <= 0 or > LocalSkills.BundleLimit)
            throw new ClientFailure("The gateway did not return a supported skill ZIP.");
        using var stream = await response.Content.ReadAsStreamAsync(token);
        var buffer = new byte[64 * 1024];
        int count;
        while ((count = await stream.ReadAsync(buffer.AsMemory(), token)) > 0)
        {
            if (archive.Length + count > LocalSkills.BundleLimit) throw new ClientFailure("The skill ZIP exceeds 16 MiB.");
            archive.Write(buffer, 0, count);
        }
        archive.Position = 0;
    }

    private static (string Path, string Provider) SkillPath(string id)
    {
        if (!OpenAIShellSkills.TryCentralId(id, out var provider, out var skill)) throw new ClientFailure("Invalid skill ID.");
        return ($"v1/skills/{provider}/{Uri.EscapeDataString(skill)}", provider);
    }

    private static bool ValidSkillVersion(string version) => version.Length <= 512 && !string.IsNullOrWhiteSpace(version)
        && version is not ("." or "..") && !version.Any(c => char.IsControl(c) || c is '/' or '\\');
}

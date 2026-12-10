using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Streaik.Client;

internal static class SkillImportChecks
{
    internal static async Task RunAsync(CancellationToken token)
    {
        const string manifest = """
            ---
            name: release-notes
            description: >-
              Draft release notes.
              Use changes from the current sprint.
            license: MIT
            compatibility: Requires access to the sprint backlog
            allowed-tools: Read Search
            metadata:
              version: "2"
              label: "Ship 🚀"
            ---
            # Write the notes
            Include a summary and next steps.
            """;
        using var markdown = new MemoryStream(Utf8("\uFEFF" + manifest.ReplaceLineEndings("\r\n")));
        var standalone = (await SkillImport.ReadAsync(markdown, "SKILL.MD", LocalSkills.BundleLimit, token)).Drafts.Single();
        Require(standalone.Name == "release-notes" && standalone.Description == "Draft release notes. Use changes from the current sprint."
            && standalone.License == "MIT" && standalone.Compatibility.StartsWith("Requires access") && standalone.AllowedTools == "Read Search"
            && standalone.Metadata?["version"] == "2" && standalone.Instructions.StartsWith("# Write the notes"), "Standalone manifest fields were lost.");

        var asset = new byte[] { 0, 255, 15 };
        var first = Utf8(manifest);
        var second = Manifest("weekly-digest");
        using var archive = Archive(("release-notes/", []), ("release-notes/SKILL.md", first), ("release-notes/assets/template.bin", asset),
            ("weekly-digest/SKILL.md", second), ("weekly-digest/references/tips.md", Utf8("Tips")));
        var batch = await SkillImport.ReadAsync(archive, "skills.zip", LocalSkills.BundleLimit, token);
        Require(batch.Drafts.Select(d => d.Name).SequenceEqual(["release-notes", "weekly-digest"])
            && batch.Drafts[0].Files.Single() is { Path: "assets/template.bin" } file && file.Data.SequenceEqual(asset)
            && batch.Drafts[1].Files.Single().Path == "references/tips.md", "Multi-skill import mixed or dropped resources.");
        using var flat = Archive(("SKILL.md", first), ("scripts/format.txt", asset));
        Require((await SkillImport.ReadAsync(flat, "flat.zip", LocalSkills.BundleLimit, token)).Drafts.Single().Files.Single().Data.SequenceEqual(asset),
            "A ZIP with a root manifest was not read as one skill.");
        using var rebuilt = new MemoryStream(Utf8(LocalSkills.Manifest(batch.Drafts[0])));
        Require((await SkillImport.ReadAsync(rebuilt, "SKILL.md", LocalSkills.BundleLimit, token)).Drafts.Single().Metadata?["label"] == "Ship 🚀",
            "The reconstructed manifest must round-trip Unicode metadata.");

        foreach (var invalid in new[]
        {
            "Just Markdown", "---\nname: Bad--Name\ndescription: Detail\n---", "---\nname: ' padded '\ndescription: Detail\n---",
            "---\nname: sample\ndescription: true\n---", "---\nname: sample\ndescription: Detail\ncompatibility: ''\n---",
            "---\nname: sample\ndescription: Detail\nmetadata: {version: 1}\n---", "---\nname: sample\nname: duplicate\ndescription: Detail\n---",
            "---\nname: sample\ndescription: Detail\nmetadata: {label: one, label: two}\n---", "---\nname: sample\ndescription: Detail\nmetadata: []\n---",
            "---\nname: sample\ndescription: '" + new string('x', 1025) + "'\n---"
        })
        {
            using var bad = new MemoryStream(Utf8(invalid));
            await RejectAsync(() => SkillImport.ReadAsync(bad, "SKILL.md", LocalSkills.BundleLimit, token));
        }
        using var invalidUtf8 = new MemoryStream([0xff, 0xfe]);
        await RejectAsync(() => SkillImport.ReadAsync(invalidUtf8, "SKILL.md", LocalSkills.BundleLimit, token));

        await RejectArchiveAsync(("wrong-name/SKILL.md", first));
        await RejectArchiveAsync(("release-notes/skill.md", first));
        await RejectArchiveAsync(("release-notes/assets/../../outside.txt", asset), ("release-notes/SKILL.md", first));
        await RejectArchiveAsync(("release-notes/SKILL.md", first), ("release-notes/asset", asset), ("release-notes/ASSET", asset));
        await RejectArchiveAsync(("release-notes/SKILL.md", first), ("release-notes/asset", asset), ("release-notes/asset/out", asset));
        await RejectArchiveAsync(("release-notes/SKILL.md", first), ("weekly-digest/SKILL.md", Utf8("Not a skill")));
        await RejectArchiveAsync(("release-notes/SKILL.md", first), ("unowned.txt", asset));
        await RejectArchiveAsync(("SKILL.md", second), ("release-notes/SKILL.md", first));
        await RejectArchiveAsync([("SKILL.md", first), .. Enumerable.Range(0, 512).Select(i => ($"assets/{i}.txt", Array.Empty<byte>()))]);
        using var linked = new MemoryStream();
        using (var zip = new ZipArchive(linked, ZipArchiveMode.Create, leaveOpen: true))
        {
            AddEntry(zip, "SKILL.md", first);
            zip.CreateEntry("references/link").ExternalAttributes = 0xa000 << 16;
        }
        linked.Position = 0;
        await RejectAsync(() => SkillImport.ReadAsync(linked, "bad.zip", LocalSkills.BundleLimit, token));
        flat.Position = 0;
        await RejectAsync(() => SkillImport.ReadAsync(flat, "flat.zip", first.Length, token));

        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var state = new LocalState(directory.FullName);
            state.ChangeSkills("signed-in", current => LocalSkills.Import(current, batch.Drafts));
            var saved = state.ReadSkills("signed-in");
            Require(saved.Count == 2 && saved.All(item => item.DefaultVersion == 1 && item.Versions.Length == 1)
                && saved[0].Current.Draft.Metadata?["version"] == "2" && state.ReadSkills("other").Count == 0,
                "Imported skills did not persist as local, profile-scoped version 1 skills.");
            var library = Directory.GetFiles(directory.FullName, "*.json", SearchOption.AllDirectories).Single();
            var original = File.ReadAllBytes(library);
            var newSkill = standalone with { Name = "new-skill" };
            await RejectAsync(() => Task.Run(() => state.ChangeSkills("signed-in", current => LocalSkills.Import(current, [newSkill, standalone])), token));
            Require(File.ReadAllBytes(library).SequenceEqual(original), "A duplicate name changed the persisted library before the entire import was validated.");
            await RejectAsync(() => Task.Run(() => state.ChangeSkills("signed-in", current => LocalSkills.Import(current, [newSkill, newSkill])), token));
            Require(File.ReadAllBytes(library).SequenceEqual(original), "A duplicate within the batch caused a partial import.");
        }
        finally { directory.Delete(recursive: true); }

        using var hosted = Archive(("release-notes/SKILL.md", first), ("release-notes/assets/template.bin", asset));
        await CheckCentralAsync(hosted.ToArray(), token);

        async Task RejectArchiveAsync(params (string Path, byte[] Data)[] entries)
        {
            using var bad = Archive(entries);
            await RejectAsync(() => SkillImport.ReadAsync(bad, "bad.zip", LocalSkills.BundleLimit, token));
        }
    }

    private static async Task CheckCentralAsync(byte[] zip, CancellationToken token)
    {
        const string rootPath = "/v1/skills/openai/skill_123";
        var requests = new List<string>();
        using var http = new HttpClient(new FakeHandler((request, _) =>
        {
            Require(request.Method == HttpMethod.Get, "Central skill details must be read-only.");
            var path = request.RequestUri!.PathAndQuery;
            requests.Add(path);
            var content = path switch
            {
                rootPath + "/versions?limit=50" => new StringContent("""{"data":[{"version":"2","description":"Revised"}],"has_more":true,"last_id":"page/2"}"""),
                rootPath + "/versions?limit=50&after=page%2F2" => new StringContent("""{"data":[{"version":"1"}],"has_more":false}"""),
                rootPath + "/versions?limit=50&after=repeat" => new StringContent("""{"data":[{"version":"2"}],"has_more":true,"last_id":"repeat"}"""),
                rootPath + "/versions/2/content" or rootPath + "/content" => ZipResponse(request),
                _ => throw new InvalidOperationException($"Unexpected skill request: {path}")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }));
        var api = new StreaikApi(http, new Uri("https://gateway.example/"), (_, access, _) =>
        {
            Require(access is { Operation: ApiOperation.Skill, Provider: "openai" }, "Central skill detail calls must select the provider's credentials.");
            return ValueTask.CompletedTask;
        });
        var page = await api.ListSkillVersionsAsync("openai/skill_123", null, token);
        Require(page.NextCursor == "page/2" && page.Versions.Single() == new CentralSkillVersion("2", "Revised"), "The version page lost version metadata or pagination.");
        var more = await api.ListSkillVersionsAsync("openai/skill_123", page.NextCursor, token);
        Require(more.NextCursor is null && more.Versions.Single().Version == "1", "Version pagination did not reach the final page.");
        await RejectAsync(() => api.ListSkillVersionsAsync("openai/skill_123", "repeat", token));
        var versioned = await api.ReadSkillManifestAsync("openai/skill_123", "2", token);
        var defaultSkill = await api.ReadSkillManifestAsync("openai/skill_123", null, token);
        Require(versioned.Files.Length == 1 && defaultSkill.Name == "release-notes", "Version/default skill ZIPs were not read.");
        await RejectAsync(() => api.ReadSkillManifestAsync("openai/skill_123", "../content", token));
        Require(requests.Count == 5, "An invalid skill version reached the gateway.");

        var plugin = AgentPluginPackage.Load(new(Guid.NewGuid(),
            [AgentPluginPackage.WriteManifest(new("release-plugin")), .. AgentPluginPackage.SkillFiles(defaultSkill)], []));
        using var pluginZip = new MemoryStream();
        await plugin.ExportZipAsync(pluginZip, token);
        pluginZip.Position = 0;
        var reimported = await AgentPluginPackage.ImportZipAsync(pluginZip, token);
        var resource = defaultSkill.Files.Single();
        var skillFile = reimported.Data.Files.Single(file => file.Path == "skills/release-notes/SKILL.md");
        using var skillMarkdown = new MemoryStream(skillFile.Data!);
        var reimportedSkill = (await SkillImport.ReadAsync(skillMarkdown, "SKILL.md", LocalSkills.BundleLimit, token)).Drafts.Single();
        Require(reimported.Skills.SequenceEqual(["release-notes"]) && reimported.Manifest.Extensions is null
            && reimportedSkill.Instructions == defaultSkill.Instructions && reimportedSkill.Metadata?["label"] == "Ship 🚀"
            && reimported.Data.Files.Single(file => file.Path == $"skills/release-notes/{resource.Path}").Data!.SequenceEqual(resource.Data),
            "A plugin must carry the downloaded skill manifest and resource bytes without a gateway reference.");

        const string id = "openai/skill_123";
        var embedded = await api.EmbedAgentSkillAsync(id, OpenAIShellSkills.Latest, null, token);
        Require(requests.Skip(5).SequenceEqual([rootPath + "/versions?limit=50", rootPath + "/versions/2/content"]),
            "Embedding the latest skill must fetch a concrete version.");
        Require(await OpenAIShellSkills.EmbeddedAgentOriginAsync(embedded, token) == new AgentSkillOrigin(id, OpenAIShellSkills.Latest),
            "The portable attachment must retain its linked skill ID and logical version after embedding.");
        Require(embedded["skill_id"] is null && embedded["version"] is null,
            "Skill provenance must not change the portable agent tool schema.");
        var defaultAttachment = await api.EmbedAgentSkillAsync(id, null, null, token);
        Require(requests[^1] == rootPath + "/content"
            && await OpenAIShellSkills.EmbeddedAgentOriginAsync(defaultAttachment, token) == new AgentSkillOrigin(id, null),
            "Embedding the default skill must leave its version unset.");
        defaultAttachment["source"]!["data"] = "not base64";
        Require(await OpenAIShellSkills.EmbeddedAgentOriginAsync(defaultAttachment, token) is null,
            "Unreadable embedded attachments must be handled as legacy rows.");

        ByteArrayContent ZipResponse(HttpRequestMessage request)
        {
            Require(request.Headers.Accept.Any(value => value.MediaType == "application/zip"), "The client did not request a ZIP preview.");
            var content = new ByteArrayContent(zip);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
            return content;
        }
    }

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);
    private static byte[] Manifest(string name) => Utf8($"---\nname: {name}\ndescription: Example skill\n---\n# Instructions\n");

    private static MemoryStream Archive(params (string Path, byte[] Data)[] entries)
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (path, data) in entries) AddEntry(zip, path, data);
        stream.Position = 0;
        return stream;
    }

    private static void AddEntry(ZipArchive zip, string path, byte[] data)
    {
        using var entry = zip.CreateEntry(path).Open();
        entry.Write(data);
    }

    private static async Task RejectAsync(Func<Task> action)
    {
        try { await action(); }
        catch (ClientFailure) { return; }
        throw new InvalidOperationException("Invalid skill input was accepted.");
    }

    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}

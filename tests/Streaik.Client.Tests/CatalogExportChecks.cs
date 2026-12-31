using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Streaik.Client;

internal static class CatalogExportChecks
{
    public static async Task RunAsync(CancellationToken token)
    {
        var csv = Encoding.UTF8.GetString(CatalogExport.Csv([
            JsonSerializer.SerializeToElement(new { id = "A,\"B\"\nC", max_tokens = 0, apiKey = "secret" }),
            JsonSerializer.SerializeToElement(new { id = "second", pricing = new { input = 0.1 }, enabled = false })]));
        Check(csv == "id,max_tokens,pricing,enabled\r\n\"A,\"\"B\"\"\nC\",0,,\r\nsecond,,\"{\"\"input\"\":0.1}\",false\r\n");
        var providers = Encoding.UTF8.GetString(CatalogExport.ProvidersCsv());
        Check(providers.StartsWith("id,name,", StringComparison.Ordinal) && providers.Contains("apiBaseUrl") && !providers.Contains("SourceManifestSha256"));

        var definition = new AppAgentDefinition("A/B", "Demo", "Original") { Model = new("demo/chat") };
        var library = new AppAgentLibrary(new() { ["local"] = definition with { Name = "a:b" } }, new() {
            ["sample"] = definition with { Instructions = "Override", Extra = new() {
                ["headers"] = JsonSerializer.SerializeToElement(new { Authorization = "secret", Region = "ok" }) } } });
        var local = library.Apply(new([new("sample", definition)], [])).Defaults;
        using var agents = new MemoryStream();
        await CatalogExport.AgentsAsync(agents, local, token);
        using var archive = new ZipArchive(agents, ZipArchiveMode.Read);
        Check(archive.Entries.Count == 2 && archive.GetEntry("a_b-2.json") is not null);
        var bytes = await Read(archive.GetEntry("A_B.json")!);
        Check(!Encoding.UTF8.GetString(bytes).Contains("secret"));
        var imported = await AppAgentImport.ReadAsync(new MemoryStream(bytes), bytes.Length, token);
        Check(imported.Definition.Instructions == "Override" && imported.Definition.Extra!["headers"].GetProperty("Region").GetString() == "ok");

        byte[] binary = [0, 255, 13, 10];
        var draft = new SkillDraft("digest", "Demo", "Use the guide.", "MIT", "", "", [new("assets/file.bin", binary)]);
        var skill = new LocalSkill(Guid.NewGuid(), 1, [new(1, default, draft), new(2, default, draft with { Instructions = "later" })]);
        using var skills = new MemoryStream();
        await CatalogExport.SkillsAsync(skills, [skill], token);
        skills.Position = 0;
        var restored = (await SkillImport.ReadAsync(skills, "skills.zip", LocalSkills.BundleLimit, token)).Drafts.Single();
        Check(restored.Instructions == draft.Instructions && restored.Files.Single().Data.SequenceEqual(binary));

        var plugin = AgentPluginPackage.Load(new(Guid.NewGuid(), [AgentPluginPackage.WriteManifest(new("digest.tools")),
            .. AgentPluginPackage.SkillFiles(draft), new("org.example/file.bin", binary), new("hooks.json", "{}"u8.ToArray()),
            AgentPluginPackage.WriteMcp(new Dictionary<string, JsonElement> { ["demo"] = JsonSerializer.SerializeToElement(new {
                type = "stdio", command = "demo", env = new { API_KEY = "secret", REGION = "ok" } }) })], []));
        using var plugins = new MemoryStream();
        await CatalogExport.PluginsAsync(plugins, [plugin], token);
        using var packages = new ZipArchive(plugins, ZipArchiveMode.Read);
        var files = new List<AgentPluginFile>();
        foreach (var entry in packages.Entries)
        {
            Check(entry.FullName.StartsWith("digest.tools/", StringComparison.Ordinal));
            files.Add(new(entry.FullName["digest.tools/".Length..], await Read(entry)));
        }
        var reloaded = AgentPluginPackage.Load(new(Guid.NewGuid(), files.ToArray(), []));
        Check(reloaded.Skills.Single() == "digest" && files.Single(file => file.Path == "org.example/file.bin").Data!.SequenceEqual(binary));
        var config = reloaded.Servers.Single().Configuration.GetRawText();
        Check(config.Contains("REGION") && !config.Contains("secret"));

        static void Check(bool ok) { if (!ok) throw new Exception("Catalog export check failed."); }
        async Task<byte[]> Read(ZipArchiveEntry entry)
        {
            using var stream = entry.Open();
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, token);
            return buffer.ToArray();
        }
    }
}

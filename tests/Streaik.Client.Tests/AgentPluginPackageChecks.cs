using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Client;

internal static class AgentPluginPackageChecks
{
    private const string Manifest = """
        {"$schema":"https://agent-plugins.org/schemas/1.0.0/plugin.schema.json","name":"weekly.digest","version":"dev",
         "author":{"name":"Example","email":"not an address","url":"not a URL"},"homepage":"offline notes",
         "license":"local terms","keywords":["reports"],"extensions":{"net.example.client":17},"other":true}
        """;
    private const string Mcp = """
        {"$schema":"https://agent-plugins.org/schemas/1.0.0/mcp.schema.json","mcpServers":{
          "local":{"type":"stdio","command":"./bin/fixture.exe","args":["${PLUGIN_DATA}/fixture","../opaque"],"cwd":"${PLUGIN_ROOT}"},
          "remote":{"type":"streamable-http","url":"https://mcp.example.test/api","headers":{"X-Example":"${PLUGIN_ROOT}"}},
          "legacy":{"type":"sse","url":"http://[::1]:4000/sse"},
          "bad-url":{"type":"streamable-http","url":"http://mcp.example.test/api"},
          "bad-header":{"type":"sse","url":"https://mcp.example.test/sse","headers":{"X-Test":"ok","x-test":"duplicate"}},
          "bad-command":{"type":"stdio","command":"demo --flag"},
          "bad-cwd":{"type":"stdio","command":"demo","cwd":"${PLUGIN_DATA}/../sibling"},
          "bad-env":{"type":"stdio","command":"demo","env":{"plugin_data":"reserved"}},
          "bad-variant":{"type":"stdio","command":"demo","url":"https://mcp.example.test"}}}
        """;
    private const string Skill = "---\nname: report\ndescription: Summarize reports\n---\n\nUse the included reference.\n";

    public static async Task RunAsync(CancellationToken token)
    {
        await CheckVersionedPackagesAsync(token);
        AgentPluginFile[] contents = [FileOf("plugin.json", Manifest), FileOf("mcp.json", Mcp), FileOf("skills/report/SKILL.md", Skill),
            FileOf("skills/report/references/guide.txt", "guide"), FileOf("skills/bad/SKILL.md", Skill),
            FileOf("skills/area/deeper/SKILL.md", Skill), FileOf("net.example.client/example.json", "{}"), FileOf("bin/fixture.exe", "inert fixture")];
        var package = Load(contents);
        Check(package.Manifest.Name == "weekly.digest" && package.Manifest.Version == "dev" && package.Manifest.Author?.Email == "not an address"
            && package.Manifest.Extensions?.GetProperty("net.example.client").GetInt32() == 17 && package.Matches("REPORTS")
            && !package.Matches("missing"), "Valid metadata or unimplemented extensions were not retained.");
        Check(package.Skills.SequenceEqual(["report"]) && package.Servers.Select(server => server.Name).SequenceEqual(["local", "remote", "legacy"]),
            "Discovery must use fixed locations, skip individual invalid components, and preserve all portable transports.");
        Check(package.Diagnostics.Count == 8 && package.Diagnostics.Any(issue => issue.Contains("ignored unknown field other")),
            "Non-fatal schema and component errors must be reported.");
        Check(package.Servers[0].Configuration.GetProperty("args")[0].GetString() == "${PLUGIN_DATA}/fixture"
            && package.Servers[1].Configuration.GetProperty("headers").GetProperty("X-Example").GetString() == "${PLUGIN_ROOT}",
            "The package library must not expand runtime configuration.");

        foreach (var name in new[] { "a", "a.-2", "weekly.digest", new string('b', 64) }) Check(AgentPluginPackage.IsName(name), "Valid name rejected.");
        foreach (var name in new[] { "", "A", "a--b", "a..b", "-a", "a.", "a\n", "ab_c", new string('b', 65) })
            Check(!AgentPluginPackage.IsName(name), "Invalid name accepted.");
        Fail(() => Load(FileOf("PLUGIN.JSON", Manifest)));
        Fail(() => Load(FileOf("nested/plugin.json", Manifest)));
        Fail(() => Load(FileOf("plugin.json", Manifest.Replace("1.0.0", "2.0.0"))));
        Fail(() => Load(FileOf("plugin.json", Manifest.Replace("\"name\":\"weekly.digest\"", "\"name\":17"))));
        Fail(() => Load(FileOf("plugin.json", Manifest.Replace("\"version\":\"dev\"", "\"version\":\"\\ud800\""))));
        Fail(() => Load(FileOf("plugin.json", Manifest.Replace("\"name\":\"Example\"", "\"unknown\":\"Example\""))));
        Check(Load(FileOf("plugin.json", Manifest.Replace("{\"net.example.client\":17}", "[]"))).Diagnostics.Count == 2,
            "Non-object extension data should be ignored without rejecting the manifest.");
        Check(Load(contents.Select(file => file.Path == "mcp.json" ? FileOf("mcp.json", Mcp.Replace("1.0.0", "2.0.0")) : file).ToArray()) is
            { Skills.Count: 1, Servers.Count: 0 }, "An incompatible MCP schema should not disable skills.");
        Check(Load(FileOf("plugin.json", Manifest), new("mcp.json", null), FileOf("skills", "not a folder")).Diagnostics.Count == 3,
            "Wrong-kind fixed component locations must be reported independently.");
        Check(Load(AgentPluginPackage.WriteManifest(new("empty"))).Diagnostics.Count == 0, "Missing optional locations are not errors.");

        foreach (var path in new[] { "../outside.txt", "refs/../../outside.txt", "refs\\outside.txt", "refs/NUL.txt", "refs/guide.txt:stream", "/guide.txt" })
            Fail(() => Load(FileOf("plugin.json", Manifest), FileOf(path, "blocked")));
        Fail(() => Load(FileOf("plugin.json", Manifest), FileOf("Docs/readme.txt", "fixture"), FileOf("docs/another.txt", "fixture")));
        Fail(() => Load(FileOf("plugin.json", Manifest), FileOf("docs", "fixture"), FileOf("docs/readme.txt", "fixture")));

        using var zip = new MemoryStream();
        await package.ExportZipAsync(zip, token);
        zip.Position = 0;
        var roundTrip = await AgentPluginPackage.ImportZipAsync(zip, token);
        Check(roundTrip.Data.Id != package.Data.Id && roundTrip.Data.Files.Length == contents.Length
            && roundTrip.Data.Files.All(file => contents.Single(original => original.Path == file.Path).Data!.SequenceEqual(file.Data!)),
            "ZIP round trip modified inert package files.");
        await CheckAgentAttachmentAsync(package, token);
        using var wrapped = MakeZip(("package/plugin.json", Manifest, 0), ("package/docs/", "", 0));
        Check((await AgentPluginPackage.ImportZipAsync(wrapped, token)).Data.Files.Any(file => file is { Path: "docs", Data: null }),
            "A single wrapping directory or empty directory marker was lost.");
        const int linked = unchecked((int)0xa0000000);
        using var linkedZip = MakeZip(("plugin.json", Manifest, 0), ("mcp.json", Mcp, 0), ("bin/fixture.exe", "outside", linked));
        var linkedResult = await AgentPluginPackage.ImportZipAsync(linkedZip, token);
        Check(linkedResult.Data.DeniedPaths.SequenceEqual(["bin/fixture.exe"]) && linkedResult.Servers.All(server => server.Name != "local")
            && linkedResult.Servers.Count == 2, "A link and the MCP entry that references it must be skipped without losing other config.");
        using var linkedManifest = MakeZip(("plugin.json", "outside", linked));
        await FailAsync(() => AgentPluginPackage.ImportZipAsync(linkedManifest, token));
        using var duplicateZip = MakeZip(("plugin.json", Manifest, 0), ("plugin.json", Manifest, 0));
        await FailAsync(() => AgentPluginPackage.ImportZipAsync(duplicateZip, token));
        using var badZip = new MemoryStream("not a ZIP"u8.ToArray());
        await FailAsync(() => AgentPluginPackage.ImportZipAsync(badZip, token));

        var scratch = Path.Combine(Path.GetTempPath(), "streaik-plugin-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var folder = Path.Combine(scratch, "folder");
            Directory.CreateDirectory(folder);
            foreach (var file in contents)
            {
                var target = Path.Combine(folder, file.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await File.WriteAllBytesAsync(target, file.Data!, token);
            }
            var fromFolder = await AgentPluginPackage.ImportFolderAsync(folder, token);
            Check(fromFolder.Skills.Count == 1 && fromFolder.Servers.Count == 3
                && fromFolder.Data.Files.Count(file => file.Data is not null) == contents.Length, "Folder import failed to preserve package components.");

            var outside = Path.Combine(scratch, "unrelated");
            Directory.CreateDirectory(outside);
            await File.WriteAllTextAsync(Path.Combine(outside, "marker.txt"), "outside", token);
            var link = Path.Combine(folder, "linked");
            try { Directory.CreateSymbolicLink(link, outside); }
            catch (Exception issue) when (OperatingSystem.IsWindows() && issue is IOException or UnauthorizedAccessException)
            { /* Link creation needs Developer Mode or elevation on Windows. */ }
            if (Directory.Exists(link))
            {
                var safe = await AgentPluginPackage.ImportFolderAsync(folder, token);
                Check(safe.Data.DeniedPaths.Contains("linked") && safe.Data.Files.All(file => !file.Path.Contains("marker.txt")),
                    "Folder import followed an outside link.");
                Directory.Delete(link);
            }

            var stateDirectory = Path.Combine(scratch, "state");
            var state = new LocalState(stateDirectory);
            state.ChangeAgentPlugins("profile-a", _ => [fromFolder]);
            var reloaded = new LocalState(stateDirectory).ReadAgentPlugins("profile-a").Single();
            Check(reloaded.Data.Id == fromFolder.Data.Id && reloaded.Servers.Count == 3
                && state.ReadAgentPlugins("profile-b").Length == 0, "Library persistence or profile separation failed.");
            Fail(() => state.ChangeAgentPlugins("profile-a", items => [.. items, roundTrip]));
            var replacement = AgentPluginPackage.WriteManifest(reloaded.Manifest with { Description = "Changed" });
            var changed = AgentPluginPackage.Load(reloaded.Data with { Files = [replacement, .. reloaded.Data.Files.Where(file => file.Path != "plugin.json")] });
            state.ChangeAgentPlugins("profile-a", _ => [changed]);
            Check(state.ReadAgentPlugins("profile-a").Single() is { Manifest.Description: "Changed", Skills.Count: 1, Servers.Count: 3 },
                "Editing metadata dropped package components.");
            state.ChangeAgentPlugins("profile-a", _ => []);
            Check(state.ReadAgentPlugins("profile-a").Length == 0, "Package deletion was not persisted.");
            var store = Directory.GetFiles(Path.Combine(stateDirectory, "agent-plugins")).Single();
            await File.WriteAllTextAsync(store, "invalid library", token);
            Fail(() => state.ChangeAgentPlugins("profile-a", _ => [changed]));
            Check(await File.ReadAllTextAsync(store, token) == "invalid library", "An unreadable library was overwritten.");
        }
        finally { if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true); }

        using var loopbacks = JsonDocument.Parse("""{"type":"streamable-http","url":"http://127.4.3.2:8001"}""");
        Check(AgentPluginPackage.ValidateServer(loopbacks.RootElement) == "streamable-http", "The full IPv4 loopback block is permitted.");
        foreach (var endpoint in new[] { "https://user@example.test", "https://example.test/#", "http://localhost.", "https://@example.test" })
        {
            var config = JsonSerializer.SerializeToElement(new { type = "streamable-http", url = endpoint });
            Fail(() => AgentPluginPackage.ValidateServer(config));
        }
    }

    private static async Task CheckVersionedPackagesAsync(CancellationToken token)
    {
        const string schema = "https://agent-plugins.org/schemas/1.1.0/plugin.schema.json";
        var metadata = new AgentPluginManifest("portable", "not-semver", DisplayName: "Library Tools", PrivacyPolicyUrl: "offline",
            TermsOfServiceUrl: "https://example.test/terms", Extensions: JsonSerializer.SerializeToElement(
                new Dictionary<string, object> { ["org.example"] = new { opaque = new object[] { 1, false } } }));
        var root = AgentPluginPackage.WriteManifest(metadata);
        const string hooks = """
            {"$schema":"https://agent-plugins.org/schemas/1.1.0/hooks.schema.json","hooks":{
              "SessionStart":[{"command":"./hooks/start","args":["${PLUGIN_ROOT}","../opaque"],"extensions":{"org.example":{"flag":true}}},
                {"command":"never","extensions":{"org.example":false}}],"Unknown":[]}}
            """;
        var servers = new Dictionary<string, JsonElement>();
        foreach (var transport in new[] { "stdio", "sse", "streamable-http" })
            servers.Add(transport, JsonSerializer.SerializeToElement(new Dictionary<string, object> {
                ["type"] = transport, [transport == "stdio" ? "command" : "url"] = transport == "stdio" ? "demo" : "https://example.test/mcp",
                ["extensions"] = metadata.Extensions!.Value }));
        servers.Add("invalid", JsonSerializer.SerializeToElement(new { type = "stdio", command = "demo", extensions = new[] { 1 } }));
        var mcp = AgentPluginPackage.WriteMcp(servers);
        Check(Encoding.UTF8.GetString(mcp.Data!).Contains("/schemas/1.1.0/mcp.schema.json"), "New MCP configuration must target 1.1.");
        var package = Load(root, mcp, FileOf("skills/report/SKILL.md", Skill), FileOf("hooks.json", hooks),
            FileOf("hooks/start", "inert"), FileOf("org.example/file", "other"), FileOf("assets/icon.png", "bad image"));
        Check(package.Manifest.Schema == schema && package.Manifest.Title == "Library Tools" && package.Matches("library") && package.Matches("portable")
            && package.Manifest.PrivacyPolicyUrl == "offline" && package.Manifest.TermsOfServiceUrl == metadata.TermsOfServiceUrl
            && package.Manifest.Version == "not-semver" && package.Diagnostics.Count == 3 && package.Skills.Count == 1 && package.Servers.Count == 3
            && package.Servers.All(server => JsonElement.DeepEquals(server.Configuration.GetProperty("extensions"), metadata.Extensions!.Value)),
            "1.1 metadata, extension envelopes or isolated component errors were lost.");
        Check((metadata with { DisplayName = "  " }).Title == "portable", "Blank display names must use the portable name.");
        foreach (var field in new[] { "displayName", "privacyPolicyUrl", "termsOfServiceUrl", "extensions" })
        {
            var invalid = JsonNode.Parse(root.Data!)!.AsObject();
            invalid[field] = 123;
            Fail(() => Load(FileOf("plugin.json", invalid.ToJsonString())));
        }
        Fail(() => Load(FileOf("plugin.json", Manifest.Replace("1.0.0", "1.1.0"))));
        var mixed = Load(root, FileOf("mcp.json", Mcp), FileOf("hooks.json", hooks.Replace("1.1.0", "1.0.0")), FileOf("skills/report/SKILL.md", Skill));
        Check(mixed is { Servers.Count: 0, Skills.Count: 1, Diagnostics.Count: 2 }, "Mixed schema versions must not disable skills.");
        var old = Load(FileOf("plugin.json", Manifest), FileOf("mcp.json", Mcp), FileOf("assets/icon.png", "opaque"));
        var edited = Load(AgentPluginPackage.WriteManifest(old.Manifest with { License = "MIT" }),
            AgentPluginPackage.WriteMcp(old.Servers.ToDictionary(server => server.Name, server => server.Configuration), old.Manifest.Schema));
        Check(old.IconPng is null && edited.Manifest.Schema == "https://agent-plugins.org/schemas/1.0.0/plugin.schema.json"
            && edited.Manifest.Version == "dev" && edited.Servers.Count == 3, "Editing must not migrate a 1.0 plugin.");
        foreach (var path in new[] { "assets/Icon.png", "assets/icon.PNG", "assets/icons/icon.png", "assets/icon.png.backup" })
            Check(Load(root, FileOf(path, "other")).IconPng is null, "Noncanonical icon path was selected.");
        using var linked = MakeZip(("plugin.json", Encoding.UTF8.GetString(root.Data!), 0), ("skills/report/SKILL.md", Skill, 0),
            ("assets/icon.png", "outside", unchecked((int)0xa0000000)));
        Check(await AgentPluginPackage.ImportZipAsync(linked, token) is { IconPng: null, Skills.Count: 1 },
            "Linked artwork must not be read or break skill loading.");
        var files = package.Data.Files.Where(file => file.Path != AgentPluginPackage.IconPath).ToArray();
        var replacement = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        var updated = Load([.. files, new(AgentPluginPackage.IconPath, replacement)]);
        Check(Load(files).IconPng is null && package.IconPng is not null, "Icon removal must leave the original package untouched.");
        using var zip = new MemoryStream();
        await updated.ExportZipAsync(zip, token);
        zip.Position = 0;
        var restored = await AgentPluginPackage.ImportZipAsync(zip, token);
        Check(restored.IconPng!.SequenceEqual(replacement) && restored.Manifest.Schema == schema && restored.Servers.Count == 3
            && files.All(file => restored.Data.Files.Single(entry => entry.Path == file.Path).Data!.SequenceEqual(file.Data!)),
            "Icon, hooks, extensions and configuration must survive a ZIP round trip unchanged.");
    }

    private static async Task CheckAgentAttachmentAsync(AgentPluginPackage package, CancellationToken token)
    {
        var archive = await AgentPluginArchives.PackAsync(package, token);
        var restored = await AgentPluginArchives.UnpackAsync(archive, token);
        Check(restored.Manifest.Name == package.Manifest.Name &&
            AgentPluginArchives.PackagedSkills(restored).Single() is { Key: "plugin:weekly.digest/report", Value.Files.Length: 1 },
            "An agent plugin snapshot must carry its skill and resources without the installed library.");
        var agent = new AppAgentDefinition("Fixture", "Agent fixture", "Summarize.")
        {
            Extra = new() { ["tools"] = JsonSerializer.SerializeToElement(new JsonArray(
                new JsonObject { ["type"] = "plugins", ["plugins"] = new JsonArray(archive.DeepClone()) },
                new JsonObject { ["type"] = "plugins", ["execution"] = "server", ["plugins"] = new JsonArray(archive.DeepClone()) },
                new JsonObject { ["type"] = "plugins", ["allowed_callers"] = new JsonArray(JsonValue.Create("programmatic")), ["plugins"] = new JsonArray(archive.DeepClone()) })) }
        };
        var hosted = AgentPluginArchives.ForChat(agent, ChatTarget.Gateway, hosted: true);
        Check(hosted.Count == 1 && AgentPluginArchives.ForChat(agent, ChatTarget.Gateway, hosted: false).Count == 1 &&
            AgentPluginArchives.ForChat(agent, ChatTarget.Direct, hosted: false).Count == 2 &&
            AgentPluginArchives.ForChat(agent, ChatTarget.Agents, hosted: true).Count == 0,
            "Plugin execution or caller selection did not match the route.");
        var client = (await ClientChatPlugin.ReadAsync(agent, ChatTarget.Gateway, token)).Single();
        var direct = (await ClientChatPlugin.ReadAsync(agent, ChatTarget.Direct, token)).Single();
        Check(direct.Id == client.Id && client.Skills.Count == 1 && client.Servers.Count == 1 &&
            client.Servers["remote"].UseAppAccount == false && !AgentPluginArchives.HasClientArchives(agent, ChatTarget.Agents),
            "Client projection must preserve identity across routes, and use only supported MCP transports without account credentials.");
        var selection = new ClientChatPluginSelection();
        var unrelated = client with { Id = "another-plugin" };
        Check(selection.IsEnabled(client.Id) && !selection.IsPartial(client.Id) && selection.Servers(client).Count() == 1 && selection.Skills(client).Count() == 1,
            "An attached client plugin must start fully active.");
        selection.DisableItem(client.Id, ClientPluginItemKind.Mcp, "remote");
        Check(selection.IsPartial(client.Id) && !selection.Servers(direct).Any() && selection.Skills(direct).Any() && selection.Servers(unrelated).Any(),
            "Removing one MCP connection must affect the same client package, not its skills or another source using the endpoint.");
        selection.SetEnabled(client.Id, false);
        Check(!selection.IsEnabled(client.Id) && !selection.Skills(client).Any() && !selection.Servers(client).Any(),
            "Turning off a partial plugin must remove the remaining items.");
        selection.SetEnabled(client.Id, true);
        selection.DisableItem(client.Id, ClientPluginItemKind.Skill, client.Skills.Single().Key);
        Check(selection.IsPartial(client.Id) && !selection.Skills(client).Any() && selection.Servers(client).Any() && selection.Skills(unrelated).Any(),
            "Re-enabling must restore all items, and removing a skill must keep its sibling connection and unrelated skills.");
        selection.SetEnabled(client.Id, false);
        selection.SetEnabled(client.Id, true);
        Check(!selection.IsPartial(client.Id) && selection.Skills(client).Any() && selection.Servers(client).Any() &&
            JsonNode.DeepEquals(hosted, AgentPluginArchives.ForChat(agent, ChatTarget.Gateway, hosted: true)),
            "Re-enabling a plugin must restore its full client contents without changing hosted archives.");
        var local = await ChatPluginCatalog.ReadAsync(null, ChatTarget.Gateway, [package], token);
        var selected = new ChatPluginPreferences(EnabledIds: [package.Data.Id]);
        var hostedSelection = selected with { Execution = ChatPluginExecution.Hosted };
        Check(local.ClientPlugins(ChatTarget.Gateway, new()).Length == 0 &&
            local.ClientPlugins(ChatTarget.Gateway, selected).Single().Id == ChatPluginCatalog.InstalledId(package) &&
            local.ClientPlugins(ChatTarget.Gateway, hostedSelection).Length == 0 &&
            (await local.HostedPluginsAsync(ChatTarget.Gateway, hostedSelection, token)).Count == 1,
            "Installed plugins are opt-in, default to Client, and use an archive only when Hosted is selected.");
        var localDirect = await ChatPluginCatalog.ReadAsync(null, ChatTarget.Direct, [package], token);
        Check(localDirect.ClientPlugins(ChatTarget.Direct, hostedSelection).Length == 1 &&
            (await localDirect.HostedPluginsAsync(ChatTarget.Direct, hostedSelection, token)).Count == 0,
            "Direct always uses Client execution for installed plugins.");
        foreach (var execution in new[] { SkillExecution.Default, SkillExecution.Hosted })
        {
            var packaged = local.ClientPlugins(ChatTarget.Gateway, selected).Single().Skills;
            var skills = ChatSkillTurn.Create(execution, [], [], null, packaged: packaged);
            Check(skills?.CatalogText?.Contains("plugin:weekly.digest/report", StringComparison.Ordinal) == true &&
                (await skills.PrepareHostedAsync(token)) is null or { Count: 0 },
                "A Client plugin's bundled skills must stay client-side regardless of standalone Skills execution.");
        }
        foreach (var execution in new[] { "client", "server" })
        {
            var definition = agent with { Extra = new() { ["tools"] = JsonSerializer.SerializeToElement(new JsonArray(new JsonObject
                { ["type"] = "plugins", ["execution"] = execution, ["plugins"] = new JsonArray(archive.DeepClone()) })) } };
            foreach (var target in new[] { ChatTarget.Gateway, ChatTarget.Direct })
            {
                var catalog = await ChatPluginCatalog.ReadAsync(definition, target, [package], token);
                foreach (var preference in new[] { selected, hostedSelection })
                {
                    var clientPackages = catalog.ClientPlugins(target, preference);
                    var hostedPackages = await catalog.HostedPluginsAsync(target, preference, token);
                    var hostedByAgent = target == ChatTarget.Gateway && execution == "server";
                    Check(catalog.Installed.Length == 0 && clientPackages.Length == (hostedByAgent ? 0 : 1) &&
                        hostedPackages.Count == (hostedByAgent ? 1 : 0), "The agent owns the first turn and the execution mode for a same-name plugin.");
                    if (!hostedByAgent)
                    {
                        var disabled = new ClientChatPluginSelection();
                        disabled.SetEnabled(clientPackages.Single().Id, false);
                        Check(!clientPackages.SelectMany(disabled.Skills).Any(), "Turning off an attachment must not activate its installed duplicate.");
                    }
                }
            }
        }
        using var http = new HttpClient();
        var remoteServer = client.Servers["remote"];
        var pluginEntry = new ChatMcpServer(remoteServer, null, new(http, remoteServer),
            _ => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>())) { FromPlugin = true };
        var manualServer = remoteServer with { Id = Guid.NewGuid(), Title = "Manual" };
        var manualEntry = new ChatMcpServer(manualServer, null, new(http, manualServer),
            _ => throw new InvalidOperationException("The plugin must not use a manual attachment's headers."));
        foreach (var execution in new[] { McpExecution.Hosted, McpExecution.Provider })
        {
            var settings = new ChatMcpSettings { Servers = new() { [pluginEntry.SettingsKey] = new(["lookup"], ReadOnly: true, Execution: execution) } }.Normalized();
            Check(settings.ForRoute(ChatTarget.Gateway, ChatProtocol.ApiChat, manualServer) == McpExecution.Client &&
                settings.ForRoute(ChatTarget.Direct, ChatProtocol.ApiChat, remoteServer, fromPlugin: true) == McpExecution.Client,
                "Plugin execution settings must not affect a manual attachment or enable remote execution on Direct.");
            var turn = new ChatMcpTurn(ChatTarget.Gateway, ChatProtocol.Responses, settings, [manualEntry, pluginEntry]);
            Check(turn.McpContext.Count == 0 && turn.Tools.Count == 0 && turn.HostedPreview.Length == 1,
                "A remotely executed plugin server must not require client discovery or expose duplicate client tools.");
            var body = (JsonObject)await turn.AddHostedAsync(new JsonObject(), ChatProtocol.Responses, "chat", token);
            var descriptor = body["tools"]!.AsArray().Single()!;
            Check(descriptor["server_url"]!.GetValue<string>() == remoteServer.Remote.Endpoint && descriptor["headers"] is null &&
                descriptor["allowed_tools"]?["read_only"]?.GetValue<bool>() == true && descriptor["allowed_tools"]?["tool_names"]?[0]?.GetValue<string>() == "lookup" &&
                (descriptor["execution"]?.GetValue<string>() == "server") == (execution == McpExecution.Provider),
                "Plugin MCP must serialize the standard descriptor, read-only and allowed tool settings with only its own headers.");
        }
        foreach (var protocol in new[] { ChatProtocol.ApiChat, ChatProtocol.Responses, ChatProtocol.Messages, ChatProtocol.ChatCompletions })
        {
            var first = (JsonObject)ChatWire.WithHostedPlugins(new JsonObject(), protocol, hosted);
            var next = (JsonObject)ChatWire.WithHostedPlugins(new JsonObject(), protocol, hosted);
            Check(JsonNode.DeepEquals(first, next) && first["tools"]!.AsArray().Count == 1 &&
                first.ToJsonString().Contains(archive["data"]!.GetValue<string>()[..16], StringComparison.Ordinal),
                "Hosted plugin descriptors must resend the same archive in every protocol round.");
        }
        Fail(() => AgentPluginArchives.Validate(Enumerable.Repeat(archive, 33)));
        var binding = AgentPluginArchives.Binding(hosted);
        Check(ApiChatApprovals.Scope("https://gateway.test/api/chat", "chat", null, binding) !=
            ApiChatApprovals.Scope("https://gateway.test/api/chat", "chat", null),
            "Hosted plugin snapshots must scope approval replays without adding archive data to metadata.");
    }

    private static AgentPluginFile FileOf(string path, string text) => new(path, Encoding.UTF8.GetBytes(text));
    private static AgentPluginPackage Load(params AgentPluginFile[] files) => AgentPluginPackage.Load(new(Guid.NewGuid(), files, []));

    private static MemoryStream MakeZip(params (string Path, string Text, int Attributes)[] files)
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (path, text, attributes) in files)
            {
                var entry = zip.CreateEntry(path);
                entry.ExternalAttributes = attributes;
                using var target = entry.Open();
                target.Write(Encoding.UTF8.GetBytes(text));
            }
        stream.Position = 0;
        return stream;
    }

    private static void Check(bool result, string message) { if (!result) throw new InvalidOperationException(message); }

    private static void Fail(Action action)
    {
        try { action(); }
        catch (ClientFailure) { return; }
        throw new InvalidOperationException("Expected the invalid plugin input to be rejected.");
    }

    private static async Task FailAsync(Func<Task> action)
    {
        try { await action(); }
        catch (ClientFailure) { return; }
        throw new InvalidOperationException("Expected invalid plugin import to be rejected.");
    }
}

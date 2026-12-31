using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Streaik.Client.AgentFields;

namespace Streaik.Client;

public static class ChatConfigurationSave
{
    private static readonly Regex SecretName = new(@"(?:^|[-_])(?:authorization|cookie|credentials?|password|secret|token|api[-_]?key)(?:$|[-_])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static IEnumerable<JsonElement> Tools(AppAgentDefinition? definition, string type) =>
        definition?.Extra?.GetValueOrDefault("tools") is { ValueKind: JsonValueKind.Array } tools
            ? tools.EnumerateArray().Where(tool => PortableConversations.String(tool, "type") == type) : [];

    public static int StandaloneCount(AppAgentDefinition? definition, IEnumerable<ChatMcpServer> servers, int skills) =>
        Tools(definition, "mcp").Select(tool => PortableConversations.String(tool, "server_url"))
            .Concat(servers.Where(server => !server.FromPlugin).Select(server => server.Server.Remote.Endpoint))
            .OfType<string>().Where(url => url.Length > 0).Distinct(StringComparer.Ordinal).Count() + skills +
        Tools(definition, "skills").Sum(tool => PortableConversations.Value(tool, "skills") is { ValueKind: JsonValueKind.Array } rows ? rows.GetArrayLength() : 0);

    public static bool HasPlugins(AppAgentDefinition? definition) => Tools(definition, "plugins")
        .Any(tool => PortableConversations.Value(tool, "plugins") is { ValueKind: JsonValueKind.Array } rows && rows.GetArrayLength() > 0);

    public static (JsonObject Tool, bool Omitted) McpTool(ChatMcpServer entry, AgentChatRoute route, ChatMcpSettings settings, bool forPlugin)
    {
        var server = entry.Server;
        var endpoint = server.Remote.Endpoint;
        var execution = settings.ForRoute(route.Target, route.Protocol, server);
        var options = settings.Servers.GetValueOrDefault(entry.SettingsKey);
        var headers = Headers(server.Remote.Headers.Where(header => header.Value is not null && !header.Input.Secret &&
            !header.ManualOnly && header.Variables is not { Count: > 0 }).Select(header => (header.Name, header.Value!)));
        var tool = new JsonObject { ["type"] = "mcp", ["server_label"] = server.Title, ["server_url"] = endpoint,
            ["execution"] = execution switch { McpExecution.Hosted => "server", McpExecution.Provider => "provider", _ => "client" } };
        if (headers.Count > 0) tool["headers"] = headers;
        var names = options?.AllowedTools is { } allowed ? JsonSerializer.SerializeToNode(allowed) : null;
        if (options?.ReadOnly == true)
        {
            var filter = new JsonObject { ["read_only"] = true };
            if (names is not null) filter["tool_names"] = names;
            tool["allowed_tools"] = filter;
        }
        else Set(tool, "allowed_tools", names);
        if (options?.Approval is { } approval) tool["require_approval"] = approval;
        if (options?.AllowedCallers is { Length: > 0 } callers) tool["allowed_callers"] = JsonSerializer.SerializeToNode(callers);
        if (options?.DeferLoading is { } defer) tool["defer_loading"] = defer;
        var hostedWait = settings.Wait is { Enabled: true, Hosted: true };
        var form = execution != McpExecution.Provider && (options?.FormElicitation(settings.FormElicitation) ?? settings.FormElicitation) &&
            (execution != McpExecution.Hosted || (options ?? new()).AllowsHostedForm(hostedWait));
        if (form && (!forPlugin || options is not null)) SetMcpForm(tool, true);
        else if (options?.Async == true) tool["async"] = true;
        return (tool, options is not null || execution != McpExecution.Client || server.Remote.RequiresEntra ||
            headers.Count != server.Remote.Headers.Length || server.ExtraHeaders.Length > 0);
    }

    public static async Task<AppAgentDefinition> AgentAsync(string name, JsonObject draft, IEnumerable<LocalSkill> local,
        IEnumerable<string> central, SkillExecution execution, IReadOnlyList<AgentPluginPackage> installed, bool hostedPlugins, CancellationToken token)
    {
        draft["name"] = name;
        if (string.IsNullOrWhiteSpace(Text(draft["instructions"]))) draft["instructions"] = "You are a helpful assistant.";
        if (string.IsNullOrWhiteSpace(Text(draft["description"]))) draft["description"] = "Saved chat configuration.";
        await CleanAgentAsync(draft, token).ConfigureAwait(false);
        var tools = (JsonArray)draft["tools"]!;
        var additions = new JsonArray();
        foreach (var skill in local)
            additions.Add(await OpenAIShellSkills.InlineAgentAsync(skill.Current.Draft,
                new($"local:{skill.Id:D}", skill.Current.Number.ToString(CultureInfo.InvariantCulture)), token).ConfigureAwait(false));
        foreach (var id in central) additions.Add(OpenAIShellSkills.Reference(id));
        if (additions.Count > 0)
            tools.Add(new JsonObject { ["type"] = "skills", ["execution"] = execution == SkillExecution.Hosted ? "server" : "client", ["skills"] = additions });
        if (installed.Count > 0)
        {
            var archives = new JsonArray();
            foreach (var package in installed)
                archives.Add(await AgentPluginArchives.PackAsync(PortablePackage(package), token).ConfigureAwait(false));
            AgentPluginArchives.Validate(archives);
            tools.Add(new JsonObject { ["type"] = "plugins", ["execution"] = hostedPlugins ? "server" : "client", ["plugins"] = archives });
        }
        return ToDefinition(draft);
    }

    internal static async Task CleanAgentAsync(JsonObject draft, CancellationToken token)
    {
        foreach (var model in Models(draft).Concat(draft["model"] is JsonObject legacy ? [legacy] : []).Distinct())
        {
            SanitizeHeaders(model, "providerHeaders");
            if (model["providerMetadata"] is JsonObject native)
            {
                if (ChatProviderSettings.ProviderId(Text(model["id"])) == "openai")
                    model["providerMetadata"] = native = OpenAIChatOptions.Persistent(native, keepInlineShellSkills: true);
                if (native["tools"] is JsonArray nativeTools)
                    foreach (var tool in nativeTools.OfType<JsonObject>()) CleanTool(tool);
            }
        }
        if (draft["tools"] is not JsonArray tools) return;
        foreach (var tool in tools.OfType<JsonObject>())
        {
            CleanTool(tool);
            if (Text(tool["type"]) != "plugins" || tool["plugins"] is not JsonArray archives) continue;
            for (var i = 0; i < archives.Count; i++)
            {
                var package = await AgentPluginArchives.UnpackAsync(archives[i], token).ConfigureAwait(false);
                var portable = PortablePackage(package);
                if (!ReferenceEquals(portable, package)) archives[i] = await AgentPluginArchives.PackAsync(portable, token).ConfigureAwait(false);
            }
        }
    }

    public static async Task<(AgentPluginPackage Package, bool Omitted)> PluginAsync(string name, JsonObject draft,
        IReadOnlyList<LocalSkill> local, IEnumerable<string> central, StreaikApi? gateway, SkillExecution skillExecution,
        IReadOnlyList<AgentPluginPackage> installed, bool hostedPlugins, bool omitted, CancellationToken token)
    {
        var files = new Dictionary<string, AgentPluginFile>(StringComparer.Ordinal);
        var skills = new Dictionary<string, AgentPluginFile[]>(StringComparer.Ordinal);
        var servers = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.Ordinal);
        var tools = ((JsonArray)draft["tools"]!).OfType<JsonObject>().ToArray();
        var bundles = tools.Where(tool => Text(tool["type"]) == "skills").SelectMany(tool => tool["skills"] as JsonArray ?? []).ToList();
        foreach (var model in Models(draft).Where(model => ChatProviderSettings.ProviderId(Text(model["id"])) == "openai"))
            if (model["providerMetadata"] is JsonObject options && options["tools"] is JsonArray native)
                foreach (var shell in native.OfType<JsonObject>().Where(tool => Text(tool["type"]) == "shell"))
                    if (shell["environment"] is JsonObject environment && environment["skills"] is JsonArray entries)
                        foreach (var item in entries.OfType<JsonObject>())
                        {
                            var copy = (JsonObject)item.DeepClone();
                            if (Text(copy["type"]) == "skill_reference" && Text(copy["skill_id"]) is { Length: > 0 } id && !id.Contains('/'))
                                copy["skill_id"] = $"openai/{id}";
                            bundles.Add(copy);
                        }
        foreach (var skill in local.Where(skill => skill.Enabled)) AddSkill(skill.Current.Draft);
        bundles.AddRange(central.Select(OpenAIShellSkills.Reference));
        var references = new HashSet<(string, string?)>();
        foreach (var item in bundles.OfType<JsonObject>())
        {
            token.ThrowIfCancellationRequested();
            if (Text(item["type"]) == "skill_reference")
            {
                var id = Text(item["skill_id"]);
                var version = Text(item["version"]) is "" or "latest" ? null : Text(item["version"]);
                if (!references.Add((id, version))) continue;
                if (id.StartsWith("local:", StringComparison.Ordinal) && Guid.TryParse(id[6..], out var localId))
                {
                    var skill = local.FirstOrDefault(skill => skill.Id == localId);
                    var selected = version is null ? skill?.Current : skill?.Versions.FirstOrDefault(item => item.Number.ToString(CultureInfo.InvariantCulture) == version);
                    AddSkill(selected?.Draft ?? throw InvalidSkill());
                }
                else AddSkill(await (gateway ?? throw new ClientFailure("Connect to the gateway to save provider skills."))
                    .ReadSkillManifestAsync(id, version, token).ConfigureAwait(false));
            }
            else if (Text(item["type"]) == "inline" && item["source"] is JsonObject source &&
                Text(source["data"]) is { Length: > 0 } data && data.Length <= (LocalSkills.BundleLimit + 2) / 3 * 4)
            {
                using var stream = new MemoryStream(Convert.FromBase64String(data));
                var bundle = await SkillImport.ReadAsync(stream, "skill.zip", LocalSkills.BundleLimit, token).ConfigureAwait(false);
                if (bundle.Drafts is not [var skill]) throw InvalidSkill();
                AddSkill(skill);
            }
            else throw InvalidSkill();
        }

        omitted |= hostedPlugins || skillExecution == SkillExecution.Hosted && skills.Count > 0 ||
            tools.Any(tool => Text(tool["execution"]) == "server" && Text(tool["type"]) != "mcp") ||
            Models(draft).Any(model => model["providerMetadata"] is JsonObject native && native["tools"] is JsonArray { Count: > 0 });
        foreach (var tool in tools.Where(tool => Text(tool["type"]) == "mcp"))
        {
            var remote = new JsonObject { ["type"] = "streamable-http", ["url"] = Text(tool["server_url"]) };
            if (tool["headers"] is JsonObject headers) remote["headers"] = headers.DeepClone();
            omitted |= tool.Any(pair => pair.Key is not ("type" or "server_label" or "server_url" or "headers" or "execution")) ||
                Text(tool["execution"]) is not ("" or "client");
            AddServer(Text(tool["server_label"]), remote);
        }
        foreach (var package in installed)
            AddPackage(package);
        foreach (var tool in tools.Where(tool => Text(tool["type"]) == "plugins" && tool["plugins"] is JsonArray))
            foreach (var archive in (JsonArray)tool["plugins"]!)
                AddPackage(await AgentPluginArchives.UnpackAsync(archive, token).ConfigureAwait(false));

        files.Add(AgentPluginPackage.ManifestPath, AgentPluginPackage.WriteManifest(new(name)));
        if (servers.Count > 0) files.Add(AgentPluginPackage.McpPath, AgentPluginPackage.WriteMcp(servers));
        var result = AgentPluginPackage.Load(new(Guid.NewGuid(), files.Values.ToArray(), []));
        if (result.Diagnostics.Count > 0) throw new ClientFailure(result.Diagnostics[0]);
        return (result, omitted);

        static ClientFailure InvalidSkill() => new("A selected skill could not be copied.");

        void AddSkill(SkillDraft skill)
        {
            var entries = AgentPluginPackage.SkillFiles(skill).OrderBy(file => file.Path, StringComparer.Ordinal).ToArray();
            if (skills.TryGetValue(skill.Name, out var previous))
            {
                if (entries.Length != previous.Length || !entries.Zip(previous).All(pair => SameFile(pair.First, pair.Second)))
                    throw new ClientFailure("A plugin cannot include two versions of the same skill.");
                return;
            }
            skills.Add(skill.Name, entries);
            foreach (var file in entries) AddFile(file);
        }

        void AddFile(AgentPluginFile file)
        {
            if (!files.TryAdd(file.Path, file) && !SameFile(files[file.Path], file))
                throw new ClientFailure("Enabled plugins have conflicting support files.");
        }

        bool AddServer(string label, JsonObject config)
        {
            if (!PortableServer(config)) { omitted = true; return false; }
            omitted |= SanitizeHeaders(config, "headers") | SanitizeHeaders(config, "env");
            var value = JsonSerializer.SerializeToElement(config);
            try { AgentPluginPackage.ValidateServer(value); }
            catch (ClientFailure) { omitted = true; return false; }
            if (string.IsNullOrWhiteSpace(label)) label = "MCP";
            if (servers.TryGetValue(label, out var existing) && JsonElement.DeepEquals(existing, value)) return true;
            var key = label;
            for (var i = 2; !servers.TryAdd(key, value); i++) key = $"{label} ({i})";
            return true;
        }

        void AddPackage(AgentPluginPackage package)
        {
            if (!names.Add(package.Manifest.Name)) return;
            var packaged = AgentPluginArchives.PackagedSkills(package).ToArray();
            if (packaged.Length != package.Skills.Count || package.Diagnostics.Any(issue => issue.StartsWith("skills", StringComparison.Ordinal)))
                throw InvalidSkill();
            foreach (var (_, skill) in packaged) AddSkill(skill);
            omitted |= package.Diagnostics.Count > 0;
            var stdio = false;
            foreach (var server in package.Servers)
                if (AddServer(server.Name, JsonObject.Create(server.Configuration)!) && server.Transport == "stdio") stdio = true;
            if (!stdio) return;
            foreach (var file in package.Data.Files.Where(file => file.Path is not (AgentPluginPackage.ManifestPath or AgentPluginPackage.McpPath or "skills") &&
                         !file.Path.StartsWith("skills/", StringComparison.Ordinal))) AddFile(file);
        }
    }

    private static bool SameFile(AgentPluginFile left, AgentPluginFile right) => left.Path == right.Path &&
        (left.Data is null ? right.Data is null : right.Data is not null && left.Data.AsSpan().SequenceEqual(right.Data));

    private static void CleanTool(JsonObject tool)
    {
        tool.Remove("authorization");
        SanitizeHeaders(tool, "headers");
        if (Text(tool["type"]) is not ("mcp" or "mcp_server")) return;
        foreach (var key in new[] { "server_url", "url" })
            if (tool[key] is JsonValue value && value.TryGetValue<string>(out var endpoint) && !PortableEndpoint(endpoint))
                throw new ClientFailure("A selected server has no portable endpoint.");
    }

    private static AgentPluginPackage PortablePackage(AgentPluginPackage package)
    {
        if (!package.Data.Files.Any(file => file.Path == AgentPluginPackage.McpPath)) return package;
        var servers = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var changed = false;
        foreach (var server in package.Servers)
        {
            var config = JsonObject.Create(server.Configuration)!;
            if (!PortableServer(config)) { changed = true; continue; }
            changed |= SanitizeHeaders(config, "headers") | SanitizeHeaders(config, "env");
            servers.Add(server.Name, JsonSerializer.SerializeToElement(config));
        }
        if (!changed && !package.Diagnostics.Any(issue => issue.StartsWith("mcp.json", StringComparison.Ordinal))) return package;
        var files = package.Data.Files.Where(file => file.Path != AgentPluginPackage.McpPath);
        return AgentPluginPackage.Load(package.Data with
        {
            Files = servers.Count > 0 ? [.. files, AgentPluginPackage.WriteMcp(servers, package.Manifest.Schema)] : files.ToArray()
        });
    }

    private static bool PortableServer(JsonObject config) => Text(config["url"]) is not { Length: > 0 } endpoint || PortableEndpoint(endpoint);

    private static bool PortableEndpoint(string endpoint) => Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0 && !uri.Query.TrimStart('?').Split('&')
            .Any(part => SecretName.IsMatch(Uri.UnescapeDataString(part.Split('=', 2)[0])));

    private static bool SanitizeHeaders(JsonObject owner, string key)
    {
        if (owner[key] is not JsonObject headers) return owner.Remove(key);
        var filtered = Headers(headers.Where(pair => pair.Value is JsonValue value && value.TryGetValue<string>(out _))
            .Select(pair => (pair.Key, Text(pair.Value))));
        var changed = filtered.Count != headers.Count;
        Set(owner, key, filtered.Count > 0 ? filtered : null);
        return changed;
    }

    private static JsonObject Headers(IEnumerable<(string Name, string Value)> headers) => new(headers
        .Where(header => !SecretName.IsMatch(header.Name) && !header.Value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        .DistinctBy(header => header.Name, StringComparer.OrdinalIgnoreCase)
        .Select(header => KeyValuePair.Create<string, JsonNode?>(header.Name, JsonValue.Create(header.Value))));
}

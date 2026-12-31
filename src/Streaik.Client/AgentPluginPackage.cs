using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Streaik.Client;

public sealed record AgentPluginAuthor(string? Name = null, string? Email = null, string? Url = null);

public sealed record AgentPluginManifest(
    string Name, string? Version = null, string? Description = null, AgentPluginAuthor? Author = null,
    string? Homepage = null, string? Repository = null, string? License = null, string[]? Keywords = null,
    JsonElement? Extensions = null, string? DisplayName = null, string? PrivacyPolicyUrl = null, string? TermsOfServiceUrl = null)
{
    [JsonPropertyName("$schema"), JsonPropertyOrder(-1)]
    public string Schema { get; init; } = AgentPluginPackage.ManifestSchema;
    [JsonIgnore] public string Title => string.IsNullOrWhiteSpace(DisplayName) ? Name : DisplayName.Trim();
}

// A null payload denotes a directory. File paths are always relative, with slash separators.
public sealed record AgentPluginFile(string Path, byte[]? Data);
public sealed record AgentPluginServer(string Name, string Transport, JsonElement Configuration);
public sealed record AgentPluginPackageData(Guid Id, AgentPluginFile[] Files, string[] DeniedPaths);

/// <summary>A portable package snapshot for the library UI. It never runs code or connects to endpoints.</summary>
public sealed partial class AgentPluginPackage
{
    public const string LegacyManifestSchema = "https://agent-plugins.org/schemas/1.0.0/plugin.schema.json";
    public const string ManifestSchema = "https://agent-plugins.org/schemas/1.1.0/plugin.schema.json";
    public const string McpSchema = "https://agent-plugins.org/schemas/1.1.0/mcp.schema.json";
    private static string McpSchemaFor(string schema) => schema switch
    {
        ManifestSchema => McpSchema,
        LegacyManifestSchema => "https://agent-plugins.org/schemas/1.0.0/mcp.schema.json",
        _ => throw new ClientFailure("Unsupported plugin schema.")
    };
    public const string ManifestPath = "plugin.json";
    public const string McpPath = "mcp.json";
    public const string IconPath = "assets/icon.png";
    public const int IconLimit = 4 * 1024 * 1024;
    public const int JsonLimit = 256 * 1024;
    public const int PackageLimit = 32 * 1024 * 1024;
    private const int EntryLimit = 4096;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly JsonSerializerOptions PackageJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    private static readonly string[] ManifestKeys = ["$schema", "name", "version", "description", "author",
        "homepage", "repository", "license", "keywords", "extensions"];

    private AgentPluginPackage(AgentPluginPackageData data, AgentPluginManifest manifest, string[] skills,
        AgentPluginServer[] servers, string[] diagnostics) => (Data, Manifest, Skills, Servers, Diagnostics) =
        (data, manifest, skills, servers, diagnostics);

    public AgentPluginPackageData Data { get; }
    public AgentPluginManifest Manifest { get; }
    public byte[]? IconPng => Manifest.Schema == ManifestSchema
        ? Data.Files.FirstOrDefault(file => file.Path == IconPath)?.Data : null;
    public IReadOnlyList<string> Skills { get; }
    public IReadOnlyList<AgentPluginServer> Servers { get; }
    public IReadOnlyList<string> Diagnostics { get; }

    public bool Matches(string query)
    {
        bool Match(string? text) => text?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
        return query.Length == 0 || Match(Manifest.Name) || Match(Manifest.DisplayName) || Match(Manifest.Description)
            || Match(Manifest.Version) || Match(Manifest.Author?.Name) || Manifest.Keywords?.Any(Match) == true;
    }

    public static bool IsName(string name) => name.Length is > 0 and <= 64 && IsNameEnd(name[0]) && IsNameEnd(name[^1])
        && name.All(c => IsNameEnd(c) || c is '-' or '.') && !name.Contains("--") && !name.Contains("..");

    private static bool IsNameEnd(char c) => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c);

    public static AgentPluginFile WriteManifest(AgentPluginManifest manifest) => new(ManifestPath,
        JsonSerializer.SerializeToUtf8Bytes(manifest, PackageJson));

    public static AgentPluginFile WriteMcp(IReadOnlyDictionary<string, JsonElement> servers, string schema = ManifestSchema) => new(McpPath,
        JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object> { ["$schema"] = McpSchemaFor(schema), ["mcpServers"] = servers }, PackageJson));

    public static AgentPluginFile[] SkillFiles(SkillDraft draft)
    {
        draft = LocalSkills.Validate(draft);
        var prefix = $"skills/{draft.Name}/";
        return [new(prefix + "SKILL.md", Encoding.UTF8.GetBytes(LocalSkills.Manifest(draft))),
            .. draft.Files.Select(file => new AgentPluginFile(prefix + file.Path, file.Data))];
    }

    public static AgentPluginPackage Load(AgentPluginPackageData data)
    {
        if (data.Id == Guid.Empty || data.Files is null || data.DeniedPaths is null)
            throw new ClientFailure("Invalid plugin package.");
        var tree = CheckTree(data.Files, data.DeniedPaths);
        if (data.Files.Sum(file => (long)(file.Data?.Length ?? 0)) > PackageLimit) throw TooLarge();
        var files = data.Files.ToDictionary(file => file.Path, StringComparer.Ordinal);
        if (!files.TryGetValue(ManifestPath, out var root) || root.Data is null)
            throw new ClientFailure("The plugin root must contain a regular plugin.json file.");
        var diagnostics = data.DeniedPaths.Select(path => $"{path}: linked or inaccessible package path ignored.").ToList();
        var manifest = ReadManifest(root.Data, diagnostics);
        var skills = new List<string>();
        if (tree.TryGetValue("skills", out var skillRoot) && skillRoot.Path == "skills" && !data.DeniedPaths.Contains("skills"))
        {
            if (!skillRoot.Directory) diagnostics.Add("skills: expected a directory.");
            else foreach (var file in files.Values)
            {
                if (file.Data is null || !file.Path.StartsWith("skills/", StringComparison.Ordinal)
                    || !file.Path.EndsWith("/SKILL.md", StringComparison.Ordinal) || file.Path.Count(c => c == '/') != 2)
                    continue;
                try
                {
                    if (file.Data.Length is 0 or > LocalSkills.ManifestLimit)
                        throw new ClientFailure("SKILL.md must be nonempty and at most 256 KiB.");
                    var folder = file.Path.Split('/')[1];
                    if (SkillImport.ParseManifest(file.Data).Name != folder)
                        throw new ClientFailure("The skill name must match its folder.");
                    skills.Add(folder);
                }
                catch (ClientFailure error) { diagnostics.Add($"{file.Path}: {error.Message}"); }
            }
        }

        var servers = new List<AgentPluginServer>();
        if (tree.TryGetValue(McpPath, out var mcpNode) && mcpNode.Path == McpPath && !data.DeniedPaths.Contains(McpPath))
        {
            if (!files.TryGetValue(McpPath, out var mcp) || mcp.Data is null) diagnostics.Add("mcp.json: expected a regular file.");
            else try
            {
                foreach (var (name, config) in ReadMcp(mcp.Data, manifest.Schema))
                {
                    try { servers.Add(new(name, ValidateServer(config, data.DeniedPaths, manifest.Schema), config)); }
                    catch (ClientFailure error) { diagnostics.Add($"mcp.json ({name}): {error.Message}"); }
                }
            }
            catch (ClientFailure error) { diagnostics.Add(error.Message); }
        }
        if (manifest.Schema == ManifestSchema && tree.TryGetValue("hooks.json", out var hooks) && hooks.Path == "hooks.json"
            && !data.DeniedPaths.Contains("hooks.json"))
        {
            if (files.GetValueOrDefault("hooks.json")?.Data is not { } bytes) diagnostics.Add("hooks.json: expected a regular file.");
            else try { InspectHooks(bytes, data.DeniedPaths, diagnostics); }
            catch (ClientFailure error) { diagnostics.Add(error.Message); }
        }
        return new(data, manifest, skills.Order(StringComparer.Ordinal).ToArray(), servers.ToArray(), diagnostics.ToArray());
    }

    // Diagnostics only: never materialize runnable handlers or rewrite the package bytes.
    private static void InspectHooks(byte[] bytes, string[] denied, List<string> diagnostics)
    {
        const string problem = "hooks.json: invalid configuration or schema mismatch.";
        using var json = ReadJson(bytes, "hooks.json");
        var root = Object(json.RootElement, problem);
        if (root.Count != 2 || OptionalText(root, "$schema", "hooks.json") != "https://agent-plugins.org/schemas/1.1.0/hooks.schema.json")
            throw new ClientFailure(problem);
        foreach (var (name, handlers) in Object(Value(root, "hooks"), problem))
        {
            if (name is not ("SessionStart" or "UserPromptSubmit" or "PreToolUse" or "PostToolUse" or "Stop")
                || handlers.ValueKind != JsonValueKind.Array || handlers.GetArrayLength() == 0)
            {
                diagnostics.Add($"hooks.json: invalid event {name}.");
                continue;
            }
            var index = 0;
            foreach (var handler in handlers.EnumerateArray())
            {
                try
                {
                    var fields = Object(handler, problem);
                    if (fields.Keys.Any(key => key is not ("command" or "args" or "extensions")) ||
                        !ValidCommand(OptionalText(fields, "command", "hooks.json"), denied) ||
                        fields.TryGetValue("args", out var args) && !Strings(args)) throw new ClientFailure(problem);
                    if (fields.TryGetValue("extensions", out var extensions)) ValidateExtensions(extensions);
                }
                catch (ClientFailure) { diagnostics.Add($"hooks.json: invalid handler {name}[{index}]."); }
                index++;
            }
        }
    }

    private static AgentPluginManifest ReadManifest(byte[] bytes, List<string> diagnostics)
    {
        using var json = ReadJson(bytes, ManifestPath);
        var root = Object(json.RootElement, "plugin.json must contain an object with unique fields.");
        var schema = OptionalText(root, "$schema", ManifestPath);
        if (schema is not (ManifestSchema or LegacyManifestSchema))
            throw new ClientFailure("plugin.json must declare the Agent Plugins 1.0.0 or 1.1.0 schema.");
        var current = schema == ManifestSchema;
        var name = OptionalText(root, "name", ManifestPath);
        if (name is null || !IsName(name))
            throw new ClientFailure("Use 1–64 lowercase letters, digits, hyphens or periods for the name. Start and end with a letter or digit; do not repeat hyphens or periods.");
        AgentPluginAuthor? author = null;
        if (root.TryGetValue("author", out var authorJson))
        {
            var fields = Object(authorJson, "plugin.json: author must be an object with unique fields.");
            if (fields.Keys.Any(key => key is not ("name" or "email" or "url")))
                throw new ClientFailure("plugin.json: author contains an unknown field.");
            author = new(OptionalText(fields, "name", "author"), OptionalText(fields, "email", "author"), OptionalText(fields, "url", "author"));
        }
        string[]? keywords = null;
        if (root.TryGetValue("keywords", out var tags))
        {
            if (!Strings(tags)) throw new ClientFailure("plugin.json: keywords must be a list of strings.");
            keywords = tags.EnumerateArray().Select(item => item.GetString()!).ToArray();
        }
        JsonElement? extensions = null;
        if (root.TryGetValue("extensions", out var ext))
        {
            if (current) ValidateExtensions(ext);
            if (ext.ValueKind == JsonValueKind.Object) extensions = ext.Clone();
            else diagnostics.Add("plugin.json: ignored non-object extensions.");
        }
        foreach (var key in root.Keys.Where(key => !ManifestKeys.Contains(key) &&
            !(current && key is "displayName" or "privacyPolicyUrl" or "termsOfServiceUrl")))
            diagnostics.Add($"plugin.json: ignored unknown field {key}.");
        return new(name, OptionalText(root, "version", ManifestPath), OptionalText(root, "description", ManifestPath), author,
            OptionalText(root, "homepage", ManifestPath), OptionalText(root, "repository", ManifestPath),
            OptionalText(root, "license", ManifestPath), keywords, extensions,
            current ? OptionalText(root, "displayName", ManifestPath) : null,
            current ? OptionalText(root, "privacyPolicyUrl", ManifestPath) : null,
            current ? OptionalText(root, "termsOfServiceUrl", ManifestPath) : null) { Schema = schema };
    }

    private static void ValidateExtensions(JsonElement extensions)
    {
        const string problem = "Extensions must map reverse-domain namespaces to objects.";
        foreach (var (key, value) in Object(extensions, problem))
            if (value.ValueKind != JsonValueKind.Object || !key.Contains('.') || key.Split('.').Any(label =>
                label.Length == 0 || label[0] == '-' || label[^1] == '-' || label.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')))
                throw new ClientFailure(problem);
    }

    public static Dictionary<string, JsonElement> ReadMcp(byte[] bytes, string schema = ManifestSchema)
    {
        using var json = ReadJson(bytes, McpPath);
        const string problem = "mcp.json must declare the matching Agent Plugins schema and contain only an mcpServers object.";
        var root = Object(json.RootElement, problem);
        if (root.Count != 2 || OptionalText(root, "$schema", McpPath) != McpSchemaFor(schema))
            throw new ClientFailure(problem);
        return Object(Value(root, "mcpServers"), problem).ToDictionary(pair => pair.Key, pair => pair.Value.Clone(), StringComparer.Ordinal);
    }

    public static string ValidateServer(JsonElement config, IReadOnlyList<string>? denied = null, string schema = ManifestSchema)
    {
        var fields = Object(config, "Server configuration must be an object with unique fields.");
        if (schema == ManifestSchema && fields.Remove("extensions", out var extensions)) ValidateExtensions(extensions);
        var type = OptionalText(fields, "type", "Server");
        if (type == "stdio")
        {
            if (fields.Keys.Any(key => key is not ("type" or "command" or "args" or "env" or "cwd")))
                throw new ClientFailure("Unknown stdio field.");
            var command = OptionalText(fields, "command", "Server");
            if (!ValidCommand(command, denied))
                throw new ClientFailure("Command must be a bare executable name or a contained ./ path.");
            if (fields.TryGetValue("args", out var args) && !Strings(args))
                throw new ClientFailure("Arguments must be a list of strings.");
            if (fields.TryGetValue("env", out var env))
            {
                var values = StringMap(env, "Environment variables must map names to strings.");
                if (values.Keys.Any(key => key.Equals("PLUGIN_ROOT", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("PLUGIN_DATA", StringComparison.OrdinalIgnoreCase)))
                    throw new ClientFailure("PLUGIN_ROOT and PLUGIN_DATA are reserved environment variables.");
            }
            if (OptionalText(fields, "cwd", "Server") is { } cwd)
            {
                bool CheckUnder(string prefix, IReadOnlyList<string>? blocked) => cwd == prefix
                    || (cwd.StartsWith(prefix + "/", StringComparison.Ordinal) && Contained("./" + cwd[(prefix.Length + 1)..], blocked));
                if (!Contained(cwd, denied) && !CheckUnder("${PLUGIN_ROOT}", denied) && !CheckUnder("${PLUGIN_DATA}", null))
                    throw new ClientFailure("Working directory must stay within its plugin root or data directory.");
            }
            return type;
        }

        if (type is not ("streamable-http" or "sse")) throw new ClientFailure("Unknown MCP transport.");
        if (fields.Keys.Any(key => key is not ("type" or "url" or "headers")) || !RemoteUrl(OptionalText(fields, "url", "Server")))
            throw new ClientFailure("Use an absolute HTTPS endpoint without user information or a fragment. HTTP is allowed only on loopback.");
        if (fields.TryGetValue("headers", out var headers))
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in StringMap(headers, "Headers must map names to strings."))
                if (name.Length == 0 || name.Any(c => !char.IsAsciiLetterOrDigit(c) && !"!#$%&'*+-.^_`|~".Contains(c))
                    || !names.Add(name) || value.GetString()!.Any(c => c != '\t' && (c < ' ' || c == '\u007f' || c > '\u00ff')))
                    throw new ClientFailure("Invalid or duplicate HTTP header.");
        }
        return type;
    }

    private static bool ValidCommand(string? command, IReadOnlyList<string>? denied) => command is not null &&
        (command.StartsWith("./", StringComparison.Ordinal) ? Contained(command, denied, allowRoot: false)
            : ValidSegment(command) && !command.Any(char.IsWhiteSpace));

    private static bool RemoteUrl(string? value)
    {
        if (value is null || value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '#' or '\\')
            || !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return false;
        var prefix = uri.Scheme + "://";
        if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var authority = value[prefix.Length..].Split('/', '?')[0];
        if (authority.Length == 0 || authority.Contains('@') || uri.UserInfo.Length != 0 || uri.Host.Length == 0) return false;
        if (uri.Scheme == "https") return true;
        var host = authority.StartsWith('[') ? authority[..(authority.IndexOf(']') + 1)] : authority.Split(':')[0];
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || (uri.HostNameType == UriHostNameType.IPv4 && uri.Host == host && IPAddress.TryParse(host, out var ipv4) && IPAddress.IsLoopback(ipv4))
            || (uri.HostNameType == UriHostNameType.IPv6 && IPAddress.TryParse(host, out var ipv6) && ipv6.Equals(IPAddress.IPv6Loopback));
    }

    private static bool Contained(string path, IReadOnlyList<string>? denied, bool allowRoot = true)
    {
        if (!path.StartsWith("./", StringComparison.Ordinal) || path.StartsWith(".//", StringComparison.Ordinal)) return false;
        var parts = new List<string>();
        foreach (var part in path[2..].Split('/'))
        {
            if (part is "" or ".") continue;
            if (part == "..") { if (parts.Count == 0) return false; parts.RemoveAt(parts.Count - 1); }
            else
            {
                if (!ValidSegment(part)) return false;
                parts.Add(part);
                if (denied is { Count: > 0 } && denied.Contains(string.Join('/', parts), StringComparer.OrdinalIgnoreCase)) return false;
            }
        }
        return allowRoot || parts.Count != 0;
    }

    private static bool ValidSegment(string path)
    {
        if (!LocalSkills.IsSafePath(path) || path.Contains('/') || path.Length > 255) return false;
        var stem = path.Split('.')[0].TrimEnd().ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$")
            && !(stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
                && "123456789¹²³".Contains(stem[3]));
    }

    private static Dictionary<string, (string Path, bool Directory)> CheckTree(AgentPluginFile[] files, string[] denied)
    {
        if (files.Length + denied.Length > EntryLimit) throw TooMany();
        var tree = new Dictionary<string, (string Path, bool Directory)>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files.Concat(denied.Select(path => new AgentPluginFile(path, []))))
        {
            if (file?.Path is not { } path || path.Length > 512 || !path.Split('/').All(ValidSegment))
                throw new ClientFailure("Plugin package contains an unsafe path.");
            if (!seen.Add(path)) throw new ClientFailure("Plugin package contains duplicate paths.");
            Add(path, file.Data is null);
            for (var slash = path.IndexOf('/'); slash >= 0; slash = path.IndexOf('/', slash + 1)) Add(path[..slash], true);
        }
        return tree;

        void Add(string path, bool directory)
        {
            if (tree.TryGetValue(path, out var node) && (node.Path != path || node.Directory != directory))
                throw new ClientFailure("Plugin package contains conflicting file or folder paths.");
            tree[path] = (path, directory);
            if (tree.Count > EntryLimit * 2) throw TooMany();
        }
    }

    private static bool Strings(JsonElement value) => value.ValueKind == JsonValueKind.Array
        && value.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String && Text(item) is not null);

    private static JsonElement Value(Dictionary<string, JsonElement> fields, string key) => fields.GetValueOrDefault(key);

    private static string? OptionalText(Dictionary<string, JsonElement> fields, string key, string source) =>
        !fields.TryGetValue(key, out var value) ? null : value.ValueKind == JsonValueKind.String ? Text(value)
            : throw new ClientFailure($"{source}: {key} must be text.");

    private static Dictionary<string, JsonElement> StringMap(JsonElement json, string problem)
    {
        var fields = Object(json, problem);
        if (fields.Values.Any(value => value.ValueKind != JsonValueKind.String || Text(value) is null)) throw new ClientFailure(problem);
        return fields;
    }

    private static Dictionary<string, JsonElement> Object(JsonElement json, string problem)
    {
        if (json.ValueKind != JsonValueKind.Object) throw new ClientFailure(problem);
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        try
        {
            foreach (var property in json.EnumerateObject())
                if (!fields.TryAdd(property.Name, property.Value)) throw new ClientFailure(problem);
        }
        catch (InvalidOperationException) { throw new ClientFailure(problem); }
        return fields;
    }

    private static string? Text(JsonElement value)
    {
        try { return value.GetString(); }
        catch (InvalidOperationException) { throw new ClientFailure("Package configuration contains invalid Unicode text."); }
    }

    private static JsonDocument ReadJson(byte[] bytes, string name)
    {
        if (bytes.Length > JsonLimit) throw new ClientFailure($"{name} exceeds 256 KiB.");
        var json = bytes.AsSpan().StartsWith("\uFEFF"u8) ? bytes.AsMemory(3) : bytes.AsMemory();
        try
        {
            StrictUtf8.GetCharCount(json.Span);
            return JsonDocument.Parse(json);
        }
        catch (Exception error) when (error is JsonException or DecoderFallbackException)
        { throw new ClientFailure($"{name} must contain valid UTF-8 JSON."); }
    }

    private static ClientFailure TooLarge() => new("The expanded plugin package exceeds 32 MiB.");
    private static ClientFailure TooMany() => new("The plugin package contains too many files or folders.");
}

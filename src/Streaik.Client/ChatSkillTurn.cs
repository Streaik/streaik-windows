using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Streaik.Client;

/// <summary>The selected skill versions and archive cache for one chat turn.</summary>
public sealed partial class ChatSkillTurn
{
    public const string Activate = "activate_skill";
    public const string ReadResource = "read_skill_resource";
    private const int ResourceLimit = 128 * 1024;
    private static readonly JsonSerializerOptions CatalogJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly Dictionary<string, string> TextMime = new(StringComparer.OrdinalIgnoreCase)
    {
        ["md"] = "text/markdown", ["txt"] = "text/plain", ["csv"] = "text/csv", ["tsv"] = "text/tab-separated-values",
        ["json"] = "application/json", ["xml"] = "application/xml", ["svg"] = "image/svg+xml", ["yaml"] = "application/yaml", ["yml"] = "application/yaml",
        ["html"] = "text/html", ["css"] = "text/css", ["js"] = "text/javascript", ["ts"] = "text/typescript", ["py"] = "text/x-python", ["sh"] = "text/x-shellscript"
    };
    private static readonly Dictionary<string, string> BinaryMime = new(StringComparer.OrdinalIgnoreCase)
    {
        ["pdf"] = "application/pdf", ["png"] = "image/png", ["jpg"] = "image/jpeg", ["jpeg"] = "image/jpeg",
        ["webp"] = "image/webp", ["gif"] = "image/gif"
    };

    private sealed record Summary(string Name, string Id, string Description);
    private readonly Dictionary<string, SkillDraft> _local;
    private readonly Dictionary<string, CentralSkill> _central;
    private readonly Dictionary<string, SkillDraft> _archives = new(StringComparer.Ordinal);
    private readonly StreaikApi? _gateway;
    private readonly Dictionary<string, SkillDraft>? _hostedLocal;
    private readonly string[] _hostedCentral;

    public string? CatalogText { get; }
    internal IReadOnlyList<LocalTool> ClientTools { get; }
    internal IReadOnlyList<string> HostedProviders { get; }

    public static ChatSkillTurn? Create(SkillExecution execution, IEnumerable<LocalSkill> local, IEnumerable<CentralSkill> selectedCentral, StreaikApi? gateway,
        bool discover = false, SkillDiscoveryRanker? rank = null, bool includeConfigured = true,
        IReadOnlyDictionary<string, SkillDraft>? packaged = null)
    {
        var library = local.ToArray();
        var bundles = library.Where(skill => includeConfigured && skill.Enabled).ToDictionary(skill => $"local:{skill.Id}", skill => skill.Current.Draft, StringComparer.Ordinal);
        var central = selectedCentral.Where(skill => OpenAIShellSkills.TryCentralId(skill.Id, out _, out _)).DistinctBy(skill => skill.Id)
            .ToDictionary(skill => skill.Id, StringComparer.Ordinal);
        return !discover && bundles.Count == 0 && central.Count == 0 && packaged is not { Count: > 0 }
            ? null : new(execution, bundles, central, gateway, discover ? library : null, rank, packaged);
    }

    private ChatSkillTurn(SkillExecution execution, Dictionary<string, SkillDraft> local, Dictionary<string, CentralSkill> central, StreaikApi? gateway,
        LocalSkill[]? library, SkillDiscoveryRanker? rank, IReadOnlyDictionary<string, SkillDraft>? packaged)
    {
        var hosted = execution == SkillExecution.Hosted;
        _local = hosted ? new(StringComparer.Ordinal) : local;
        _central = hosted ? new(StringComparer.Ordinal) : central;
        // Packaged skills come from Client plugins, independently of the standalone Skills execution setting.
        if (packaged is not null)
            foreach (var (id, skill) in packaged) _local.TryAdd(id, skill);
        _gateway = gateway;
        _hostedLocal = hosted ? local : null;
        _hostedCentral = hosted ? central.Keys.ToArray() : [];
        HostedProviders = _hostedCentral.Select(id => id[..id.IndexOf('/')]).Distinct(StringComparer.Ordinal).ToArray();
        ClientTools = _local.Count == 0 && _central.Count == 0 ? [] :
        [
            Tool(Activate, "Loads the body instructions for an enabled agent skill. Use this when one of the available skills matches the current task. After activation, use read_skill_resource to load referenced bundled files by relative path.",
                "Exact skill ID from the system context or search_skills."),
            Tool(ReadResource, "Reads a bundled file from an enabled skill by relative path. Use this after activate_skill when the skill instructions reference scripts, references, or assets. Paths are relative to the skill root.",
                "Exact enabled skill ID that owns the resource. Reuse the skill_id passed to activate_skill.",
                "Relative path within the skill directory, for example references/REFERENCE.md or scripts/run.py.")
        ];
        if (ClientTools.Count > 0)
        {
            var summaries = _local.Select(pair => new Summary(pair.Value.Name, pair.Key, pair.Value.Description))
                .Concat(_central.Values.Select(skill => new Summary(skill.Name, skill.Id, skill.Description)));
            CatalogText = JsonSerializer.Serialize(new { skills = summaries.Select(skill => new { name = skill.Name, skill_id = skill.Id, description = skill.Description }) }, CatalogJson);
        }
        if (library is not null) ClientTools = [.. ClientTools, .. DiscoverTools(library, rank)];
    }

    internal bool UsesGateway(StreaikApi gateway) => _hostedLocal is null && _local.Count == 0 && _central.Count == 0 || ReferenceEquals(gateway, _gateway);

    internal async Task<JsonArray?> PrepareHostedAsync(CancellationToken ct)
    {
        if (_hostedLocal is null) return null;
        var list = new JsonArray();
        foreach (var skill in _hostedLocal.Values) list.Add(await OpenAIShellSkills.InlineLocalAsync(skill, ct));
        foreach (var id in _hostedCentral) list.Add(OpenAIShellSkills.Reference(id));
        ct.ThrowIfCancellationRequested();
        return list;
    }

    private LocalTool Tool(string name, string description, string idDescription, string? pathDescription = null)
    {
        var properties = new Dictionary<string, object> { ["skill_id"] = new { type = "string", description = idDescription } };
        if (pathDescription is not null) properties["path"] = new { type = "string", description = pathDescription };
        return new(name, description, JsonSerializer.SerializeToElement(new { type = "object", properties, required = properties.Keys }),
            (input, _, ct) => ResolveAsync(name, input, ct))
        {
            ReturnsToolContent = true,
            ReplayScope = input => PortableConversations.String(input, "skill_id") is { } id && (_local.ContainsKey(id) || _central.ContainsKey(id))
        };
    }

    private async ValueTask<object> ResolveAsync(string tool, JsonElement args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var id = PortableConversations.String(args, "skill_id");
        if (string.IsNullOrWhiteSpace(id)) return Error("Missing skill_id. Pass the exact enabled skill ID.");
        if (!_local.TryGetValue(id, out var skill) && !_archives.TryGetValue(id, out skill))
        {
            if (!_central.ContainsKey(id)) return Error($"Skill \"{id[..Math.Min(id.Length, 256)]}\" is not enabled.");
            if (tool != Activate) return Error($"Call activate_skill with skill_id \"{id}\" in this turn before reading its resources.");
            try
            {
                skill = await _gateway!.ReadSkillManifestAsync(id, null, ct);
                _archives.Add(id, skill);
            }
            catch (Exception error) when (error is ClientFailure or IOException or HttpRequestException or OperationCanceledException)
            {
                ct.ThrowIfCancellationRequested();
                return Error($"Could not open the archive for skill \"{id}\".");
            }
        }

        return FormatSkill(tool == Activate, id, skill, args, ReadResource);
    }

    private static object FormatSkill(bool activate, string id, SkillDraft skill, JsonElement args, string readName)
    {
        var skillName = skill.Name;
        if (activate)
        {
            var resourcePaths = skill.Files.Select(file => file.Path).Order(StringComparer.Create(System.Globalization.CultureInfo.GetCultureInfo("en"), false)).ToArray();
            var resourcesXml = resourcePaths.Length == 0 ? "<skill_resources />" :
                string.Join('\n', resourcePaths.Select(path => $"  <file>{Xml(path)}</file>").Prepend("<skill_resources>").Append("</skill_resources>"));
            var text = $"<skill_content skill_id=\"{Xml(id)}\" name=\"{Xml(skillName)}\">\n{skill.Instructions}\n\n"
                + $"Use {readName} with this skill_id and a relative path from the resource list when you need bundled files referenced by the instructions.\n"
                + resourcesXml + "\n</skill_content>";
            return Result(new { skill = new { id, skill_id = id, name = skillName, description = skill.Description, resourcePaths, instructions = skill.Instructions } }, Text(text));
        }

        var path = PortableConversations.String(args, "path");
        if (string.IsNullOrWhiteSpace(path)) return Error("Missing path. Provide a relative path inside the skill directory.");
        if (path.Length > 512 || path.Any(c => c is '\\' or ':' or <= '\u001f' or '\u007f')
            || path.Split('/').Any(segment => string.IsNullOrWhiteSpace(segment) || segment is "." or ".."))
            return Error("Use a safe path relative to the skill folder.");
        var file = skill.Files.FirstOrDefault(file => file.Path == path);
        if (file is null) return Error($"Resource \"{path}\" was not found in skill \"{skillName}\".");
        if (file.Data.Length > ResourceLimit) return Error("This resource exceeds the chat tool limit (128 KiB). It is available in the skill ZIP.");

        var ext = path[(path.LastIndexOf('.') + 1)..];
        string? body = null;
        if (TextMime.TryGetValue(ext, out var mimeType)) body = WithoutBom(Encoding.UTF8.GetString(file.Data));
        else if (!BinaryMime.TryGetValue(ext, out mimeType))
        {
            mimeType = "application/octet-stream";
            try
            {
                var value = WithoutBom(StrictUtf8.GetString(file.Data));
                if (!value.Contains('\0')) { body = value; mimeType = "text/plain"; }
            }
            catch (DecoderFallbackException) { /* Keep binary data as a resource. */ }
        }
        if (body is not null)
            return Result(new { skillResource = new { skillName, path, mimeType, text = body } },
                Text($"<skill_resource skill_id=\"{Xml(id)}\" name=\"{Xml(skillName)}\" path=\"{Xml(path)}\" mimeType=\"{Xml(mimeType)}\">\n{body}\n</skill_resource>"));

        var uri = $"skill://{EncodeComponent(id)}/{string.Join('/', path.Split('/').Select(EncodeComponent))}";
        return Result(new { skillResource = new { skillName, path, mimeType, encoding = "base64" } },
            Text($"Binary skill resource {path} from skill {skillName}. mimeType={mimeType}."),
            new { type = "resource", resource = new { uri, mimeType, blob = Convert.ToBase64String(file.Data) } });
    }

    private static string WithoutBom(string text) => text.StartsWith('\uFEFF') ? text[1..] : text;
    private static string EncodeComponent(string value) => Uri.EscapeDataString(value)
        .Replace("%21", "!").Replace("%27", "'").Replace("%28", "(").Replace("%29", ")").Replace("%2A", "*");
    private static string Xml(string value) => value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
    private static object Text(string text) => new { type = "text", text };
    private static object Error(string text) => new { isError = true, content = new[] { Text(text) } };
    private static object Result(object structuredContent, params object[] content) => new { isError = false, structuredContent, content };
}

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using static Streaik.Client.McpCatalog;

namespace Streaik.Client;

public enum McpExecution { Client, Hosted, Provider }
public sealed record HostedToolOptions(string[]? AllowedCallers = null, bool? DeferLoading = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Async = false)
{
    internal static HostedToolOptions FromAgent(JsonElement tool) => new(
        Get(tool, "allowed_callers") is { ValueKind: JsonValueKind.Array } callers
            ? callers.EnumerateArray().Where(caller => caller.ValueKind == JsonValueKind.String).Select(caller => caller.GetString()!).ToArray() : null,
        Get(tool, "defer_loading") is { ValueKind: JsonValueKind.True or JsonValueKind.False } defer ? defer.GetBoolean() : null,
        Get(tool, "async").ValueKind == JsonValueKind.True);

    internal JsonObject ToWire(bool allowAsync = false)
    {
        var options = new JsonObject();
        var callers = AllowedCallers?.Where(caller => caller is "direct" or "programmatic").Distinct(StringComparer.Ordinal).ToArray();
        if (callers is { Length: > 0 }) options["allowed_callers"] = JsonSerializer.SerializeToNode(callers);
        if (DeferLoading is { } defer) options["defer_loading"] = defer;
        if (allowAsync && Async) options["async"] = true;
        return options;
    }
}

public sealed record DateTimeToolSettings(bool Enabled = false, bool Hosted = false)
{
    public HostedToolOptions? ToolOptions { get; init; }
    public string? RequireApproval { get; init; }
    public bool IsActiveOn(ChatTarget target) => Enabled && (target == ChatTarget.Gateway || target == ChatTarget.Direct && !Hosted);

    public static DateTimeToolSettings ForAgent(AppAgentDefinition? agent) =>
        ChatMcpSettings.AgentTool(agent, "date_time") is { } clock && ChatMcpSettings.AllowsChatCaller(clock)
        ? new(true, PortableConversations.String(clock, "execution") == "server")
        {
            ToolOptions = HostedToolOptions.FromAgent(clock), RequireApproval = ChatMcpSettings.HostedApproval(PortableConversations.String(clock, "require_approval"))
        } : new();
}

public sealed record McpSearchSettings(bool Enabled = false, bool Hosted = false, string? Model = null)
{
    public HostedToolOptions? ToolOptions { get; init; }
    public string? RequireApproval { get; init; }
    public static McpSearchSettings SkillDiscoveryForAgent(AppAgentDefinition? agent) => ForAgent(agent, "skill_discovery");

    internal static McpSearchSettings ForAgent(AppAgentDefinition? agent, string type) =>
        ChatMcpSettings.AgentTool(agent, type) is { } tool && ChatMcpSettings.AllowsChatCaller(tool)
            ? new(true, String(tool, "execution") == "server", String(tool, "model"))
            {
                ToolOptions = HostedToolOptions.FromAgent(tool),
                RequireApproval = ChatMcpSettings.HostedApproval(String(tool, "require_approval"))
            } : new();
}
public sealed record McpServerOptions(string[]? AllowedTools = null, bool ReadOnly = false, string? Approval = null,
    string[]? AllowedCallers = null, bool? DeferLoading = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Async = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] McpServerCapabilities? Capabilities = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] McpExecution? Execution = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Elicitation = null)
{
    public bool FormElicitation(bool fallback) => Elicitation ?? (Capabilities?.Elicitation?.Form is { Count: 0 } || fallback);
    public bool AllowsHostedForm(bool hostedWait) => !hostedWait &&
        (AllowedCallers is not { Length: > 0 } || AllowedCallers.Contains("direct") && !AllowedCallers.Contains("programmatic"));
}
public sealed record McpServerCapabilities(McpElicitationCapabilities? Elicitation)
{
    public static McpServerCapabilities FormOnly() => new(new McpElicitationCapabilities(new JsonObject()));
}
public sealed record McpElicitationCapabilities(JsonObject? Form);
public sealed record WaitToolSettings(bool Enabled = false, bool Hosted = false);
public sealed record ResourceReadSettings(bool Enabled = false, string Execution = "client")
{
    public const string Kind = "resource_read";
    public bool Allows(string execution) => Enabled && Execution == execution;
    public static ResourceReadSettings ForAgent(AppAgentDefinition? agent) =>
        ChatMcpSettings.AgentTool(agent, Kind) is { } descriptor && !descriptor.TryGetProperty("enabled", out _)
            ? new(true, NormalizeExecution(String(descriptor, "execution"))) : new();

    internal static string NormalizeExecution(string? value) => value == "server" ? "server" : "client";
}

public sealed record McpToolOptions(string? Method = null, bool Search = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Async = false);
public sealed record ChatMcpSettings
{
    public const int MinToolTimeoutMinutes = 1, MaxToolTimeoutMinutes = 60, DefaultToolTimeoutMinutes = 5;

    public McpExecution Execution { get; init; }
    public bool FormElicitation { get; init; } = true;
    public int ToolTimeoutMinutes { get; init; } = DefaultToolTimeoutMinutes;
    public bool ResetTimeoutOnProgress { get; init; } = true;
    public WaitToolSettings Wait { get; init; } = new();
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ResourceReadSettings? FileRead { get; init; }

    public ResourceReadSettings FileReadPreference(bool legacy) => FileRead is { } saved
        ? saved with { Execution = ResourceReadSettings.NormalizeExecution(saved.Execution) } : new(legacy);

    public static ResourceReadSettings AgentFileRead(AppAgentDefinition? agent) =>
        AgentTool(agent, ChatAttachments.FileReadKind) is { } tool && !tool.TryGetProperty("enabled", out _)
            ? new(true, ResourceReadSettings.NormalizeExecution(String(tool, "execution"))) : new();
    // Missing preferences inherit; an explicitly saved disabled tool does not.
    [JsonInclude, JsonPropertyName("dateTime"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    private DateTimeToolSettings? SavedDateTime { get; init; }
    [JsonInclude, JsonPropertyName("toolSearch"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    private McpSearchSettings? SavedToolSearch { get; init; }
    [JsonInclude, JsonPropertyName("resourceSearch"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    private McpSearchSettings? SavedResourceSearch { get; init; }
    [JsonInclude, JsonPropertyName("resourceRead"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    private ResourceReadSettings? SavedResourceRead { get; init; }
    [JsonInclude, JsonPropertyName("skillDiscovery"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    private McpSearchSettings? SavedSkillDiscovery { get; init; }
    [JsonIgnore] public DateTimeToolSettings DateTime { get => SavedDateTime ?? new(); init => SavedDateTime = value; }
    [JsonIgnore] public McpSearchSettings ToolSearch { get => SavedToolSearch ?? new(); init => SavedToolSearch = value; }
    [JsonIgnore] public McpSearchSettings ResourceSearch { get => SavedResourceSearch ?? new(); init => SavedResourceSearch = value; }
    [JsonIgnore] public ResourceReadSettings ResourceRead { get => SavedResourceRead ?? new(); init => SavedResourceRead = value; }
    [JsonIgnore] public McpSearchSettings SkillDiscovery { get => SavedSkillDiscovery ?? new(); init => SavedSkillDiscovery = value; }
    public Dictionary<string, McpServerOptions> Servers { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, McpToolOptions> Tools { get; init; } = new(StringComparer.Ordinal);
    public bool UseNamespaces { get; init; }

    internal static string? HostedApproval(string? value) => value is "always" or "never" ? value : null;

    internal static JsonElement? AgentTool(AppAgentDefinition? agent, string type) =>
        agent?.Extra?.GetValueOrDefault("tools") is { ValueKind: JsonValueKind.Array } tools &&
        tools.EnumerateArray().FirstOrDefault(tool => String(tool, "type") == type) is { ValueKind: JsonValueKind.Object } descriptor ? descriptor : null;

    internal static bool AllowsChatCaller(JsonElement tool) => String(tool, "execution") == "server" ||
        PortableConversations.Value(tool, "allowed_callers") is not { ValueKind: JsonValueKind.Array } callers ||
        callers.EnumerateArray().Any(caller => caller.ValueKind == JsonValueKind.String && caller.ValueEquals("direct"));

    public ChatMcpSettings WithAgentDefaults(AppAgentDefinition? agent) => agent is null ? this : this with
    {
        DateTime = SavedDateTime ?? DateTimeToolSettings.ForAgent(agent),
        ToolSearch = SavedToolSearch ?? McpSearchSettings.ForAgent(agent, "tool_search"),
        ResourceSearch = SavedResourceSearch ?? McpSearchSettings.ForAgent(agent, "resource_search"),
        ResourceRead = SavedResourceRead ?? ResourceReadSettings.ForAgent(agent),
        SkillDiscovery = SavedSkillDiscovery ?? McpSearchSettings.SkillDiscoveryForAgent(agent)
    };

    internal ChatMcpSettings Normalized() => this with
    {
        Execution = Enum.IsDefined(Execution) ? Execution : McpExecution.Client,
        ToolTimeoutMinutes = Math.Clamp(ToolTimeoutMinutes, MinToolTimeoutMinutes, MaxToolTimeoutMinutes),
        SavedDateTime = SavedDateTime is { } clock ? clock with { RequireApproval = HostedApproval(clock.RequireApproval) } : null,
        Wait = Wait ?? new(),
        SavedToolSearch = SavedToolSearch is { } tools ? tools with { RequireApproval = null } : null,
        SavedResourceSearch = SavedResourceSearch is { } resources ? resources with { RequireApproval = HostedApproval(resources.RequireApproval) } : null,
        SavedResourceRead = SavedResourceRead is { } read ? read with { Execution = ResourceReadSettings.NormalizeExecution(read.Execution) } : null,
        SavedSkillDiscovery = SavedSkillDiscovery is { } skills ? skills with { RequireApproval = HostedApproval(skills.RequireApproval) } : null,
        Servers = (Servers ?? []).Where(pair => (Endpoint(pair.Key) is not null || IsPluginServerKey(pair.Key)) && pair.Value is not null).Take(64)
            .ToDictionary(pair => pair.Key, pair => pair.Value with
            {
                AllowedTools = pair.Value.AllowedTools?.Where(name => name is { Length: > 0 and <= 256 } &&
                    name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')).Distinct(StringComparer.Ordinal).Take(64).ToArray(),
                Approval = pair.Value.Approval is "always" or "never" ? pair.Value.Approval : null,
                Execution = pair.Value.Execution is { } mode && Enum.IsDefined(mode) ? mode : null,
                AllowedCallers = pair.Value.AllowedCallers?.Where(name => name is "direct" or "programmatic").Distinct().ToArray()
            }, StringComparer.Ordinal),
        Tools = (Tools ?? []).Where(pair => pair.Key is { Length: > 0 and <= 64 } && pair.Value is { } options &&
            (options.Method is "direct" or "programmatic" or "both" || options.Search || options.Async)).Take(1024).ToDictionary(pair => pair.Key, pair => pair.Value with
            { Method = pair.Value.Method is "direct" or "programmatic" or "both" ? pair.Value.Method : null }, StringComparer.Ordinal)
    };

    public static bool IsPluginServerKey(string key) => key.StartsWith("plugin:", StringComparison.Ordinal) && Guid.TryParseExact(key.AsSpan(7), "N", out _);

    public McpExecution ForRoute(ChatTarget target, ChatProtocol protocol, McpServer server, bool fromPlugin = false)
    {
        var execution = Servers.GetValueOrDefault(ChatMcpServer.OptionsKey(server, fromPlugin))?.Execution ?? Execution;
        return target == ChatTarget.Gateway && ChatMcpTurn.SupportsRemoteExecution(server) &&
            (execution == McpExecution.Hosted || execution == McpExecution.Provider && ProviderSupported(protocol)) ? execution : McpExecution.Client;
    }
    public static bool ProviderSupported(ChatProtocol protocol) => protocol is ChatProtocol.ApiChat or ChatProtocol.Responses;

    public static (bool Method, bool Search, bool Namespaces) ToolOptionsSupported(ChatProtocol protocol, string? model)
    {
        var provider = model?.Split('/', 2)[0];
        return (provider, protocol) switch
        {
            ("openai", ChatProtocol.ApiChat or ChatProtocol.Responses) => (true, false, true),
            ("anthropic", ChatProtocol.ApiChat or ChatProtocol.Messages) => (true, true, false),
            _ => (false, false, false)
        };
    }
}

public sealed record ChatMcpServer(McpServer Server, McpChatDiscovery? Discovery, McpChatConnection Connection,
    Func<CancellationToken, Task<IReadOnlyDictionary<string, string>>> Headers)
{
    public bool FromPlugin { get; init; }
    public string SettingsKey => OptionsKey(Server, FromPlugin);
    public bool ClientDiscoveryFailed { get; init; }
    public static string OptionsKey(McpServer server, bool fromPlugin) => fromPlugin ? $"plugin:{server.Id:N}" : server.Remote.Endpoint;
}

/// <summary>One projection for request construction and the Context preview. Credentials are resolved only during serialization.</summary>
public sealed class ChatMcpTurn
{
    public const string ReadName = "read_resource", ClientReadName = "client_read_resource", ResourceSearchName = "client_resource_search";
    public const string ToolSearchName = "client_tool_search";
    public const string LocalNamespace = "local";
    public static string? ToolNamespace(LocalTool tool) => tool.Name == ToolSearchName ? null : tool.Namespace ?? LocalNamespace;
    public static string ToolSettingsName(string name) => name == ClientReadName ? ReadName : name;
    public static string ToolSettingsName(LocalTool tool) => tool.SettingsKey ?? ToolSettingsName(tool.Name);
    private readonly ChatMcpSettings _settings;
    private readonly List<(string Type, JsonObject Options, ChatMcpServer? Server)> _hosted = [];
    public IReadOnlyList<LocalTool> Tools { get; }
    public IReadOnlyList<Streaik.Tools.McpContextBlock> McpContext { get; } = [];
    public string? ResourceInstructions { get; }
    public IReadOnlyList<string> SearchProviders => _hosted.Where(item => item.Options["model"] is not null &&
        (item.Type != "resource_search" || _settings.ResourceRead.Allows("server")))
        .Select(item => ChatDecisions.QualifiedProvider(item.Options["model"]!.GetValue<string>())).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
    public JsonElement[] HostedPreview => _hosted.Where(Executable).Select(item => JsonSerializer.SerializeToElement(new { type = item.Type, options = item.Options })).ToArray();
    public bool HasTools => Tools.Count > 0 || _hosted.Any(Executable);
    public Func<string, JsonElement, bool>? ResourceReplayScope { get; }
    internal bool HasHosted => _hosted.Any(entry => Executable(entry) && !entry.Options.ContainsKey("execution"));
    internal bool HasHostedToolSearch => _hosted.Any(entry => entry.Type == "tool_search");
    internal bool DiscoversSkills => _hosted.Any(entry => entry.Type == "skill_discovery");
    internal bool ClientWaitEnabled => _settings.Wait is { Enabled: true, Hosted: false };
    internal bool AsyncEnabled(string name) => _settings.Tools.GetValueOrDefault(
        Tools.FirstOrDefault(tool => tool.Name == name) is { } tool ? ToolSettingsName(tool) : ToolSettingsName(name)) is { Async: true, Method: null or "direct" };

    private bool Executable((string Type, JsonObject Options, ChatMcpServer? Server) item) => item.Type != ResourceReadSettings.Kind &&
        (item.Type != "resource_search" || _settings.ResourceRead.Allows("server"));

    public static bool SupportsRemoteExecution(McpServer server) => Endpoint(server.Remote.Endpoint) is { Scheme: "https", IsLoopback: false };

    public static ChatMcpServer[] ConnectedServers(ChatTarget target, ChatProtocol protocol, ChatMcpSettings settings, IEnumerable<ChatMcpServer> selected) =>
        target is ChatTarget.Gateway or ChatTarget.Direct
            ? selected.Where(entry => ExecutionFor(target, protocol, settings, entry) != McpExecution.Client || entry.Discovery is not null)
                .DistinctBy(entry => entry.SettingsKey, StringComparer.Ordinal).Take(16).ToArray()
            : [];

    private static McpExecution ExecutionFor(ChatTarget target, ChatProtocol protocol, ChatMcpSettings settings, ChatMcpServer entry) =>
        settings.ForRoute(target, protocol, entry.Server, entry.FromPlugin);

    private static (ChatMcpServer[] Client, (ChatMcpServer Entry, McpExecution Mode)[] Remote) Partition(
        ChatTarget target, ChatProtocol protocol, ChatMcpSettings settings, IEnumerable<ChatMcpServer> selected)
    {
        var entries = ConnectedServers(target, protocol, settings, selected)
            .Select(entry => (Entry: entry, Mode: ExecutionFor(target, protocol, settings, entry))).ToArray();
        return (entries.Where(entry => entry.Mode == McpExecution.Client).Select(entry => entry.Entry).ToArray(),
            entries.Where(entry => entry.Mode != McpExecution.Client).ToArray());
    }

    public static (bool ToolSearch, bool ResourceSearch) SearchAvailability(ChatTarget target, ChatProtocol protocol,
        ChatMcpSettings settings, IEnumerable<ChatMcpServer> selected, IReadOnlyList<LocalTool>? localTools = null, ChatSkillTurn? skills = null)
    {
        settings = ForSearchRoute(target, settings);
        var (client, remote) = Partition(target, protocol, settings, selected);
        return SearchAvailability(target, settings, client, remote, ClientTools(target, protocol, localTools, skills));
    }

    private static ChatMcpSettings ForSearchRoute(ChatTarget target, ChatMcpSettings settings) => target == ChatTarget.Direct
        ? settings with { ToolSearch = settings.ToolSearch with { Hosted = false }, ResourceSearch = settings.ResourceSearch with { Hosted = false } }
        : settings;

    private static IEnumerable<LocalTool> ClientTools(ChatTarget target, ChatProtocol protocol, IReadOnlyList<LocalTool>? localTools, ChatSkillTurn? skills) =>
        LocalPlugins.ForRoute(localTools ?? [], target, protocol).Concat(skills?.ClientTools ?? []);

    private static (bool ToolSearch, bool ResourceSearch) SearchAvailability(ChatTarget target, ChatMcpSettings settings,
        ChatMcpServer[] client, (ChatMcpServer Entry, McpExecution Mode)[] remote, IEnumerable<LocalTool> localTools)
    {
        var hostToolSearch = target == ChatTarget.Gateway && settings.ToolSearch.Hosted;
        var hostResourceSearch = target == ChatTarget.Gateway && settings.ResourceSearch.Hosted;
        var resourceSearch = hostResourceSearch ? settings.ResourceRead.Allows("server") && remote.Any(entry => entry.Mode == McpExecution.Hosted)
            : settings.ResourceRead.Allows("client") && client.Any(entry => HasAssistantResources(entry.Discovery));
        var deferredHostedTool = settings.DateTime is { Enabled: true, Hosted: true, ToolOptions.DeferLoading: true } ||
            settings.SkillDiscovery is { Enabled: true, Hosted: true, ToolOptions.DeferLoading: true } ||
            hostResourceSearch && resourceSearch && settings.ResourceSearch is { Enabled: true, ToolOptions.DeferLoading: true };
        bool Deferred(LocalTool tool) => settings.Tools.GetValueOrDefault(tool.Name)?.Search == true;
        var deferredLocalTool = !hostToolSearch && (localTools.Any(Deferred) ||
            settings.DateTime is { Enabled: true, Hosted: false } && Deferred(LocalPlugins.CurrentDateTime) ||
            settings.ResourceRead.Allows("client") && (resourceSearch && settings.ResourceSearch.Enabled && settings.Tools.GetValueOrDefault(ResourceSearchName)?.Search == true ||
                client.Any(entry => entry.Discovery?.HasResources == true) && settings.Tools.GetValueOrDefault(ReadName)?.Search == true));
        var toolSearch = hostToolSearch ? remote.Any(entry => entry.Mode == McpExecution.Hosted && ServerOptions(settings, entry.Entry) is
            { DeferLoading: true, AllowedTools: not { Length: 0 } }) : client.Any(entry => entry.Discovery!.Tools.Any(tool =>
            AllowsTool(ServerOptions(settings, entry), tool) && settings.Tools.GetValueOrDefault(ToolName(entry.Server, tool.Name))?.Search == true));
        return (toolSearch || hostToolSearch && deferredHostedTool || deferredLocalTool, resourceSearch);
    }

    private static string ReadToolName((ChatMcpServer Entry, McpExecution Mode)[] remote) =>
        remote.Any(entry => entry.Mode == McpExecution.Hosted) ? ClientReadName : ReadName;

    public ChatMcpTurn(ChatTarget target, ChatProtocol protocol, ChatMcpSettings value, IEnumerable<ChatMcpServer> selected,
        Func<bool, string?, string, JsonElement, CancellationToken, Task<JsonElement?>>? search = null, IReadOnlyList<LocalTool>? localTools = null,
        ChatSkillTurn? skills = null, bool hostedPlugins = false,
        Func<ProviderInputForm, CancellationToken, Task<ProviderInputAnswer>>? elicit = null)
    {
        var tools = new List<LocalTool>();
        value = ForSearchRoute(target, value);
        _settings = value;
        Tools = tools;
        if (target is not (ChatTarget.Gateway or ChatTarget.Direct)) return;
        var hostedWait = target == ChatTarget.Gateway && protocol is ChatProtocol.ApiChat or ChatProtocol.Messages or ChatProtocol.Responses
            && value.Wait is { Enabled: true, Hosted: true };
        if (hostedWait) _hosted.Add(("wait", new(), null));
        tools.AddRange(ClientTools(target, protocol, localTools, skills));
        if (value.DateTime.IsActiveOn(target))
        {
            if (!value.DateTime.Hosted) tools.Add(LocalPlugins.CurrentDateTime);
            else _hosted.Add(("date_time", BuiltInOptions(value.DateTime.ToolOptions, value.DateTime.RequireApproval, hostedWait), null));
        }
        if (value.SkillDiscovery is { Enabled: true, Hosted: true } && target == ChatTarget.Gateway)
            AddSearch("skill_discovery", value.SkillDiscovery);
        var (client, remoteServers) = Partition(target, protocol, value, selected);
        var hasHostedMcp = remoteServers.Any(entry => entry.Mode == McpExecution.Hosted);
        var available = SearchAvailability(target, value, client, remoteServers, tools);
        var searchTools = available.ToolSearch && value.ToolSearch.Enabled;
        var searchResources = available.ResourceSearch && value.ResourceSearch is { Enabled: true, Hosted: false };
        if (target == ChatTarget.Gateway && value.ResourceRead.Allows("server") && (hostedPlugins || hasHostedMcp))
            _hosted.Add((ResourceReadSettings.Kind, new(), null));
        if (remoteServers.Length != 0)
        {
            var labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (entry, mode) in remoteServers)
            {
                var hosted = mode == McpExecution.Hosted;
                var server = entry.Server;
                var label = hosted ? server.Title : Regex.Replace(server.Listing?.Name ?? server.Id.ToString("N"), "[^A-Za-z0-9_-]+", "_");
                if (!hosted && (label.Length == 0 || !char.IsAsciiLetter(label[0]))) label = "mcp_" + label;
                if (!hosted && label.Length > 54) label = label[..54];
                var unique = label;
                for (int i = 2; !labels.Add(unique); i++) unique = hosted ? $"{label} ({i})" : $"{label}_{i}";
                var options = new JsonObject { ["server_label"] = unique, ["server_url"] = server.Remote.Endpoint };
                var config = ServerOptions(value, entry);
                var names = config.AllowedTools is null ? null : JsonSerializer.SerializeToNode(config.AllowedTools);
                if (config.ReadOnly)
                {
                    var filter = new JsonObject { ["read_only"] = true };
                    if (names is not null) filter["tool_names"] = names;
                    options["allowed_tools"] = filter;
                }
                else if (names is not null) options["allowed_tools"] = names;
                if (config.Approval is "always" or "never" && ChatMcpSettings.ProviderSupported(protocol)) options["require_approval"] = config.Approval;
                if (!hosted) options["execution"] = "server";
                else
                {
                    if (config.AllowedCallers is { Length: > 0 } callers) options["allowed_callers"] = JsonSerializer.SerializeToNode(callers);
                    if (config.DeferLoading is { } defer) options["defer_loading"] = defer;
                    if (config.AllowsHostedForm(hostedWait) && config.FormElicitation(value.FormElicitation))
                        options["capabilities"] = JsonSerializer.SerializeToNode(McpServerCapabilities.FormOnly(), PortableConversations.Json);
                    else if (hostedWait && config.Async) options["async"] = true;
                }
                _hosted.Add(("mcp", options, entry));
            }
        }

        if (searchTools && value.ToolSearch.Hosted) AddSearch("tool_search", value.ToolSearch);
        // Keep the descriptor in the approval binding for already-completed results; the policy makes it dormant on the gateway.
        if (hasHostedMcp && value.ResourceSearch is { Enabled: true, Hosted: true }) AddSearch("resource_search", value.ResourceSearch);
        var remoteTools = client.Where(entry => entry.Discovery is not null).SelectMany(entry => entry.Discovery!.Tools
            .Where(remote => AllowsTool(ServerOptions(value, entry), remote)).Select(remote => (Entry: entry, Remote: remote,
                Key: new Streaik.Tools.McpToolNames.Key($"{entry.Server.Id:D}\n{entry.Server.Remote.Endpoint}", remote.Name))))
            .DistinctBy(item => item.Key).ToArray();
        var namesByTool = Streaik.Tools.McpToolNames.Allocate(remoteTools.Select(item =>
            new Streaik.Tools.McpToolNames.Candidate(item.Key, item.Entry.Server.Title, item.Entry.Server.Remote.Endpoint)),
            tools.Select(tool => tool.Name).Concat([ReadName, ClientReadName, ResourceSearchName, ToolSearchName, "wait", "async_wait",
                "ai_input_required", "apply_patch", "str_replace_editor", "str_replace_based_edit_tool", MemoryTools.Name,
                .. MemoryTools.Plugin.Tools.Select(tool => tool.Name)]));
        foreach (var (entry, remote, key) in remoteTools)
        {
            var config = ServerOptions(value, entry);
            tools.Add(new(namesByTool[key], remote.Description ?? "", remote.Schema,
                async (input, _, ct) => await entry.Connection.CallAsync(remote.Name, input, ct,
                    config.FormElicitation(value.FormElicitation) ? elicit : null, value.ToolTimeoutMinutes, value.ResetTimeoutOnProgress))
            {
                ReturnsToolContent = true, RequiresReview = entry.FromPlugin || Get(remote.Annotations, "readOnlyHint").ValueKind != JsonValueKind.True,
                Source = entry.Server.Title, DisplayName = remote.Title ?? remote.Name, SettingsKey = ToolName(entry.Server, remote.Name),
                Namespace = $"mcp_{entry.Server.Id:N}", OutputSchema = remote.OutputSchema
            });
        }
        var readName = ReadToolName(remoteServers);
        var resourceServers = client.Where(entry => entry.Discovery?.HasResources == true).ToDictionary(entry => Id(entry.Server), StringComparer.Ordinal);
        var catalogBudget = 64 * 1024;
        var includeCatalog = value.ResourceRead.Allows("client") && !searchResources;
        McpContext = client.Select(entry =>
        {
            var discovery = entry.Discovery!;
            var context = discovery.Context ?? new Streaik.Tools.McpContextBlock(new(null,
                Streaik.Tools.McpContextBlock.Text(entry.Server.Title, 160), null, null,
                Streaik.Tools.McpContextBlock.Url(entry.Server.Remote.Endpoint), null, ServerId: Id(entry.Server)), null);
            if (!includeCatalog || !discovery.HasResources) return context;
            var resources = Streaik.Tools.McpContextBlock.TakeCatalog(Visible(discovery.Resources), ref catalogBudget);
            var templates = Streaik.Tools.McpContextBlock.TakeCatalog(Visible(discovery.Templates), ref catalogBudget);
            return context with { Resources = resources, ResourceTemplates = templates, ReadTool = resources is null && templates is null ? null : readName };
        }).ToArray();
        if (searchTools && !value.ToolSearch.Hosted) AddClientToolSearch();
        if (resourceServers.Count == 0) return;
        // A previous client read may use either name. If the gateway now owns read_resource, don't replay it as a client function.
        var hostedOwnsRead = (hostedPlugins || hasHostedMcp) && value.ResourceRead.Allows("server");
        var replaySearch = value.ResourceSearch is { Enabled: true, Hosted: false } &&
            resourceServers.Values.Any(entry => entry.Discovery?.ResourcesDeferred == true || HasAssistantResources(entry.Discovery));
        ResourceReplayScope = (name, input) => ResourceServer(input) is not null && (name == ClientReadName ||
            name == ReadName && !hostedOwnsRead || name == ResourceSearchName && replaySearch);
        if (!value.ResourceRead.Allows("client")) return;
        if (searchResources)
        {
            ResourceInstructions = $"Use {ResourceSearchName} to find resources and templates, and {readName} to fetch selected content. Connected MCP servers (metadata only): " +
                JsonSerializer.Serialize(resourceServers.Where(pair => HasAssistantResources(pair.Value.Discovery))
                    .Select(pair => new { serverId = pair.Key, title = pair.Value.Server.Title }));
            tools.Add(new(ResourceSearchName, "Search a connected MCP server’s resource catalog.", Schema(new { serverId = TextField, query = TextField }, ["serverId", "query"]),
                async (input, _, ct) =>
                {
                    var entry = FindServer(input);
                    var goal = String(input, "query", 4096) is { Length: > 0 } query ? query : throw new ClientFailure("Enter a resource search query.");
                    var resources = Visible(entry.Discovery!.Resources); var templates = Visible(entry.Discovery.Templates);
                    var matching = search is null ? null : await search(true, value.ResourceSearch.Model, goal,
                        JsonSerializer.SerializeToElement(new { resources, resourceTemplates = templates }), ct);
                    return new { serverId = Id(entry.Server), resources = Match(resources, item => String(item, "uri", 8192)!, item => item.GetRawText(), goal, matching, "selectedResourceUris", 20),
                        resourceTemplates = Match(templates, item => String(item, "uriTemplate", 8192)!, item => item.GetRawText(), goal, matching, "selectedResourceTemplateUriTemplates", 20) };
                }) { ValidateOwnInput = true, ReplayScope = input => ResourceServer(input) is not null });
        }
        tools.Add(new(readName, "Read a resource from a connected MCP server using its exact URI.", Schema(new
        { serverId = TextField, uri = TextField, cursor = new { type = "string", maxLength = 4096 }, limit = new { type = "integer", minimum = 1, maximum = 1000 } }, ["serverId", "uri"]),
            async (input, _, ct) =>
            {
                var entry = FindServer(input);
                var uri = String(input, "uri", 8192);
                if (!McpChatConnection.ResourceUri(uri)) throw new ClientFailure("Use an absolute MCP resource URI.");
                if (entry.Discovery!.Resources.Any(item => String(item, "uri", 8192) == uri && !AssistantVisible(item)))
                    throw new ClientFailure("This resource is not available to the assistant.");
                var cursor = String(input, "cursor", 4096);
                if (Get(input, "cursor").ValueKind != JsonValueKind.Undefined && (string.IsNullOrWhiteSpace(cursor) || cursor.Any(char.IsControl)))
                    throw new ClientFailure("Invalid resource cursor.");
                int? limit = null;
                if (Get(input, "limit") is { ValueKind: not JsonValueKind.Undefined } count)
                {
                    if (count.ValueKind != JsonValueKind.Number || !count.TryGetInt32(out var n) || n is < 1 or > 1000) throw new ClientFailure("Invalid resource limit.");
                    limit = n;
                }
                var config = ServerOptions(value, entry);
                return await entry.Connection.ReadAsync(uri!, cursor, limit, ct, config.FormElicitation(value.FormElicitation) ? elicit : null);
            }) { ReturnsToolContent = true, ReplayScope = input => ResourceServer(input) is not null, Source = "MCP" });

        ChatMcpServer? ResourceServer(JsonElement input) => resourceServers.GetValueOrDefault(String(input, "serverId", 40) ?? "");
        ChatMcpServer FindServer(JsonElement input) => ResourceServer(input) ?? throw new ClientFailure("Choose a connected MCP resource server.");
        void AddClientToolSearch()
        {
            tools.Add(new(ToolSearchName, "Find callable tools for a goal.", Schema(new { goal = TextField }, ["goal"]), async (input, _, ct) =>
            {
                var goal = Goal(input);
                var catalog = tools.Where(tool => tool.Name != ToolSearchName).Select(tool => new
                    { name = tool.Name, title = tool.DisplayName, description = Crop(tool.Description, 512) }).ToArray();
                var evidence = JsonSerializer.SerializeToElement(catalog.Take(128));
                var selectedNames = search is null ? null : await search(false, value.ToolSearch.Model, goal, evidence, ct);
                return new { selectedTools = Match(catalog, item => item.name, item => $"{item.name} {item.title} {item.description}", goal, selectedNames, "selectedToolNames", 10) };
            }) { ValidateOwnInput = true });
        }
        void AddSearch(string type, McpSearchSettings settings)
        {
            var options = type != "tool_search" ? BuiltInOptions(settings.ToolOptions, settings.RequireApproval, hostedWait) : new JsonObject();
            if (settings.Model is { Length: > 0 and <= 512 } model && ChatDecisions.QualifiedProvider(model) is not null) options["model"] = model;
            _hosted.Add((type, options, null));
        }
    }

    private static JsonObject BuiltInOptions(HostedToolOptions? toolOptions, string? requireApproval, bool allowAsync)
    {
        var options = toolOptions?.ToWire(allowAsync) ?? new();
        if (ChatMcpSettings.HostedApproval(requireApproval) is { } approval) options["require_approval"] = approval;
        return options;
    }

    public RequestContext? Apply(RequestContext? context) => context is null ? null : context with
    { McpContext = McpContext, McpResourceInstructions = ResourceInstructions };

    internal async Task<object> AddHostedAsync(object payload, ChatProtocol protocol, string conversation, CancellationToken token)
    {
        if (_hosted.Count == 0) return payload;
        var body = payload as JsonObject ?? JsonSerializer.SerializeToNode(payload, payload.GetType(), PortableConversations.Json)!.AsObject();
        if (body["tools"] is not JsonArray tools) body["tools"] = tools = new();
        foreach (var (type, source, server) in _hosted)
        {
            token.ThrowIfCancellationRequested();
            var options = (JsonObject)source.DeepClone();
            if (server is not null)
            {
                var headers = await server.Headers(token);
                if (headers.Count > 0) options["headers"] = JsonSerializer.SerializeToNode(headers);
            }
            tools.Add(ChatWire.HostedDescriptor(protocol, type, options));
        }
        if (protocol == ChatProtocol.ApiChat) body["id"] = conversation;
        return body;
    }

    private static string Id(McpServer server) => server.Id.ToString("D");
    public static string ToolName(McpServer server, string name)
    {
        var prefix = "mcp_" + name;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{server.Id:D}\n{server.Remote.Endpoint}\n{name}"));
        return $"{prefix[..Math.Min(prefix.Length, 47)]}_{Convert.ToHexStringLower(hash.AsSpan(0, 8))}";
    }

    internal string[] DeferredNames(ChatProtocol protocol, string model) => !_settings.ToolSearch.Hosted &&
        _settings.ToolSearch.Enabled && ChatMcpSettings.ToolOptionsSupported(protocol, model).Search
        ? Tools.Where(tool => tool.Name != ToolSearchName && _settings.Tools.GetValueOrDefault(ToolSettingsName(tool))?.Search == true).Select(tool => tool.Name).ToArray() : [];

    internal object AddClientOptions(object payload, ChatProtocol protocol, string model)
    {
        var caps = ChatMcpSettings.ToolOptionsSupported(protocol, model);
        if (Tools.Count == 0 || (!caps.Namespaces || !_settings.UseNamespaces) && (!caps.Method || _settings.Tools.Count == 0) && DeferredNames(protocol, model).Length == 0)
            return payload;
        var body = payload as JsonObject ?? JsonSerializer.SerializeToNode(payload, payload.GetType(), ChatWire.Json)!.AsObject();
        if (body["tools"] is not JsonArray definitions) return payload;
        var declared = Tools.ToDictionary(tool => tool.Name, StringComparer.Ordinal);
        var namespaces = new Dictionary<string, JsonArray>(StringComparer.Ordinal);
        var deferred = DeferredNames(protocol, model).ToHashSet(StringComparer.Ordinal);
        foreach (var entry in definitions.OfType<JsonObject>().ToArray())
        {
            if (entry["name"] is not JsonValue id || !id.TryGetValue<string>(out var name) || !declared.TryGetValue(name, out var tool)) continue;
            if (name == ToolSearchName) continue;
            var method = _settings.Tools.GetValueOrDefault(ToolSettingsName(tool))?.Method;
            if (caps.Method && method is "direct" or "programmatic" or "both")
                entry["allowed_callers"] = method == "both" ? new JsonArray("direct", "programmatic") : new JsonArray(JsonValue.Create(method));
            if (deferred.Contains(name)) entry["defer_loading"] = true;
            if (!_settings.UseNamespaces || !caps.Namespaces || ToolNamespace(tool) is not { } group) continue;
            if (!namespaces.TryGetValue(group, out var members)) namespaces.Add(group, members = new());
            definitions.Remove(entry);
            if (protocol == ChatProtocol.ApiChat)
            {
                var schema = entry["inputSchema"];
                entry.Remove("inputSchema");
                entry["parameters"] = schema;
                entry["type"] = "function";
            }
            members.Add(entry);
        }
        if (namespaces.Count == 0) return body;
        var target = definitions;
        if (protocol == ChatProtocol.ApiChat)
        {
            if (body["providerMetadata"] is not JsonObject metadata) body["providerMetadata"] = metadata = new();
            if (metadata["openai"] is not JsonObject openai) metadata["openai"] = openai = new();
            if (openai["tools"] is not JsonArray native) openai["tools"] = native = new();
            target = native;
        }
        foreach (var (group, entries) in namespaces)
            target.Add(new JsonObject { ["type"] = "namespace", ["name"] = group,
                ["description"] = group == LocalNamespace ? "Locally available application tools." : "Tools provided by a connected MCP server.", ["tools"] = entries });
        return body;
    }

    private static object TextField => new { type = "string", minLength = 1, maxLength = 8192 };
    private static JsonElement Schema(object properties, string[] required) => JsonSerializer.SerializeToElement(new { type = "object", properties, required, additionalProperties = false });
    private static string Goal(JsonElement input) => String(input, "goal", 4096) is { Length: > 0 } goal ? goal : throw new ClientFailure("Enter a search goal.");
    private static McpServerOptions ServerOptions(ChatMcpSettings settings, ChatMcpServer entry) =>
        settings.Servers.GetValueOrDefault(entry.SettingsKey) ?? new();
    private static bool AllowsTool(McpServerOptions config, McpChatTool tool) =>
        config.AllowedTools?.Contains(tool.Name, StringComparer.Ordinal) != false &&
        (!config.ReadOnly || Get(tool.Annotations, "readOnlyHint").ValueKind == JsonValueKind.True);
    private static bool HasAssistantResources(McpChatDiscovery? discovery) => discovery is { HasResources: true } &&
        (discovery.Resources.Any(AssistantVisible) || discovery.Templates.Any(AssistantVisible));
    private static bool AssistantVisible(JsonElement resource)
    {
        var audience = Array(Get(resource, "annotations"), "audience").ToArray();
        return audience.Length == 0 || audience.Any(item => String(item) == "assistant");
    }
    private static string? Crop(string? text, int size) => text is null ? null : text[..Math.Min(size, text.Length)];
    private static JsonElement[] Visible(JsonElement[] resources) => resources.Where(AssistantVisible).Select(item =>
        JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            [String(item, "uri", 8192) is not null ? "uri" : "uriTemplate"] = String(item, "uri", 8192) ?? String(item, "uriTemplate", 8192),
            ["name"] = Crop(String(item, "name", 8192), 160), ["title"] = Crop(String(item, "title", 8192), 160),
            ["description"] = Crop(String(item, "description", 8192), 512), ["mimeType"] = Crop(String(item, "mimeType", 8192), 128),
            ["priority"] = Get(Get(item, "annotations"), "priority") is { ValueKind: JsonValueKind.Number } number && number.TryGetDouble(out var priority) && double.IsFinite(priority) ? priority : null
        }.Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value))).ToArray();

    private static T[] Match<T>(IEnumerable<T> source, Func<T, string> key, Func<T, string> text, string goal, JsonElement? selection, string field, int limit)
    {
        if (selection.HasValue)
        {
            var items = source.ToDictionary(key, StringComparer.Ordinal);
            return Array(selection.Value, field).Select(value => String(value)).OfType<string>().Distinct(StringComparer.Ordinal)
                .Where(items.ContainsKey).Take(limit).Select(name => items[name]).ToArray();
        }
        var words = Regex.Matches(goal, "[\\p{L}\\p{N}_-]+").Select(word => word.Value).Distinct(StringComparer.OrdinalIgnoreCase).Take(32).ToArray();
        return source.Select(item => (item, score: words.Count(word => text(item).Contains(word, StringComparison.OrdinalIgnoreCase))))
            .Where(entry => entry.score > 0).OrderByDescending(entry => entry.score).Take(limit).Select(entry => entry.item).ToArray();
    }
}

using System.Net;
using System.Text.Json;
using Streaik.Client;

namespace Streaik.Windows;

internal sealed record EntraAgentBackend(Uri BaseUrl, string Scope);
internal sealed record EntraMcpBackend(Uri BaseUrl, IReadOnlyDictionary<string, string> Scopes);
internal sealed record EntraContentBackend(Uri BaseUrl, string[] Scopes);

internal sealed record EntraSettings(Guid TenantId, Guid ClientId, Uri Gateway, string GatewayScope, EntraAgentBackend? AgentBackend,
    EntraMcpBackend? McpBackend = null, EntraContentBackend? ContentBackend = null)
{
    private sealed record Configuration(Guid TenantId, Guid ClientId, string? GatewayBase, string? AgentsBase, string? GatewayScope,
        string? AgentsScope, string? McpBase, string? McpScope, Dictionary<string, string>? McpScopes,
        JsonElement ContentBase, JsonElement ContentScopes);

    public static EntraSettings Load()
    {
        try { return Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "entra.json"))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { throw new ClientFailure("This distribution needs a valid Microsoft Entra deployment configuration."); }
    }

    internal static EntraSettings Parse(string json)
    {
        Configuration? config;
        try { config = JsonSerializer.Deserialize<Configuration>(json, JsonSerializerOptions.Web); }
        catch (JsonException) { throw new ClientFailure("This distribution needs a valid Microsoft Entra deployment configuration."); }
        if (config is null || config.TenantId == Guid.Empty || config.ClientId == Guid.Empty || !ValidScope(config.GatewayScope))
            throw new ClientFailure("Configure the Entra tenant, public client ID, and Gateway scope.");

        var gateway = Remote(config.GatewayBase, "Gateway");
        EntraAgentBackend? agentBackend = null;
        if (!string.IsNullOrWhiteSpace(config.AgentsBase) || !string.IsNullOrWhiteSpace(config.AgentsScope))
        {
            if (string.IsNullOrWhiteSpace(config.AgentsBase) || !ValidScope(config.AgentsScope) || config.GatewayScope == config.AgentsScope)
                throw new ClientFailure("Configure a remote HTTPS Agents base URL and a distinct Agents scope, or omit both.");
            agentBackend = new(Remote(config.AgentsBase, "Agents"), config.AgentsScope);
        }
        EntraMcpBackend? mcpBackend = null;
        if (!string.IsNullOrWhiteSpace(config.McpBase) || config.McpScope is not null || config.McpScopes is { Count: > 0 })
        {
            var scopes = new Dictionary<string, string>(config.McpScopes ?? [], StringComparer.Ordinal);
            if (config.McpScope is not null) scopes.TryAdd("default", config.McpScope);
            if (scopes.Count > 32 || scopes.Any(pair => !McpEntra.ValidProfile(pair.Key) || !ValidScope(pair.Value)))
                throw new ClientFailure("Configure valid Entra MCP scopes by profile.");
            var mcp = Remote(config.McpBase, "MCP");
            if (McpCatalog.Endpoint(mcp.AbsoluteUri)?.AbsoluteUri != mcp.AbsoluteUri)
                throw new ClientFailure("Configure a valid Entra MCP base URL.");
            mcpBackend = new(mcp, scopes);
        }
        return new(config.TenantId, config.ClientId, gateway, config.GatewayScope, agentBackend, mcpBackend, Content(config));
    }

    private static EntraContentBackend? Content(Configuration config)
    {
        // Content is optional even in the Entra edition. A partial or invalid pair must not break sign-in.
        if (config.ContentBase.ValueKind != JsonValueKind.String || config.ContentScopes.ValueKind != JsonValueKind.Array) return null;
        var scopes = new HashSet<string>(StringComparer.Ordinal);
        string? resource = null;
        foreach (var item in config.ContentScopes.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || !ValidScope(item.GetString())) return null;
            var scope = item.GetString()!;
            var audience = scope[..scope.LastIndexOf('/')];
            if (resource is not null && resource != audience) return null;
            resource = audience;
            scopes.Add(scope);
        }
        if (scopes.Count == 0) return null;
        try { return new(Remote(config.ContentBase.GetString(), "Content"), [.. scopes]); }
        catch (ClientFailure) { return null; }
    }

    private static bool ValidScope([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? scope) =>
        !string.IsNullOrEmpty(scope) && !scope.Any(char.IsWhiteSpace)
        && scope.LastIndexOf('/') > scope.IndexOf("://", StringComparison.Ordinal) + 2
        && !scope.EndsWith('/') && (scope.StartsWith("api://", StringComparison.Ordinal) || scope.StartsWith("https://", StringComparison.Ordinal));

    private static Uri Remote(string? input, string service)
    {
        if (!Uri.TryCreate(input, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !uri.IsWellFormedOriginalString()
            || uri.IsLoopback || uri.HostNameType != UriHostNameType.Dns || IPAddress.TryParse(uri.DnsSafeHost, out _)
            || !uri.DnsSafeHost.TrimEnd('.').Contains('.') || uri.DnsSafeHost.TrimEnd('.').EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || uri.UserInfo.Length > 0 || uri.GetLeftPart(UriPartial.Authority).Contains('@') || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            throw new ClientFailure($"Entra requires a remote HTTPS {service} base URL without credentials, a query, or a fragment.");
        return new(uri.AbsoluteUri.TrimEnd('/') + "/");
    }
}

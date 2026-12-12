using System.Net.Http.Headers;
using Microsoft.Identity.Client;
using Streaik.Client;

namespace Streaik.Windows;

internal sealed class Edition : IEditionSession
{
    internal const string Id = "entra";
    private readonly HttpClient _http = IEditionSession.CreateRemoteClient();
    private IPublicClientApplication? _identity;
    private IAccount? _account;
    private EntraSettings? _configuration;
    private long _contentSession;
    private readonly Preferences _preferences;
    private StreaikApi? _agents;
    public string? Profile { get; private set; }
    public string AccountLabel => _account?.Username ?? "Account menu";
    public RequestUserIdentity? UserIdentity { get; private set; }
    public StreaikApi? Gateway { get; private set; }
    public StreaikApi? Agents => OffersAgents ? _agents : null;
    public StreaikApi? AgentDirectory => _agents;
    public ContentClient? Content { get; private set; }
    public RouteAvailability Routes => RouteAvailability.Resolve(_preferences, false, false, true, _configuration?.AgentBackend is not null);
    internal bool OffersGateway => Routes.Has(InferenceRoute.CloudGateway);
    internal bool OffersAgents => Routes.Has(InferenceRoute.CloudAgents);

    public Edition(string dataDirectory, Preferences preferences)
    {
        _preferences = preferences;
        try { _configuration = EntraSettings.Load(); }
        catch (ClientFailure) { /* Sign-in reports invalid or missing deployment configuration. */ }
    }

    public Uri? RouteUrl(InferenceRoute route) => route switch
    {
        InferenceRoute.CloudGateway => _configuration?.Gateway,
        InferenceRoute.CloudAgents => _configuration?.AgentBackend?.BaseUrl,
        _ => null
    };

    public InferenceRoute SelectedRoute(ChatTarget target) => Routes.Select(false, true, target);

    public StreaikApi? RouteApi(InferenceRoute route) => route switch
    {
        InferenceRoute.CloudGateway => Gateway,
        InferenceRoute.CloudAgents => Agents,
        _ => null
    };

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public IEnumerable<Uri> McpHostRegistries
    {
        get
        {
            if (_configuration is not { } config) yield break;
            if (config.McpBackend is { } mcp) yield return new(mcp.BaseUrl, "v0.1/servers");
            yield return new(config.Gateway, "v0.1/servers");
            if (config.AgentBackend is { } agents) yield return new(agents.BaseUrl, "v0.1/servers");
        }
    }

    private string? ExactMcpScope(Uri endpoint)
    {
        if (_configuration is not { } config || endpoint.Scheme != "https") return null;
        foreach (var path in new[] { "ai-responses", "ai-chatcompletions", "ai-messages", "ai-images", "ai-telemetry" })
            if (endpoint.AbsoluteUri == new Uri(config.Gateway, path).AbsoluteUri) return config.GatewayScope;
        return null;
    }

    public bool IsManagedMcp(Uri endpoint) => ExactMcpScope(endpoint) is not null ||
        _configuration?.McpBackend is { Scopes.Count: > 0 } runtime && McpEntra.IsRuntimeEndpoint(runtime.BaseUrl, endpoint);

    public async Task<string> AcquireMcpBearerAsync(Uri endpoint, CancellationToken token) =>
        (await ResolveMcpBearerAsync(endpoint, required: true, token))!;

    public Task<string?> AcquireMcpDescriptorBearerAsync(Uri endpoint, bool required, CancellationToken token)
    {
        // First-party Gateway scopes are not endpoint-bound exchange tokens. For wire use,
        // require an explicit bearer declaration rather than assuming a headerless endpoint is protected.
        if (!required && ExactMcpScope(endpoint) is not null)
            throw new ClientFailure("Use Client execution or configure explicit credentials for this MCP server.");
        return ResolveMcpBearerAsync(endpoint, required, token);
    }

    private async Task<string?> ResolveMcpBearerAsync(Uri endpoint, bool required, CancellationToken token)
    {
        var account = _account ?? throw new ClientFailure("Sign in with Microsoft to connect to this MCP server.");
        return ExactMcpScope(endpoint) is { } scope ? await AcquireAsync(scope, token)
            : _configuration is { McpBackend: { } runtime } config && McpEntra.IsRuntimeEndpoint(runtime.BaseUrl, endpoint)
                ? await McpEntra.ResolveBearerAsync(_http, runtime.BaseUrl, endpoint, config.ClientId, runtime.Scopes, AcquireAsync, !required, token)
                : throw new ClientFailure("Microsoft authentication is not configured for this MCP URL.");

        async Task<string> AcquireAsync(string requestedScope, CancellationToken cancellationToken)
        {
            if (!ReferenceEquals(_account, account)) throw new ClientFailure("Microsoft sign-in changed.");
            try
            {
                var result = await _identity!.AcquireTokenSilent([requestedScope], account).ExecuteAsync(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (!ReferenceEquals(_account, account) || string.IsNullOrWhiteSpace(result.AccessToken))
                    throw new ClientFailure("Microsoft sign-in changed.");
                return result.AccessToken;
            }
            catch (MsalException) { throw new ClientFailure("Microsoft could not authorize the MCP connection. Check the desktop app's MCP API permissions."); }
        }
    }

    public async Task SignInAsync(CancellationToken token)
    {
        _configuration ??= EntraSettings.Load();
        var configuration = _configuration;
        _identity ??= PublicClientApplicationBuilder.Create(configuration.ClientId.ToString())
            .WithAuthority(AzureCloudInstance.AzurePublic, configuration.TenantId.ToString())
            .WithRedirectUri("http://localhost").Build();

        try
        {
            var gatewayToken = await _identity.AcquireTokenInteractive([configuration.GatewayScope])
                .WithUseEmbeddedWebView(false).WithPrompt(Prompt.SelectAccount).ExecuteAsync(token);
            var account = gatewayToken.Account;
            var agentBackend = configuration.AgentBackend;
            if (agentBackend is not null)
            {
                try { await _identity.AcquireTokenSilent([agentBackend.Scope], account).ExecuteAsync(token); }
                catch (MsalUiRequiredException)
                {
                    var agentToken = await _identity.AcquireTokenInteractive([agentBackend.Scope])
                        .WithUseEmbeddedWebView(false).WithAccount(account).ExecuteAsync(token);
                    if (agentToken.Account.HomeAccountId.Identifier != account.HomeAccountId.Identifier)
                        throw new ClientFailure("Use the same Microsoft account for Gateway and Agents.");
                }
            }
            var claims = gatewayToken.ClaimsPrincipal;
            var oid = claims?.FindFirst("oid")?.Value;
            UserIdentity = RequestUserIdentity.FromEntra(claims?.FindFirst("name")?.Value, claims?.FindFirst("email")?.Value,
                account.Username, string.IsNullOrWhiteSpace(oid) ? gatewayToken.UniqueId : oid, account.HomeAccountId.Identifier);
            _account = account;
            Profile = $"entra:{configuration.TenantId}:{account.HomeAccountId.Identifier}:{configuration.Gateway}:{agentBackend?.BaseUrl}";
            Gateway = Create(configuration.Gateway, configuration.GatewayScope, account);
            _agents = agentBackend is null ? null : Create(agentBackend.BaseUrl, agentBackend.Scope, account);
            var contentSession = Interlocked.Increment(ref _contentSession);
            Content = configuration.ContentBackend is { } content ? new(_http, content.BaseUrl, async token =>
            {
                if (Volatile.Read(ref _contentSession) != contentSession) throw new ContentStorageFailure("Microsoft sign-in changed.");
                try
                {
                    var result = await _identity.AcquireTokenSilent(content.Scopes, account).ExecuteAsync(token);
                    token.ThrowIfCancellationRequested();
                    if (Volatile.Read(ref _contentSession) != contentSession || string.IsNullOrWhiteSpace(result.AccessToken))
                        throw new ContentStorageFailure("Microsoft sign-in changed.");
                    return result.AccessToken;
                }
                catch (MsalException)
                {
                    throw new ContentStorageFailure("Could not authorize Central storage. Check the desktop app's Content API permissions.");
                }
            }) : null;
        }
        catch (MsalException) { throw new ClientFailure("Microsoft sign-in did not complete. Check the desktop registration and the configured API permissions, then try again."); }
    }

    public async Task SignOutAsync()
    {
        Gateway = _agents = null;
        Interlocked.Increment(ref _contentSession);
        Content = null;
        Profile = null;
        UserIdentity = null;
        _account = null;
        if (_identity is null) return;
        foreach (var account in await _identity.GetAccountsAsync()) await _identity.RemoveAsync(account);
    }

    private StreaikApi Create(Uri endpoint, string scope, IAccount account) => new(_http, endpoint, async (request, _, token) =>
    {
        if (!ReferenceEquals(_account, account)) throw new ClientFailure("Sign in with Microsoft to continue.");
        try
        {
            var result = await _identity!.AcquireTokenSilent([scope], account).ExecuteAsync(token);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", result.AccessToken);
            var name = App.DisplayName.Trim();
            if (name.Length == 0) name = "Streaik";
            if (name.Any(c => c is < ' ' or > '~')) name = Uri.EscapeDataString(name);
            request.Headers.Add("X-Streaik-Client-Name", $"{name} (Windows)");
        }
        catch (MsalException) { throw new ClientFailure("Microsoft sign-in needs attention. Sign in again from Settings → Account."); }
    });

    public void Dispose() => _http.Dispose();
}

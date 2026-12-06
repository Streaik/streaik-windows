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
    private readonly Preferences _preferences;
    private StreaikApi? _agents;
    public string? Profile { get; private set; }
    public string AccountLabel => _account?.Username ?? "Account menu";
    public RequestUserIdentity? UserIdentity { get; private set; }
    public StreaikApi? Gateway { get; private set; }
    public StreaikApi? Agents => OffersAgents ? _agents : null;
    public StreaikApi? AgentDirectory => _agents;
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
            UserIdentity = RequestUserIdentity.FromEntra(claims?.FindFirst("name")?.Value, claims?.FindFirst("email")?.Value,
                account.Username, gatewayToken.UniqueId, account.HomeAccountId.Identifier);
            _account = account;
            Profile = $"entra:{configuration.TenantId}:{account.HomeAccountId.Identifier}:{configuration.Gateway}:{agentBackend?.BaseUrl}";
            Gateway = Create(configuration.Gateway, configuration.GatewayScope, account);
            _agents = agentBackend is null ? null : Create(agentBackend.BaseUrl, agentBackend.Scope, account);
        }
        catch (MsalException) { throw new ClientFailure("Microsoft sign-in did not complete. Check the desktop registration and the configured API permissions, then try again."); }
    }

    public async Task SignOutAsync()
    {
        Gateway = _agents = null;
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
        }
        catch (MsalException) { throw new ClientFailure("Microsoft sign-in needs attention. Sign in again from Settings → Account."); }
    });

    public void Dispose() => _http.Dispose();
}

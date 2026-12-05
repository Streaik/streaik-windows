using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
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
    public string? Profile { get; private set; }
    public string AccountLabel => _account?.Username ?? "Account menu";
    public RequestUserIdentity? UserIdentity { get; private set; }
    public StreaikApi? Gateway { get; private set; }
    public StreaikApi? Agents { get; private set; }

    public Edition(string dataDirectory, Preferences preferences) { }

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
            try { await _identity.AcquireTokenSilent([configuration.AgentsScope], account).ExecuteAsync(token); }
            catch (MsalUiRequiredException)
            {
                var agentToken = await _identity.AcquireTokenInteractive([configuration.AgentsScope])
                    .WithUseEmbeddedWebView(false).WithAccount(account).ExecuteAsync(token);
                if (agentToken.Account.HomeAccountId.Identifier != account.HomeAccountId.Identifier)
                    throw new ClientFailure("Use the same Microsoft account for Gateway and Agents.");
            }
            var claims = gatewayToken.ClaimsPrincipal;
            UserIdentity = RequestUserIdentity.FromEntra(claims?.FindFirst("name")?.Value, claims?.FindFirst("email")?.Value,
                account.Username, gatewayToken.UniqueId, account.HomeAccountId.Identifier);
            _account = account;
            Profile = $"entra:{configuration.TenantId}:{account.HomeAccountId.Identifier}:{configuration.Gateway}:{configuration.Agents}";
            Gateway = Create(configuration.Gateway, configuration.GatewayScope, account);
            Agents = Create(configuration.Agents, configuration.AgentsScope, account);
        }
        catch (MsalException) { throw new ClientFailure("Microsoft sign-in did not complete. Check the desktop registration and both API permissions, then try again."); }
    }

    public async Task SignOutAsync()
    {
        Gateway = Agents = null;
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

internal sealed record EntraSettings(Guid TenantId, Guid ClientId, Uri Gateway, Uri Agents, string GatewayScope, string AgentsScope)
{
    private sealed record Configuration(Guid TenantId, Guid ClientId, string GatewayBase, string AgentsBase, string GatewayScope, string AgentsScope);

    public static EntraSettings Load()
    {
        var file = Path.Combine(AppContext.BaseDirectory, "entra.json");
        Configuration? config;
        try { config = JsonSerializer.Deserialize<Configuration>(File.ReadAllText(file), new JsonSerializerOptions(JsonSerializerDefaults.Web)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        { throw new ClientFailure("This distribution needs a valid Microsoft Entra deployment configuration."); }
        if (config is null || config.TenantId == Guid.Empty || config.ClientId == Guid.Empty
            || !ValidScope(config.GatewayScope) || !ValidScope(config.AgentsScope) || config.GatewayScope == config.AgentsScope)
            throw new ClientFailure("Configure the Entra tenant, public client ID and distinct Gateway and Agents scopes.");
        return new(config.TenantId, config.ClientId, Remote(config.GatewayBase), Remote(config.AgentsBase), config.GatewayScope, config.AgentsScope);
    }

    private static bool ValidScope(string? scope) => !string.IsNullOrEmpty(scope) && !scope.Any(char.IsWhiteSpace)
        && scope.LastIndexOf('/') > scope.IndexOf("://", StringComparison.Ordinal) + 2
        && !scope.EndsWith('/') && (scope.StartsWith("api://", StringComparison.Ordinal) || scope.StartsWith("https://", StringComparison.Ordinal));

    private static Uri Remote(string input)
    {
        if (!Uri.TryCreate(input, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || uri.IsLoopback || uri.HostNameType != UriHostNameType.Dns || IPAddress.TryParse(uri.DnsSafeHost, out _)
            || !uri.DnsSafeHost.TrimEnd('.').Contains('.') || uri.DnsSafeHost.TrimEnd('.').EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            throw new ClientFailure("Entra requires configured remote HTTPS Gateway and Agents base URLs.");
        return new(uri.AbsoluteUri.TrimEnd('/') + "/");
    }
}

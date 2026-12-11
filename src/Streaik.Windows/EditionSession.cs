using Streaik.Client;

namespace Streaik.Windows;

internal interface IEditionSession : IDisposable
{
    string? Profile { get; }
    string AccountLabel { get; }
    RequestUserIdentity? UserIdentity { get; }
    StreaikApi? Gateway { get; }
    StreaikApi? Agents { get; }
    StreaikApi? AgentDirectory { get; }
    ContentClient? Content => null;
    DirectChatClient? Direct => null;
    RouteAvailability Routes { get; }
    Uri? RouteUrl(InferenceRoute route);
    InferenceRoute SelectedRoute(ChatTarget target);
    StreaikApi? RouteApi(InferenceRoute route);
    Task StartAsync(CancellationToken cancellationToken);
    IEnumerable<Uri> McpHostRegistries => [];
    bool IsManagedMcp(Uri endpoint) => false;
    Task<string> AcquireMcpBearerAsync(Uri endpoint, CancellationToken token) => throw new ClientFailure("Microsoft MCP authentication is not configured.");
    Task<string?> AcquireMcpDescriptorBearerAsync(Uri endpoint, bool required, CancellationToken token) =>
        throw new ClientFailure("Microsoft MCP authentication is not configured.");
    static HttpClient CreateRemoteClient() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    }) { Timeout = Timeout.InfiniteTimeSpan };
}

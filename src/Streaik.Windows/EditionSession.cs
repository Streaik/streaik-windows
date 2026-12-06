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
    DirectChatClient? Direct => null;
    RouteAvailability Routes { get; }
    Uri? RouteUrl(InferenceRoute route);
    InferenceRoute SelectedRoute(ChatTarget target);
    StreaikApi? RouteApi(InferenceRoute route);
    Task StartAsync(CancellationToken cancellationToken);
    static HttpClient CreateRemoteClient() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    }) { Timeout = Timeout.InfiniteTimeSpan };
}

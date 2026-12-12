using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Streaik.Client;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private async Task<(IReadOnlyDictionary<string, SkillDraft> Skills, IReadOnlyList<ChatMcpServer> Servers)> CaptureClientPluginsAsync(
        ChatRun run, CancellationToken token)
    {
        Dictionary<string, SkillDraft> skills = new(StringComparer.Ordinal);
        List<ChatMcpServer> servers = [];
        var archives = AgentPluginArchives.ForChat(run.Definition, run.Route.Target, hosted: false);
        if (archives.Count == 0) return (skills, servers);
        SetChatProgress(L.Text("AgentPluginsLoading"));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var endpointCount = 0;
        foreach (var entry in archives)
        {
            var package = await AgentPluginArchives.UnpackAsync(entry, token);
            if (!seen.Add(package.Manifest.Name)) continue;
            foreach (var (id, skill) in AgentPluginArchives.PackagedSkills(package)) skills.TryAdd(id, skill);
            foreach (var remote in package.Servers)
            {
                // Treat package declarations as data: never start programs or inherit account credentials.
                var configuration = remote.Configuration;
                if (remote.Transport != "streamable-http" || configuration.ValueKind != JsonValueKind.Object ||
                    !configuration.TryGetProperty("url", out var url) || url.ValueKind != JsonValueKind.String ||
                    !Uri.TryCreate(url.GetString(), UriKind.Absolute, out var endpoint) || endpoint.Scheme != Uri.UriSchemeHttps || endpoint.IsLoopback) continue;
                if (++endpointCount > 32) throw new ClientFailure("A turn supports at most 32 plugin MCP endpoints.");
                var title = $"{package.Manifest.Name}/{remote.Name}";
                var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"plugin\n{title}\n{endpoint.AbsoluteUri}")).AsSpan(0, 16));
                var server = new McpServer(id, title, new(endpoint.AbsoluteUri, []), null, [], [], UseAppAccount: false);
                var connection = new McpChatConnection(_mcpHttp, server);
                try
                {
                    var discovery = await connection.DiscoverAsync(token, ResourceReadSettings.ForAgent(run.Definition).Allows("client"));
                    servers.Add(new(server, discovery, connection, _ => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>()))
                    { FromPlugin = true });
                }
                catch (Exception e) when (!token.IsCancellationRequested && e is (ClientFailure or HttpRequestException or IOException or JsonException or OperationCanceledException))
                { SetStatus(L.Text("AgentPluginMcpUnavailable", title)); }
            }
        }
        token.ThrowIfCancellationRequested();
        return (skills, servers);
    }
}

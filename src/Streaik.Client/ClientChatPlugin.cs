using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Streaik.Client;

public enum ClientPluginItemKind { Mcp, Skill }

public sealed record ClientChatPlugin(string Id, string Name, IReadOnlyDictionary<string, SkillDraft> Skills, IReadOnlyDictionary<string, McpServer> Servers)
{
    public const int EndpointLimit = 32;
    public string Title { get; init; } = Name;

    public static async Task<ClientChatPlugin[]> ReadAsync(AppAgentDefinition? agent, ChatTarget target, CancellationToken token)
    {
        var plugins = new List<ClientChatPlugin>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in AgentPluginArchives.ForChat(agent, target, hosted: false))
        {
            token.ThrowIfCancellationRequested();
            var package = await AgentPluginArchives.UnpackAsync(entry, token).ConfigureAwait(false);
            if (names.Add(package.Manifest.Name)) plugins.Add(Project(package, ArchiveId(AgentFields.Text(entry!["data"]))));
        }
        return [.. plugins];
    }

    internal static ClientChatPlugin Project(AgentPluginPackage package, string id)
    {
        var name = package.Manifest.Name;
        var skills = AgentPluginArchives.PackagedSkills(package).ToDictionary(StringComparer.Ordinal);
        var servers = new Dictionary<string, McpServer>(StringComparer.Ordinal);
        foreach (var remote in package.Servers)
        {
            // A portable declaration cannot start a program or inherit account credentials.
            var config = remote.Configuration;
            if (remote.Transport != "streamable-http" || config.ValueKind != JsonValueKind.Object ||
                !config.TryGetProperty("url", out var url) || url.ValueKind != JsonValueKind.String ||
                !Uri.TryCreate(url.GetString(), UriKind.Absolute, out var endpoint) || endpoint.Scheme != Uri.UriSchemeHttps || endpoint.IsLoopback) continue;
            // Keep the existing wire identity for tool names and resource references.
            var serverId = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"plugin\n{name}/{remote.Name}\n{endpoint.AbsoluteUri}")).AsSpan(0, 16));
            servers.Add(remote.Name, new(serverId, remote.Name, new(endpoint.AbsoluteUri, []), null, [], [], UseAppAccount: false));
        }
        return new(id, name, skills, servers) { Title = package.Manifest.Title };
    }

    private static string ArchiveId(string data) => Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(data.AsSpan())));
}

// Device-side choices only; never serialized into the agent or the portable archive.
public sealed class ClientChatPluginSelection
{
    private readonly HashSet<string> _off = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<(ClientPluginItemKind Kind, string Name)>> _excluded = new(StringComparer.Ordinal);

    public bool IsEnabled(string id) => !_off.Contains(id);
    public bool IsPartial(string id) => IsEnabled(id) && _excluded.ContainsKey(id);
    public bool SetEnabled(string id, bool enabled)
    {
        var reset = _excluded.Remove(id);
        return (enabled ? _off.Remove(id) : _off.Add(id)) || reset;
    }

    public bool DisableItem(string id, ClientPluginItemKind kind, string name)
    {
        if (!IsEnabled(id)) return false;
        if (!_excluded.TryGetValue(id, out var items)) _excluded.Add(id, items = []);
        return items.Add((kind, name));
    }

    private bool Includes(string id, ClientPluginItemKind kind, string name) =>
        IsEnabled(id) && _excluded.GetValueOrDefault(id)?.Contains((kind, name)) != true;

    public IEnumerable<KeyValuePair<string, SkillDraft>> Skills(ClientChatPlugin plugin) =>
        plugin.Skills.Where(item => Includes(plugin.Id, ClientPluginItemKind.Skill, item.Key));

    public IEnumerable<KeyValuePair<string, McpServer>> Servers(ClientChatPlugin plugin) =>
        plugin.Servers.Where(item => Includes(plugin.Id, ClientPluginItemKind.Mcp, item.Key));
}

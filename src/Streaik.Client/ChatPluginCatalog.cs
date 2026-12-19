using System.Text.Json;
using System.Text.Json.Nodes;

namespace Streaik.Client;

public enum ChatPluginExecution { Default, Client, Hosted }

public sealed record ChatPluginPreferences(ChatPluginExecution Execution = ChatPluginExecution.Default, Guid[]? EnabledIds = null)
{
    public bool IsEnabled(Guid id) => EnabledIds?.Contains(id) == true;
    public bool UseHosted(ChatTarget target) => target == ChatTarget.Gateway && Execution == ChatPluginExecution.Hosted;
}

// Archive names reserve a slot even if an agent's client attachment is switched off in this chat.
public sealed class ChatPluginCatalog
{
    private readonly JsonArray _hosted;
    public ClientChatPlugin[] ClientAttachments { get; }
    public AgentPluginPackage[] Installed { get; }

    private ChatPluginCatalog(ClientChatPlugin[] client, JsonArray hosted, AgentPluginPackage[] installed) =>
        (ClientAttachments, _hosted, Installed) = (client, hosted, installed);

    public static async Task<ChatPluginCatalog> ReadAsync(AppAgentDefinition? definition, ChatTarget target,
        AgentPluginPackage[] installed, CancellationToken token)
    {
        var client = await ClientChatPlugin.ReadAsync(definition, target, token).ConfigureAwait(false);
        var hosted = AgentPluginArchives.ForChat(definition, target, hosted: true);
        var hostedNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in hosted)
        {
            token.ThrowIfCancellationRequested();
            try { hostedNames.Add((await AgentPluginArchives.UnpackAsync(entry, token).ConfigureAwait(false)).Manifest.Name); }
            catch (Exception error) when (error is ClientFailure or IOException or JsonException)
            { /* The gateway still receives the original hosted archive and validates it. */ }
        }
        var names = client.Select(plugin => plugin.Name).Concat(hostedNames).ToHashSet(StringComparer.Ordinal);
        return new(client, hosted, installed.Where(plugin => !names.Contains(plugin.Manifest.Name)).ToArray());
    }

    public IEnumerable<AgentPluginPackage> Selected(ChatPluginPreferences preferences) =>
        Installed.Where(plugin => preferences.IsEnabled(plugin.Data.Id));

    public ClientChatPlugin[] ClientPlugins(ChatTarget target, ChatPluginPreferences preferences) => preferences.UseHosted(target)
        ? ClientAttachments : [.. ClientAttachments, .. Selected(preferences).Select(plugin => ClientChatPlugin.Project(plugin, InstalledId(plugin)))];

    public async Task<JsonArray> HostedPluginsAsync(ChatTarget target, ChatPluginPreferences preferences, CancellationToken token)
    {
        var archives = (JsonArray)_hosted.DeepClone();
        if (preferences.UseHosted(target))
            foreach (var plugin in Selected(preferences))
            {
                if (archives.Count >= 32) throw new ClientFailure("A turn supports at most 32 hosted plugins.");
                archives.Add(await AgentPluginArchives.PackAsync(plugin, token).ConfigureAwait(false));
                AgentPluginArchives.Validate(archives);
            }
        return archives;
    }

    public static string InstalledId(AgentPluginPackage plugin) => $"installed:{plugin.Data.Id:D}";
}

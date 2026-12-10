namespace Streaik.Client;

[Flags]
public enum ToolMethods { Default = 0, Direct = 1, Programmatic = 2 }

public enum ToolConfigurationKind { Client, HostedServer, ProviderServer, DateTime, ResourceSearch, SkillDiscovery }

public readonly record struct ToolConfigurationKey(ToolConfigurationKind Kind, string Id = "");

public static class ChatToolConfiguration
{
    public static bool IsAsync(ChatMcpSettings settings, ToolConfigurationKey key) => key.Kind switch
    {
        ToolConfigurationKind.Client => settings.Tools.GetValueOrDefault(key.Id)?.Async == true,
        ToolConfigurationKind.HostedServer => settings.Servers.GetValueOrDefault(key.Id)?.Async == true,
        ToolConfigurationKind.DateTime => settings.DateTime.ToolOptions?.Async == true,
        ToolConfigurationKind.ResourceSearch => settings.ResourceSearch.ToolOptions?.Async == true,
        ToolConfigurationKind.SkillDiscovery => settings.SkillDiscovery.ToolOptions?.Async == true,
        _ => false
    };

    public static (ToolMethods Method, bool Search) Read(ChatMcpSettings settings, ToolConfigurationKey key)
    {
        if (key.Kind == ToolConfigurationKind.Client)
        {
            var tool = settings.Tools.GetValueOrDefault(key.Id);
            return (tool?.Method switch
            {
                "direct" => ToolMethods.Direct, "programmatic" => ToolMethods.Programmatic,
                "both" => ToolMethods.Direct | ToolMethods.Programmatic, _ => ToolMethods.Default
            }, tool?.Search == true);
        }
        var hosted = key.Kind switch
        {
            ToolConfigurationKind.HostedServer when settings.Servers.GetValueOrDefault(key.Id) is { } server =>
                new HostedToolOptions(server.AllowedCallers, server.DeferLoading),
            ToolConfigurationKind.DateTime => settings.DateTime.ToolOptions,
            ToolConfigurationKind.ResourceSearch => settings.ResourceSearch.ToolOptions,
            ToolConfigurationKind.SkillDiscovery => settings.SkillDiscovery.ToolOptions,
            _ => null
        };
        var method = ToolMethods.Default;
        if (hosted?.AllowedCallers?.Contains("direct") == true) method |= ToolMethods.Direct;
        if (hosted?.AllowedCallers?.Contains("programmatic") == true) method |= ToolMethods.Programmatic;
        return (method, hosted?.DeferLoading == true);
    }

    // Apply a one-column edit to all selected rows as one preference update.
    public static ChatMcpSettings Patch(ChatMcpSettings settings, IEnumerable<ToolConfigurationKey> keys,
        ToolMethods? method = null, bool? search = null, bool? asyncTool = null)
    {
        Dictionary<string, McpToolOptions>? tools = null;
        Dictionary<string, McpServerOptions>? servers = null;
        foreach (var key in keys.Distinct())
        {
            switch (key.Kind)
            {
                case ToolConfigurationKind.Client when key.Id != ChatMcpTurn.ToolSearchName:
                    tools ??= new(settings.Tools, StringComparer.Ordinal);
                    var tool = tools.GetValueOrDefault(key.Id) ?? new();
                    var next = new McpToolOptions(method switch
                    {
                        null => tool.Method, ToolMethods.Direct => "direct", ToolMethods.Programmatic => "programmatic",
                        ToolMethods.Direct | ToolMethods.Programmatic => "both", _ => null
                    }, search ?? tool.Search, asyncTool ?? tool.Async);
                    if (next.Method is null && !next.Search && !next.Async) tools.Remove(key.Id); else tools[key.Id] = next;
                    break;
                case ToolConfigurationKind.HostedServer:
                    servers ??= new(settings.Servers, StringComparer.Ordinal);
                    var server = servers.GetValueOrDefault(key.Id) ?? new();
                    servers[key.Id] = server with { AllowedCallers = Callers(server.AllowedCallers), DeferLoading = search ?? server.DeferLoading,
                        Async = asyncTool ?? server.Async };
                    break;
                case ToolConfigurationKind.DateTime:
                    settings = settings with { DateTime = settings.DateTime with { ToolOptions = Hosted(settings.DateTime.ToolOptions) } };
                    break;
                case ToolConfigurationKind.ResourceSearch:
                    settings = settings with { ResourceSearch = settings.ResourceSearch with { ToolOptions = Hosted(settings.ResourceSearch.ToolOptions) } };
                    break;
                case ToolConfigurationKind.SkillDiscovery:
                    settings = settings with { SkillDiscovery = settings.SkillDiscovery with { ToolOptions = Hosted(settings.SkillDiscovery.ToolOptions) } };
                    break;
            }
        }
        return settings with { Tools = tools ?? settings.Tools, Servers = servers ?? settings.Servers };

        HostedToolOptions Hosted(HostedToolOptions? options) => new(Callers(options?.AllowedCallers), search ?? options?.DeferLoading,
            asyncTool ?? options?.Async ?? false);
        string[]? Callers(string[]? saved) => method switch
        {
            null => saved, ToolMethods.Direct => ["direct"], ToolMethods.Programmatic => ["programmatic"],
            ToolMethods.Direct | ToolMethods.Programmatic => ["direct", "programmatic"], _ => null
        };
    }
}

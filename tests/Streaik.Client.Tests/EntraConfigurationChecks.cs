using System.Text.Json.Nodes;
using Streaik.Client;
using Streaik.Windows;

internal static class EntraConfigurationChecks
{
    public static void Run()
    {
        var deployment = new JsonObject
        {
            ["tenantId"] = "11111111-1111-1111-1111-111111111111",
            ["clientId"] = "22222222-2222-2222-2222-222222222222",
            ["gatewayBase"] = "https://gateway.example.test/prefix",
            ["gatewayScope"] = "api://gateway/access_as_user"
        };

        var gatewayOnly = EntraSettings.Parse(deployment.ToJsonString());
        if (gatewayOnly.AgentBackend is not null || gatewayOnly.McpBackend is not null || gatewayOnly.ContentBackend is not null
            || gatewayOnly.Gateway.AbsoluteUri != "https://gateway.example.test/prefix/")
            throw new InvalidOperationException("Gateway-only Entra configuration did not load correctly.");

        deployment["contentBase"] = "https://content.example.test/shared";
        ContentDisabled(deployment);
        deployment["contentScopes"] = new JsonArray("api://content/access_as_user", "api://content/extra", "api://content/access_as_user");
        if (EntraSettings.Parse(deployment.ToJsonString()).ContentBackend is not { BaseUrl.AbsoluteUri: "https://content.example.test/shared/", Scopes.Length: 2 })
            throw new InvalidOperationException("Entra did not load optional Content settings.");
        deployment["contentBase"] = "https://content.example.test/?query=unsupported";
        ContentDisabled(deployment);
        deployment["contentBase"] = "https://content.example.test";
        deployment["contentScopes"] = new JsonArray("api://content/access_as_user", "api://another/access_as_user");
        ContentDisabled(deployment);
        deployment["contentScopes"] = "not an array";
        ContentDisabled(deployment);
        deployment.Remove("contentBase");
        deployment["contentScopes"] = new JsonArray("api://content/access_as_user");
        ContentDisabled(deployment);
        deployment.Remove("contentScopes");

        deployment["mcpScope"] = "api://mcp/access_as_user";
        Rejects(deployment, "MCP scope without trusted runtime URL");
        deployment["mcpBase"] = "https://mcp.example.test/team/mcp";
        deployment["mcpScopes"] = new JsonObject { ["calendar"] = "api://calendar/access_as_user" };
        var mcp = EntraSettings.Parse(deployment.ToJsonString()).McpBackend;
        if (mcp is not { BaseUrl.AbsoluteUri: "https://mcp.example.test/team/mcp/", Scopes.Count: 2 }
            || mcp.Scopes["default"] != "api://mcp/access_as_user" || mcp.Scopes["calendar"] != "api://calendar/access_as_user")
            throw new InvalidOperationException("Entra did not load the configured MCP runtime scopes.");
        deployment["mcpScopes"] = new JsonObject { ["../calendar"] = "api://calendar/access_as_user" };
        Rejects(deployment, "invalid MCP profile");
        deployment.Remove("mcpScopes");
        deployment.Remove("mcpScope");
        deployment.Remove("mcpBase");

        deployment["agentsBase"] = "https://agents.example.test";
        Rejects(deployment, "agent base without scope");
        deployment["agentsScope"] = "api://gateway/access_as_user";
        Rejects(deployment, "shared Gateway and Agents scopes");
        deployment["agentsScope"] = "api://agents/access_as_user";
        var both = EntraSettings.Parse(deployment.ToJsonString());
        if (both.AgentBackend is not { Scope: "api://agents/access_as_user", BaseUrl.AbsoluteUri: "https://agents.example.test/" })
            throw new InvalidOperationException("Entra did not load the configured agent backend.");

        deployment.Remove("agentsBase");
        Rejects(deployment, "agent scope without base");
        deployment.Remove("agentsScope");
        deployment["gatewayBase"] = "http://localhost:5000";
        Rejects(deployment, "loopback Gateway");
        deployment.Remove("gatewayBase");
        Rejects(deployment, "missing Gateway URL");
        deployment["gatewayBase"] = "https://gateway.example.test/";
        deployment.Remove("gatewayScope");
        Rejects(deployment, "missing Gateway scope");
    }

    private static void Rejects(JsonObject deployment, string scenario)
    {
        try { EntraSettings.Parse(deployment.ToJsonString()); }
        catch (ClientFailure) { return; }
        throw new InvalidOperationException($"Entra accepted {scenario}.");
    }

    private static void ContentDisabled(JsonObject deployment)
    {
        if (EntraSettings.Parse(deployment.ToJsonString()).ContentBackend is not null)
            throw new InvalidOperationException("Invalid optional Content settings must leave Entra usable without Central storage.");
    }
}

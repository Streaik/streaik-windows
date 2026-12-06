# streaik-windows

A native WinUI 3 AI runtime for Windows 11 x64.

## Windows editions

| App | Sample | Publish edition | Runtime options |
| --- | --- | --- | --- |
| Streaik Lite | LiteByok | `LiteByok` | Direct BYOK plus independently optional hosted Gateway and agent backend. No bundled runtimes. |
| Streaik | BundledByok | `Byok` | Direct BYOK, bundled Gateway and Agents, and independently optional hosted Gateway and agent backend. |
| Streaik Azure Auth | AzureAuth | `Entra` | Microsoft Entra sign-in with a required remote Gateway and optional remote Agents. No local provider keys, Direct route, or bundled runtimes. |

Streaik Lite replaces Streaik Direct and Streaik Light. Omit both URLs for Direct-only, set `GatewayUrl` to also enable the hosted Gateway, or set `AgentBackendUrl` to also enable hosted Agents. With both URLs, all three are supported. Only configure hosted services you trust with your requests and provider keys.

The published Lite app keeps the existing Light profile. The old Direct app's separate local profile is not moved or deleted.

Open **Settings → Routes** to enable or disable the routes supplied by this edition. At least one Direct or Gateway route stays on. Agents is optional and does not count toward that minimum. Azure Auth always keeps Gateway on. Lite and Azure Auth show the configured service URLs. Direct has no single URL; its destination is determined by the provider and protocol.

Turning off **Agents** disables execution on the agent backend, not browsing the configured agent catalog or fetching definitions. A central agent can still run on a compatible Direct or Gateway route.

Streaik Bundle shows **Direct**, **Local**, **Cloud** (when configured), and a single **Agents** execution switch. Only the configured Cloud Gateway URL is shown. Fresh installs enable all available options and chat defaults to **Route → Gateway → Local → /api/chat**. Choose Local or Cloud under Gateway or Agents in the Route menu to select the execution source and protocol. Enabling Cloud does not select Cloud execution, and disabling Local does not silently send execution to Cloud. Existing Local, Hosted, and Off preferences carry over; for profiles with separate Cloud switches, the configured Cloud Gateway preference takes precedence. Without a Cloud Gateway endpoint, the prior Cloud Agents preference is used.

When Cloud is enabled and has an agent endpoint, the Bundle reads the agent catalog and definitions from Cloud, even if Agents execution is off or set to Local. For local Agents execution, the app downloads the selected definition and sends it to the local runtime. If Cloud is disabled or has no agent endpoint, the app reads the Local catalog when Local is enabled. If a configured, enabled Cloud catalog is unavailable, the app reports it rather than silently switching catalogs. The local agent service can stay running for catalog reads even when it is not offered as an execution route. Only configure Cloud services you trust with applicable provider keys and requests.

## Skills in chat

For a Gateway chat, open **Chat settings → Skills** to search for and enable skills from your local library and the connected gateway. Existing local skills and new imports start disabled. Skills created in the local editor start enabled.

- **Default / Client:** The chat request lists enabled skills by name, ID, and description. The Windows client supplies instructions and resources when requested through the skill tools. API Chat asks for approval before running them. Bundled scripts can be read, not launched by the skill tools.
- **Hosted:** The active gateway (bundled or cloud) executes the skill tools. Windows sends enabled local skills as ZIP bundles and centrally managed skills as references. Only use Hosted with a gateway you trust with those bundles.

These chat settings do not apply to Direct or Agents routes, and they are separate from provider-specific shell skill settings.

## Build and configure samples

Open this repo in VS Code and select **Streaik Lite**, **Streaik**, or **Azure Auth**. For Lite, leave both optional URL prompts blank to debug a Direct-only build. The App-agents JSON path is optional for all three profiles; leave it blank to embed [the shared defaults](samples/shared/app-agents.json). In Visual Studio, open [the solution](Streaik.Windows.slnx) and choose the sample as the startup project. The Lite sample defaults to Direct-only when built without endpoint properties.

From this repo in PowerShell, for example:

```powershell
.\samples\Build-Sample.ps1 -Sample LiteByok
.\samples\Build-Sample.ps1 -Sample LiteByok -GatewayUrl 'https://gateway.example.com/'
.\samples\Prepare-BundledByok.ps1 -GatewayUrl 'https://gateway.example.com/' -AgentBackendUrl 'https://agents.example.com/' -AppAgentsConfig .\samples\shared\app-agents.json
.\samples\Build-Sample.ps1 -Sample AzureAuth
```

The Bundle staging script builds the app and stages Gateway and Agents from sibling repos or from both trusted standalone runtime directories supplied with `-GatewayRuntime` and `-AgentsRuntime`. Hosted URL options do not change what gets bundled.

All three sample projects also accept the MSBuild property `StreaikAppAgentsConfig` when building directly. The Lite and Bundle projects accept `StreaikGatewayUrl` and `StreaikAgentBackendUrl`. Supply base URLs, not individual route URLs: HTTPS is required except for HTTP to `localhost` or a loopback IP. URLs must not contain credentials, a query string, or a fragment.

For Azure Auth, copy [the Entra deployment example](samples/entra.example.json) to `samples/Streaik.Windows.AzureAuth/entra.local.json` and populate `tenantId`, `clientId`, `gatewayBase`, and `gatewayScope`. The sample copies it to its output as `entra.json`. Either supply both `agentsBase` and `agentsScope` or omit both; they are not needed for gateway-only sign-in. When present, the Agents scope must be distinct from the Gateway scope. Both services require remote HTTPS URLs.

## Publish

[`publish.ps1`](publish.ps1) produces a self-contained directory and ZIP. It accepts `-AppAgentsConfig` for every edition and optional `-GatewayUrl` / `-AgentBackendUrl` for `LiteByok` and `Byok`. `Byok` still requires both runtime ZIPs and their pinned SHA-256 hashes. `Entra` takes its deployment JSON through `-EntraConfig`.

```powershell
.\publish.ps1 -Edition LiteByok -Output .\artifacts\Streaik-Lite-DirectOnly
.\publish.ps1 -Edition LiteByok -Output .\artifacts\Streaik-Lite `
    -GatewayUrl 'https://gateway.example.com/' -AgentBackendUrl 'https://agents.example.com/'
```

The rolling Windows release publishes `streaik-lite-windows-x64.zip` with both hosted URLs configured and `streaik-windows-x64.zip` with the bundled runtimes. Azure Auth remains a separate publish option for Entra deployments.

# streaik-windows

A native WinUI 3 AI runtime for Windows 11 x64.

## Windows editions

| App | Sample | Publish edition | Runtime options |
| --- | --- | --- | --- |
| Streaik Direct | DirectByok | `DirectByok` | Direct BYOK only; no Gateway or agent service configuration or bundled runtimes. |
| Streaik Light | CloudByok | `CloudByok` | Direct BYOK plus independently optional hosted Gateway and agent backend. No bundled runtimes. |
| Streaik | BundledByok | `Byok` | Direct BYOK, bundled Gateway and Agents, and independently optional hosted Gateway and agent backend. |
| Streaik Azure Auth | AzureAuth | `Entra` | Microsoft Entra sign-in with a required remote Gateway and optional remote Agents. No local provider keys, Direct route, or bundled runtimes. |

Direct inference is not implemented yet. A Direct build, or a Light build with both URLs omitted, shows only the Direct placeholder in the chat route menu. Existing Gateway routes still default to `/api/chat`.

In Streaik Bundle, **Settings → General → Connection → Runtime source** defaults to **Local**. **Hosted** is offered when at least one hosted URL was supplied; it stops the bundled services and connects only to the configured hosted endpoints, with no local fallback. Only choose Hosted for services you trust with your requests and provider keys. **Off** disables both services. An existing preference to turn off bundled runtimes stays Off until you choose a source.

## Build and configure samples

Open this repo in VS Code and select one of the four launch profiles. Leave the optional URL fields blank to omit those endpoints. The App-agents JSON path is optional for all four profiles; leave it blank to embed [the shared defaults](samples/shared/app-agents.json).

From this repo in PowerShell, for example:

```powershell
.\samples\Build-Sample.ps1 -Sample DirectByok
.\samples\Build-Sample.ps1 -Sample CloudByok -GatewayUrl 'https://gateway.example.com/'
.\samples\Prepare-BundledByok.ps1 -GatewayUrl 'https://gateway.example.com/' -AgentBackendUrl 'https://agents.example.com/' -AppAgentsConfig .\samples\shared\app-agents.json
.\samples\Build-Sample.ps1 -Sample AzureAuth
```

The Bundle staging script builds the app and stages Gateway and Agents from sibling repos or from both trusted standalone runtime directories supplied with `-GatewayRuntime` and `-AgentsRuntime`. Hosted URL options do not change what gets bundled.

All four sample projects also accept the MSBuild property `StreaikAppAgentsConfig` when building directly. The Light and Bundle projects accept `StreaikGatewayUrl` and `StreaikAgentBackendUrl`. Supply base URLs, not individual route URLs: HTTPS is required except for HTTP to `localhost` or a loopback IP. URLs must not contain credentials, a query string, or a fragment.

For Azure Auth, copy [the Entra deployment example](samples/entra.example.json) to `samples/Streaik.Windows.AzureAuth/entra.local.json` and populate `tenantId`, `clientId`, `gatewayBase`, and `gatewayScope`. The sample copies it to its output as `entra.json`. Either supply both `agentsBase` and `agentsScope` or omit both; they are not needed for gateway-only sign-in. When present, the Agents scope must be distinct from the Gateway scope. Both services require remote HTTPS URLs.

## Publish

[`publish.ps1`](publish.ps1) produces a self-contained directory and ZIP. It accepts `-AppAgentsConfig` for every edition and `-GatewayUrl` / `-AgentBackendUrl` only for `CloudByok` and `Byok`. `Byok` still requires both runtime ZIPs and their pinned SHA-256 hashes. `Entra` takes its deployment JSON through `-EntraConfig`.

```powershell
.\publish.ps1 -Edition DirectByok -Output .\artifacts\Streaik-Direct
.\publish.ps1 -Edition CloudByok -Output .\artifacts\Streaik-Light -GatewayUrl 'https://gateway.example.com/'
```

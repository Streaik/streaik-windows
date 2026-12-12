
# streaik-windows

A native AI chat client for Windows 11, built with WinUI 3, with direct provider access, local and cloud runtimes, Agents, [Model Context](https://modelcontextprotocol.io/), [Skills](https://agentskills.io/) and [Plugins](https://agent-plugins.org/).

Connect directly to AI providers or run a complete AI gateway and Agent runtime on your own PC.

![streaik-windows](./assets/screenshot_windows.png)

## Features

- **Streaming chat** with rich response rendering
- **Provider and model switching** across direct, local and cloud APIs
- **Multi-protocol routing** with API Chat, Responses, Messages and Chat Completions
- **Model discovery** with catalogs, favorites and filters
- **Agents** with local and remote execution
- **Decisions** with intelligent model and route selection
- **Steering and message queues** during agent execution
- **MCP** tools, resources and prompts
- **Tool execution** with approvals and execution activity
- **Windows local plugins** for search, clipboard, windows and capture, OCR, system information, app launching and PowerShell
- **Skills** with local and centrally managed instructions
- **Files** with document decoding and conversation attachments
- **Conversation history** with local persistence
- **Speech** with synthesis and audio playback
- **Usage tracking** with token consumption and performance metrics
- **Authentication** with BYOK or Microsoft Entra
- **Native Windows UI** with light, dark and high-contrast themes

## Editions

| | Standard | Lite | Entra |
|---|---|---|---|
| Provider direct | ✓ | ✓ | |
| Cloud gateway | ✓ | ✓ | ✓ |
| Local gateway | ✓ | | |

**Standard** includes the AI gateway and Agent runtime. Both run locally on your PC without requiring separately installed services.  
**Lite** is a lightweight standalone client with direct provider access and optional connections to remote Gateway and Agents runtimes.  
Both **Standard** and **Lite** use the Bring Your Own Key (BYOK) model. 

A separate Microsoft Entra edition is available for centrally managed enterprise deployments.

## Download

[Download the latest Windows release](https://github.com/Streaik/streaik-windows/releases/latest)

Requires Windows 11 x64.

## Windows local plugins

Enable plugins individually in the app's local plugin settings. These tools run on your PC and are offered on the **Gateway → API Chat** route, using its existing tool approvals. They are off by default. The native capture picker, when used, selects a window or screen; it is not another approval dialog.

| Plugin | Example tool call (name and JSON arguments) |
|---|---|
| Windows Search | **local_windows_search** — `{ "query": "kind:document budget", "limit": 20 }`. Also accepts `ext:pdf invoice`; only indexed locations are searched. |
| Windows Clipboard | **local_clipboard_get** — `{}`. For text writes, **local_clipboard_set** accepts `{ "text": "Example" }`. The plugin also reads and copies images and local file references. |
| Windows Window Inspector | **local_windows_capture** — `{ "source": "picker" }`. For a direct capture or window action, use the exact `windowHandle` string and `processId` from the window tools, or the `screenId` from the screen list for screen capture. |
| Windows OCR | **local_ocr_recognize_text** — `{ "path": "C:\\Users\\Alice\\Pictures\\error.png", "language": "en-US" }`. Install recognition languages in Windows Settings; **local_ocr_list_languages** lists those available. |
| Windows System Information | **local_system_list_processes** — `{ "query": "notepad", "limit": 10 }`. CPU time is cumulative, not CPU utilization. |
| Windows App Launcher | **local_apps_list** — `{ "query": "notepad" }`. Use its exact app ID with the launcher. Launching an app or opening a URL is a real Windows action. |
| PowerShell | **local_powershell_execute** — `{ "script": "Get-Date -Format o", "timeoutMs": 60000 }`. Scripts run without a sandbox, with the Windows user's permissions. |

The [Windows tool catalog](src/Streaik.Client/Data/windows-tool-definitions.json) lists all 23 tool contracts and their options. Search requires the Windows Search service and index; an empty result does not prove a file is missing. Windows Notifications and the separate Files plugin are not included in this port.

Tool results can contain private desktop data. The **Tool Output Filter** controls which text and images are sent to the model; changing it does not erase local history. The shared client limits are 2,097,152 characters for a JSON argument object and 33,554,432 characters for a JSON result. Each tool's native limits still apply.

For an interactive smoke test, use a test window and non-sensitive local fixtures: run an AQS query against an indexed folder, read a test string from the clipboard, cancel the capture picker and then capture the test window, and recognize a test image with an installed OCR language. Check that declining the existing gateway approval has no side effects and that disabling **Images** withholds capture bytes from the model.

## Related projects

- [Web](https://github.com/Streaik/streaik-web)
- [Gateway](https://github.com/Streaik/streaik-gateway)
- [Agents](https://github.com/Streaik/streaik-agents)

Web app: https://chat.streaik.com

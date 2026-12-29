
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
- **Local tools** for search, clipboard, windows and capture, OCR, system information, app launching, PowerShell and more
- **Skills** with local and centrally managed instructions
- **Files** with document decoding and conversation attachments
- **Conversation history** with Local or Cloud storage
- **Background conversations** with concurrent execution, live progress and interactive approvals
- **Speech** with synthesis and audio playback
- **Usage tracking** with token consumption and performance metrics
- **Authentication** with BYOK or Microsoft Entra
- **Native Windows UI** with light, dark and high-contrast themes

## 

| Edition | [Standard](https://github.com/Streaik/streaik-windows/releases/download/latest/streaik-windows-x64.zip) | [Lite](https://github.com/Streaik/streaik-windows/releases/download/latest/streaik-lite-windows-x64.zip) | Entra |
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

## Related projects

- [Web](https://github.com/Streaik/streaik-web)
- [Gateway](https://github.com/Streaik/streaik-gateway)
- [Agents](https://github.com/Streaik/streaik-agents)

Web: https://chat.streaik.com

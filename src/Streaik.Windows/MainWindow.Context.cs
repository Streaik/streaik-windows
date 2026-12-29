using System.Globalization;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private RequestContext? _activeRequestContext => CurrentRun?.Context;
    private (Conversation Conversation, RequestContext? Context, ReplyAccumulator Reply)? _mcpContextReply;

    private RequestContext? CaptureContext(ChatTarget target) => target is ChatTarget.Gateway or ChatTarget.Direct
        ? RequestContext.Capture(App.DisplayName, L.Language,
            Shell.ActualTheme == ElementTheme.Dark, _edition.UserIdentity,
            TimeZoneInfo.Local, RegionInfo.CurrentRegion.TwoLetterISORegionName,
            _preferences.ShareSystemContext, _preferences.ShareUserContext)
        : null;

    private async Task ShowContextAsync()
    {
        if (!CanShowSettings) return;
        var mcp = _activeMcpTurn ?? (_turn is null ? CaptureChatMcp(ActiveChatRoute, preview: true) : null);
        var upcoming = ActiveChatRoute is { } route ? CaptureContext(route.Target) : null;
        var snapshot = _mcpContextReply is { } captured && ReferenceEquals(captured.Conversation, _conversation) ? captured.Reply.McpContext : null;
        var context = _activeRequestContext ?? (snapshot is { Count: > 0 } ? _mcpContextReply?.Context : mcp is null ? upcoming : mcp.Apply(upcoming));
        const string omitted = "Hosted Agents use their own instructions. Streaik doesn’t send this context on the Agents route.";
        var tabs = new List<(string Label, FrameworkElement Panel)>();
        var showSystem = _preferences.ShareSystemContext;
        var configuredMcp = mcp?.HostedPreview.Where(tool => tool.GetProperty("type").ValueEquals("mcp")).ToArray() ?? [];
        if (showSystem) tabs.Add((L.Text("System"), BuildSection(L.Text("SystemContext"), context?.SystemText(indented: true))));
        if (context?.McpContext.Count > 0 || context?.McpResourceInstructions is not null || configuredMcp.Length > 0 || snapshot is { Count: > 0 })
        {
            var sections = new StackPanel { Spacing = 8 };
            foreach (var block in context?.McpContext ?? [])
                AddServer(block, L.Text("Client"));
            if (snapshot is not null)
                foreach (var (location, blocks) in snapshot)
                    foreach (var block in blocks) AddServer(block, location == "gateway" ? "Gateway" : "Agent");
            if (context?.McpResourceInstructions is { } instructions)
            {
                sections.Children.Add(SettingsHeading(L.Text("ResourceSearchdc73a")));
                sections.Children.Add(BodyText(instructions));
            }
            foreach (var tool in configuredMcp)
            {
                var options = tool.GetProperty("options");
                var label = options.GetProperty("server_label").GetString();
                if (snapshot?.Values.Any(blocks => blocks.Any(block => block.ModelContextProtocolServer.ServerLabel == label)) == true) continue;
                sections.Children.Add(Caption(label ?? "MCP"));
                sections.Children.Add(BodyText(options.TryGetProperty("execution", out var execution) && execution.ValueEquals("server")
                    ? "Discovery is managed by the provider." : "Host context not yet available."));
            }
            tabs.Add(("MCP", sections));

            void AddServer(Streaik.Tools.McpContextBlock block, string location)
            {
                var server = block.ModelContextProtocolServer;
                sections.Children.Add(new Expander { Header = $"{server.Title ?? server.Name ?? server.ServerId ?? server.ServerLabel} · {location}",
                    Content = JsonViewer.ForText(block.ToText(indented: true), "MCP"), HorizontalAlignment = HorizontalAlignment.Stretch });
            }
        }
        if (_preferences.ShareUserContext)
            tabs.Add((L.Text("User"), BuildSection(L.Text("UserContext"), context?.UserText(indented: true))));
        if (mcp is { HasTools: true })
        {
            var tools = new StackPanel { Spacing = 8 };
            foreach (var tool in mcp.Tools)
            {
                var body = new StackPanel { Spacing = 6 };
                if (tool.DisplayName is not null) body.Children.Add(BodyText(tool.Name));
                if (tool.Source is not null) body.Children.Add(Caption(tool.Source));
                if (tool.Description.Length != 0) body.Children.Add(BodyText(tool.Description));
                body.Children.Add(JsonViewer.ForText(JsonSerializer.Serialize(tool.Schema, new JsonSerializerOptions { WriteIndented = true }), L.Text("InputSchema")));
                if (tool.OutputSchema is { } output)
                {
                    body.Children.Add(Caption(L.Text("OutputSchema")));
                    body.Children.Add(JsonViewer.ForText(JsonSerializer.Serialize(output, new JsonSerializerOptions { WriteIndented = true }), L.Text("OutputSchema")));
                }
                tools.Children.Add(new Expander { Header = tool.DisplayName ?? tool.Name, Content = body, HorizontalAlignment = HorizontalAlignment.Stretch });
            }
            var hosted = mcp.HostedPreview;
            foreach (var tool in hosted)
            {
                var options = tool.GetProperty("options");
                var kind = tool.GetProperty("type").GetString();
                var title = options.TryGetProperty("server_label", out var name) ? name.GetString()
                    : L.Text(kind switch { "date_time" => "DateTimeTool", "tool_search" => "ToolSearch", "skill_discovery" => "SkillDiscovery", _ => "ResourceSearch" });
                tools.Children.Add(new Expander { Header = title, Content = JsonViewer.ForText(
                    JsonSerializer.Serialize(tool, new JsonSerializerOptions { WriteIndented = true }), "Tool options"), HorizontalAlignment = HorizontalAlignment.Stretch });
            }
            tabs.Add(($"Tools ({mcp.Tools.Count + hosted.Length})", tools));
        }
        await ShowSettingsDialogAsync(L.Text("Context"), tabs.Count > 0
            ? TopSections(L.Text("ContextSections"), tabs.ToArray()) : BodyText(L.Text("NoAdditionalContext")), 600, 400);

        FrameworkElement BuildSection(string name, string? json) => json is null
            ? BodyText(context is null ? omitted : L.Text("NoAdditionalContext")) : JsonViewer.ForText(json, name);
    }
}

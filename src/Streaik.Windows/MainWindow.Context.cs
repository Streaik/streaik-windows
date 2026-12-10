using System.Globalization;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private RequestContext? _activeRequestContext;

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
        var context = _activeRequestContext ?? (mcp is null ? upcoming : mcp.Apply(upcoming));
        const string omitted = "Hosted Agents use their own instructions. Streaik doesn’t send this context on the Agents route.";
        var tabs = new List<(string Label, FrameworkElement Panel)>();
        var showSystem = _preferences.ShareSystemContext;
        var hasResources = context?.McpResourceCatalog is not null || context?.McpResourceInstructions is not null;
        var system = showSystem ? BuildSection(L.Text("SystemContext"), context?.SystemText(indented: true)) : null;
        if (hasResources)
        {
            var sections = new StackPanel { Spacing = 8 };
            if (system is not null) sections.Children.Add(system);
            if (context?.McpCatalogText(indented: true) is { } json)
            {
                sections.Children.Add(SettingsHeading(L.Text("MCPResourceCatalog")));
                sections.Children.Add(JsonViewer.ForText(json, L.Text("MCPResourceCatalog")));
            }
            if (context?.McpResourceInstructions is { } instructions)
            {
                sections.Children.Add(SettingsHeading(L.Text("ResourceSearchdc73a")));
                sections.Children.Add(BodyText(instructions));
            }
            system = sections;
        }
        if (system is not null) tabs.Add((showSystem ? L.Text("System") : "MCP", system));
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

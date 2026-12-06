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
        ? RequestContext.Capture(App.DisplayName, CultureInfo.CurrentUICulture.TwoLetterISOLanguageName,
            Shell.ActualTheme == ElementTheme.Dark, _edition.UserIdentity, DateTimeOffset.UtcNow,
            TimeZoneInfo.Local, RegionInfo.CurrentRegion.TwoLetterISORegionName)
        : null;

    private async Task ShowContextAsync()
    {
        if (!CanShowSettings) return;
        var mcp = _activeMcpTurn ?? (_turn is null ? CaptureChatMcp(ActiveChatRoute) : null);
        var upcoming = ActiveChatRoute is { } route ? CaptureContext(route.Target) : null;
        var context = _activeRequestContext ?? (mcp is null ? upcoming : mcp.Apply(upcoming));
        const string omitted = "Hosted Agents use their own instructions. Streaik doesn’t send this context on the Agents route.";
        FrameworkElement system = BuildSection("System context", context?.SystemText(indented: true));
        if (context is not null && (context.McpResourceCatalog is not null || context.McpResourceInstructions is not null))
        {
            var sections = new StackPanel { Spacing = 8 };
            sections.Children.Add(system);
            if (context.McpCatalogText(indented: true) is { } json)
            {
                sections.Children.Add(SettingsHeading("MCP resource catalog"));
                sections.Children.Add(JsonViewer.ForText(json, "MCP resource catalog"));
            }
            if (context.McpResourceInstructions is { } instructions)
            {
                sections.Children.Add(SettingsHeading("Resource Search"));
                sections.Children.Add(BodyText(instructions));
            }
            system = sections;
        }
        var tabs = new List<(string Label, FrameworkElement Panel)>
        {
            ("System", system),
            ("User", BuildSection("User context", context?.UserText(indented: true)))
        };
        if (mcp is { HasTools: true })
        {
            var tools = new StackPanel { Spacing = 8 };
            foreach (var tool in mcp.Tools)
            {
                var body = new StackPanel { Spacing = 6 };
                if (tool.DisplayName is not null) body.Children.Add(BodyText(tool.Name));
                if (tool.Source is not null) body.Children.Add(Caption(tool.Source));
                if (tool.Description.Length != 0) body.Children.Add(BodyText(tool.Description));
                body.Children.Add(JsonViewer.ForText(JsonSerializer.Serialize(tool.Schema, new JsonSerializerOptions { WriteIndented = true }), "Input schema"));
                if (tool.OutputSchema is { } output)
                {
                    body.Children.Add(Caption("Output schema"));
                    body.Children.Add(JsonViewer.ForText(JsonSerializer.Serialize(output, new JsonSerializerOptions { WriteIndented = true }), "Output schema"));
                }
                tools.Children.Add(new Expander { Header = tool.DisplayName ?? tool.Name, Content = body, HorizontalAlignment = HorizontalAlignment.Stretch });
            }
            var hosted = mcp.HostedPreview;
            foreach (var tool in hosted)
            {
                var options = tool.GetProperty("options");
                var kind = tool.GetProperty("type").GetString();
                var title = options.TryGetProperty("server_label", out var name) ? name.GetString() : kind == "tool_search" ? "Tool Search" : "Resource Search";
                tools.Children.Add(new Expander { Header = title, Content = JsonViewer.ForText(
                    JsonSerializer.Serialize(tool, new JsonSerializerOptions { WriteIndented = true }), "Tool options"), HorizontalAlignment = HorizontalAlignment.Stretch });
            }
            tabs.Add(($"Tools ({mcp.Tools.Count + hosted.Length})", tools));
        }
        await ShowSettingsDialogAsync("Context", TopSections("Context sections", tabs.ToArray()), 600, 400);

        FrameworkElement BuildSection(string name, string? json) => json is null ? BodyText(omitted) : JsonViewer.ForText(json, name);
    }
}

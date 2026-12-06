using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    // Measure against the arranged content pane, outside any ScrollViewer. Applying
    // MaxWidth to a stretched ScrollViewer child does not reliably center it in WinUI.
    private static Grid CenterColumn(FrameworkElement column, double maxWidth)
    {
        var viewport = new Grid();
        column.HorizontalAlignment = HorizontalAlignment.Center;
        viewport.Children.Add(column);
        viewport.SizeChanged += (_, e) => column.Width = Math.Min(maxWidth, e.NewSize.Width);
        return viewport;
    }

    private FrameworkElement BuildPage(string id)
    {
        var title = MainPages.Concat(MorePages).First(p => p.Id == id).Label;
        var heading = BodyText(title);
        heading.Style = (Style)Application.Current.Resources["TitleTextBlockStyle"];
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level1);
        if (id is "models" or "providers") return BuildCardCatalog(id, heading);
        if (id == "agents") return BuildAgentsPage(heading);
        if (id == "skills") return BuildSkillsPage(heading);
        if (id == "images") return BuildImagesPage(heading);
        if (id == "videos") return BuildVideosPage(heading);

        var panel = new StackPanel { Padding = new(22, 16, 22, 22), Spacing = 14 };
        panel.Children.Add(heading);
        var (header, detail) = id switch
        {
            "videos" => ("Video generation", "Video generation, job tracking and playback are not wired yet."),
            "transcriptions" => ("Transcription", "File transcription and live dictation are not wired yet."),
            "speech" => ("Speech synthesis", "Speech generation and audio playback are not wired yet."),
            "mcp" => ("MCP servers", "Server discovery, tool approvals and resource browsing are not wired yet."),
            "files" => ("Local file library", "Importing and reusing files is not wired yet."),
            _ => ("Plugins", "Plugin discovery and management are not wired yet.")
        };
        panel.Children.Add(SettingsGroup(header, "Not available in this version", BodyText(detail)));
        return CenterColumn(new ScrollViewer { Content = panel, HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalContentAlignment = HorizontalAlignment.Stretch }, 960);
    }

    private void StartCatalogChat(ChatTarget target, CatalogItem item)
    {
        if (!CanChangeConnection) return;
        var hosted = target == ChatTarget.Agents;
        _agentMode = hosted;
        if (hosted)
        {
            _selectedAgentKey = RemoteAgentPrefix + item.Id;
            _requestedAgentRoute = new(ChatTarget.Agents, ChatProtocol.ApiChat);
        }
        ResetConversation();
        if (!hosted)
        {
            _selectedModelId = item.Id;
            _restoredModelRoute = target == ChatTarget.Direct && Direct is { } direct
                && direct.Routes(new[] { item }) is [var first, ..]
                ? new(ChatTarget.Direct, direct.Supports(item, ModelChatRoute.Protocol) ? ModelChatRoute.Protocol : first)
                : new(ChatTarget.Gateway, _preferences.GatewayProtocol);
            ResetWelcome();
        }
        LoadChatAgentDetails();
        ShowPage("chat");
        _prompt.Focus(FocusState.Programmatic);
    }

    private static bool ChatOptionsForGateway(CatalogItem model) => string.IsNullOrEmpty(model.Type)
        || model.Type is "language" or "chat" || model.Id.Contains("/agent/", StringComparison.Ordinal);
}

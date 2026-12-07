using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Streaik.Client;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private FrameworkElement BuildAgentLaunchControl(AppAgentEntry entry, AgentLaunchTarget[] targets)
    {
        var name = entry.Definition.Name;
        if (targets.Length == 0)
            return Disabled(Icon.Play, L.Ref("OpenAgentWorkflow", name), L.Ref("NoRunnableAgentModels"));

        if (targets is [var target])
        {
            var (icon, labelKey) = LaunchAppearance(target.Destination);
            var label = L.Ref(labelKey, name);
            return UnavailableReason(target) is { } reason ? Disabled(icon, label, reason)
                : IconButton(label, icon, (_, _) => OpenAgentDestination(entry, target));
        }

        var button = IconButton(L.Ref("OpenAgentWorkflow", name), Icon.Play);
        var flyout = new MenuFlyout();
        foreach (var choice in targets)
        {
            var (icon, labelKey) = LaunchAppearance(choice.Destination);
            var label = L.Ref(labelKey, name);
            var item = new MenuFlyoutItem { Icon = FluentIconOf(icon) };
            if (UnavailableReason(choice) is { } reason)
            {
                item.IsEnabled = false;
                item.Localize(MenuFlyoutItem.TextProperty, "UnavailableAgentWorkflow", label, reason);
            }
            else
            {
                item.Localize(MenuFlyoutItem.TextProperty, label);
                item.Click += (_, _) => OpenAgentDestination(entry, choice);
            }
            flyout.Items.Add(item);
        }
        button.Flyout = flyout;
        return button;

        static FrameworkElement Disabled(Icon icon, LocalizedText label, LocalizedText reason)
        {
            var disabled = IconButton(label, icon).Localize(AutomationProperties.HelpTextProperty, reason);
            disabled.IsEnabled = false;
            // The wrapper receives pointer input for the tooltip even though the button is disabled.
            return new Border { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), Child = disabled }
                .Localize(ToolTipService.ToolTipProperty, "UnavailableAgentWorkflow", label, reason);
        }
    }

    private LocalizedText? UnavailableReason(AgentLaunchTarget target)
    {
        if (target.Destination == AgentDestination.Chat) return null;
        if (target.Destination == AgentDestination.Transcriptions) return L.Ref("NotAvailableInThisVersion");
        return _edition.Gateway is null || target.PickModels(MediaAgentDestination(target.Destination).Models, multiple: false).Length == 0
            ? L.Ref("NoCompatibleAgentWorkflowModels") : null;
    }

    private static (Icon Icon, string LabelKey) LaunchAppearance(AgentDestination destination) => destination switch
    {
        AgentDestination.Images => (Icon.Image, "OpenAgentImages"),
        AgentDestination.Videos => (Icon.Video, "OpenAgentVideos"),
        AgentDestination.Speech => (Icon.Speaker2, "OpenAgentSpeech"),
        AgentDestination.Transcriptions => (Icon.Mic, "OpenAgentTranscriptions"),
        _ => (Icon.Chat, "StartChat")
    };

    private (string Page, string Role, IEnumerable<CatalogItem> Models) MediaAgentDestination(AgentDestination destination) => destination switch
    {
        AgentDestination.Images => ("images", AppAgentRole.Image, ImageModels),
        AgentDestination.Videos => ("videos", AppAgentRole.Video, VideoModels),
        AgentDestination.Speech => ("speech", AppAgentRole.Speech, SpeechModels),
        _ => throw new ArgumentOutOfRangeException(nameof(destination))
    };

    private void OpenAgentDestination(AppAgentEntry entry, AgentLaunchTarget target)
    {
        if (_closed || !CanChangeConnection) return;
        if (target.Destination == AgentDestination.Chat)
        {
            var definition = entry.Definition;
            // Gateway is the normal default, but a matching language variant may be Direct-only.
            var gatewayMatch = _edition.Gateway is not null
                && AgentChatRoute.GatewayModel(definition, GatewayChatModels, null, useCatalogTypes: true) is not null;
            AgentChatRoute? route = !gatewayMatch && DirectRoutesForAgent(definition, useCatalogTypes: true) is [var direct, ..]
                ? new(ChatTarget.Direct, direct) : null;
            StartAgentChat(entry.Key, route);
            return;
        }
        if (target.Destination == AgentDestination.Transcriptions || _edition.Gateway is null) return;

        var (page, role, catalog) = MediaAgentDestination(target.Destination);
        var multiple = SelectorFor(AppAgentRole.SelectModel) is not null;
        var selected = target.PickModels(catalog, multiple);
        if (selected.Length == 0) return;

        // Preserve the default path (including image/video instructions) when it would pick
        // exactly these models. For other agents, just prefill the existing workflow picker.
        var useDefault = ResolveAppAgent(role)?.Key == entry.Key && selected.SequenceEqual(PickedItems(catalog,
            entry.Definition.ConfiguredModels.Where(model => model.Type != "decision").Select(model => model.Id).ToArray(), multiple)
            .Select(model => model.Id));
        List<string>? selection = useDefault ? null : [.. selected];
        switch (target.Destination)
        {
            case AgentDestination.Images: _imageModelSelection = selection; break;
            case AgentDestination.Videos: _videoModelSelection = selection; break;
            case AgentDestination.Speech: _speechSelection = selection; break;
        }
        ShowPage(page);
    }
}

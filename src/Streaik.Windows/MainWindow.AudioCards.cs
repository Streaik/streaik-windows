using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private Grid AudioCardHeader(string modelId, MenuFlyoutItem delete, string? displayName = null, string? sourceName = null)
    {
        var title = SettingsHeading(displayName ?? modelId);
        title.TextWrapping = TextWrapping.NoWrap;
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        title.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level3);
        ToolTipService.SetToolTip(title, sourceName is null ? modelId : $"{modelId}\n{sourceName}");

        var header = new Grid { ColumnSpacing = 6 };
        header.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var identity = new Grid();
        identity.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        identity.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        if (_preferences.ShowProviderLogo && ChatDecisions.QualifiedProvider(modelId) is { } providerId && ProviderDirectory.Find(providerId) is { } provider)
        {
            identity.Children.Add(new ProviderLogo(provider, loaded =>
                title.Text = displayName ?? ReplyIdentity.DisplayModelId(ChatTarget.Gateway, modelId, providerId, loaded) ?? modelId));
        }
        Grid.SetColumn(title, 1);
        identity.Children.Add(title);
        header.Children.Add(identity);

        var more = IconButton(L.Ref("MoreActions"), Icon.MoreVertical);
        var menu = new MenuFlyout();
        menu.Items.Add(delete);
        more.Flyout = menu;
        Grid.SetColumn(more, 1);
        header.Children.Add(more);
        return header;
    }

    private static StackPanel AudioCardMetadata(DateTimeOffset timestamp, decimal? cost)
    {
        var metadata = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        metadata.Children.Add(MetricBadge(Icon.Clock, L.Text("Created"), RelativeMessageTime(timestamp, DateTimeOffset.UtcNow), timestamp.ToLocalTime().ToString("F")));
        if (cost is { } price && price >= 0) metadata.Children.Add(CostBadge((double)price));
        return metadata;
    }
}

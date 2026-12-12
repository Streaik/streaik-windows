using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private Grid AudioCardHeader(string modelId, DateTimeOffset timestamp, decimal? cost, MenuFlyoutItem delete,
        string? sourceName = null, string? language = null)
    {
        var model = _models.FirstOrDefault(model => model.Id == modelId)?.Name.Trim();
        var displayName = model is { Length: > 0 } && model != modelId ? model : null;
        var title = BodyText(displayName ?? modelId);
        title.Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"];
        title.TextWrapping = TextWrapping.NoWrap;
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level3);
        ToolTipService.SetToolTip(title, modelId);

        var header = new Grid { ColumnSpacing = 10 };
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        if (_preferences.ShowProviderLogo && ChatDecisions.QualifiedProvider(modelId) is { } providerId
            && ProviderDirectory.Find(providerId) is { } provider && provider.FaviconUri() is not null)
        {
            var mark = new Border { Width = 42, Height = 42, VerticalAlignment = VerticalAlignment.Top,
                Style = (Style)Application.Current.Resources["CatalogBadgeStyle"], Padding = new(0) };
            mark.Child = new ProviderLogo(provider, loaded =>
            {
                mark.Visibility = loaded ? Visibility.Visible : Visibility.Collapsed;
                title.Text = displayName ?? ReplyIdentity.DisplayModelId(ChatTarget.Gateway, modelId, providerId, loaded) ?? modelId;
            }, 24, 0);
            header.Children.Add(mark);
        }
        var identity = new StackPanel { Spacing = 3 };
        identity.Children.Add(title);
        if (!string.IsNullOrWhiteSpace(sourceName))
        {
            var description = Caption(sourceName);
            description.TextTrimming = TextTrimming.CharacterEllipsis;
            ToolTipService.SetToolTip(description, sourceName);
            identity.Children.Add(description);
        }
        identity.Children.Add(AudioCardMetadata(timestamp, cost, language));
        Grid.SetColumn(identity, 1);
        header.Children.Add(identity);

        var more = IconButton(L.Ref("MoreActions"), Icon.MoreVertical);
        more.VerticalAlignment = VerticalAlignment.Top;
        var menu = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };
        menu.Items.Add(delete);
        more.Flyout = menu;
        Grid.SetColumn(more, 2);
        header.Children.Add(more);
        return header;
    }

    private static StackPanel AudioCardMetadata(DateTimeOffset timestamp, decimal? cost, string? language)
    {
        var metadata = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        metadata.Children.Add(MetricBadge(Icon.Clock, L.Text("Created"), RelativeMessageTime(timestamp, DateTimeOffset.UtcNow), timestamp.ToLocalTime().ToString("F")));
        if (!string.IsNullOrWhiteSpace(language)) metadata.Children.Add(MetricBadge(Icon.Globe, L.Text("Language"), language));
        if (cost is { } price && price >= 0) metadata.Children.Add(CostBadge((double)price));
        return metadata;
    }
}

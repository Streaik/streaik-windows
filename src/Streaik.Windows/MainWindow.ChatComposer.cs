using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using Streaik.Vercel.Models;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private Grid _composerMeta = null!;
    private StackPanel _contextBadges = null!;
    private ScrollViewer _contextBadgeScroll = null!;
    private StackPanel _composerUsage = null!;
    private StackPanel _contextMeter = null!;
    private ProgressBar _contextBar = null!;
    private TextBlock _contextCount = null!;
    private Border _conversationCost = null!;
    private TextBlock _costCaption = null!;
    private readonly Dictionary<string, Button> _pluginBadges = new(StringComparer.Ordinal);
    private readonly Dictionary<(Guid? Local, string? Provider), (Button Button, TextBlock Caption)> _skillBadges = [];
    private ComposerUsage _savedComposerUsage;
    private int _summarizedChatMessages;
    private UIMessage? _liveComposerReply;

    private FrameworkElement BuildComposerMetadata()
    {
        _composerMeta = new Grid { Name = "ComposerMetadata", ColumnSpacing = 8, Visibility = Visibility.Collapsed };
        _composerMeta.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        _composerMeta.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _composerMeta.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _composerMeta.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _contextBadges = new StackPanel { Name = "ChatContextBadges", Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        _contextBadges.Localize(AutomationProperties.NameProperty, "ActiveChatContext");
        foreach (var plugin in LocalPlugins.All)
        {
            var (badge, _) = ContextBadge(plugin.LabelResource is { } key ? L.Text(key) : plugin.Label, Icon.Wrench, () =>
            {
                if (_preferences.LocalPlugins?.Remove(plugin.Id) != true) return false;
                SavePreferences();
                return true;
            });
            _pluginBadges.Add(plugin.Id, badge);
            _contextBadges.Children.Add(badge);
        }
        _contextBadgeScroll = new ScrollViewer { Content = _contextBadges, IsTabStop = false, VerticalAlignment = VerticalAlignment.Center };
        _composerMeta.Children.Add(_contextBadgeScroll);

        _composerUsage = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        _contextMeter = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        _contextBar = new ProgressBar { Width = 60, VerticalAlignment = VerticalAlignment.Center };
        _contextBar.Localize(AutomationProperties.NameProperty, "ContextWindow");
        _contextCount = Caption("");
        AutomationProperties.SetAccessibilityView(_contextCount, AccessibilityView.Raw);
        _contextMeter.Children.Add(_contextBar);
        _contextMeter.Children.Add(_contextCount);
        _composerUsage.Children.Add(_contextMeter);

        var cost = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        cost.Children.Add(MetaIcon(Icon.Money));
        _costCaption = Caption("");
        cost.Children.Add(_costCaption);
        _conversationCost = new Border { Name = "ConversationCost", Child = cost, VerticalAlignment = VerticalAlignment.Center,
            Style = (Style)Application.Current.Resources["ChatBadgeStyle"] };
        _conversationCost.Localize(ToolTipService.ToolTipProperty, "ConversationCostEstimatedFromReportedPrices");
        _composerUsage.Children.Add(_conversationCost);
        BuildScheduleSummary();
        Grid.SetColumn(_composerUsage, 1);
        _composerMeta.Children.Add(_composerUsage);
        _composerMeta.SizeChanged += (_, args) => ArrangeComposerMetadata(args.NewSize.Width);
        return _composerMeta;
    }

    private (Button Button, TextBlock Caption) ContextBadge(string name, Icon icon, Func<bool> remove, FrameworkElement? mark = null, string? removeName = null)
    {
        var label = Caption("");
        label.MaxWidth = 180;
        label.TextWrapping = TextWrapping.NoWrap;
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        label.VerticalAlignment = VerticalAlignment.Center;
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        content.Children.Add(mark ?? MetaIcon(icon));
        content.Children.Add(label);
        content.Children.Add(MetaIcon(Icon.Dismiss));
        var button = new Button { Content = content, CornerRadius = new(12), Padding = new(7, 3, 7, 3), HorizontalAlignment = HorizontalAlignment.Left };
        SetContextBadgeLabel(button, label, name, removeName);
        button.Click += (_, _) =>
        {
            if (!CanChangeConnection || !remove()) return;
            RefreshChatControls();
            var next = _contextBadges.Children.OfType<Button>().FirstOrDefault(item => item.Visibility == Visibility.Visible && item.IsEnabled);
            if (next is not null) next.Focus(FocusState.Programmatic);
            else _prompt.Focus(FocusState.Programmatic);
        };
        return (button, label);
    }

    private static void SetContextBadgeLabel(Button button, TextBlock caption, string label, string? removeName = null)
    {
        if (caption.Text != label) caption.Text = label;
        var remove = $"Remove {removeName ?? label} from chat context";
        if (AutomationProperties.GetName(button) == remove) return;
        AutomationProperties.SetName(button, remove);
        ToolTipService.SetToolTip(button, remove);
    }

    private static FrameworkElement MetaIcon(Icon icon)
    {
        var element = FluentIconOf(icon);
        element.FontSize = 14;
        element.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetAccessibilityView(element, AccessibilityView.Raw);
        return element;
    }

    private void ArrangeComposerMetadata(double width)
    {
        var compact = width < 600;
        Grid.SetColumn(_composerUsage, compact ? 0 : 1);
        Grid.SetColumnSpan(_composerUsage, compact ? 2 : 1);
        Grid.SetRow(_composerUsage, compact ? 1 : 0);
        Grid.SetColumnSpan(_contextBadgeScroll, compact ? 2 : 1);
        var stacked = width < 350;
        _contextBadges.Orientation = stacked ? Orientation.Vertical : Orientation.Horizontal;
        _contextBadgeScroll.HorizontalScrollMode = stacked ? ScrollMode.Disabled : ScrollMode.Enabled;
        _contextBadgeScroll.HorizontalScrollBarVisibility = stacked ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        _contextBadgeScroll.VerticalScrollMode = stacked ? ScrollMode.Enabled : ScrollMode.Disabled;
        _contextBadgeScroll.VerticalScrollBarVisibility = stacked ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        _contextBadgeScroll.MaxHeight = stacked ? 96 : double.PositiveInfinity;
        _composerUsage.Margin = compact && _contextBadgeScroll.Visibility == Visibility.Visible ? new(0, 4, 0, 0) : new(0);
    }

    private void RefreshComposerMetadata(AgentChatRoute? route)
    {
        if (_composerMeta is null) return;
        RefreshChatPluginPreview(route);
        var usePlugins = route is { } current && current.Target != ChatTarget.Direct
            && (current.Target != ChatTarget.Gateway || _preferences.ToolChoice != ChatToolChoice.None);
        foreach (var (id, badge) in _pluginBadges)
        {
            badge.Visibility = usePlugins && _preferences.LocalPlugins?.Contains(id) == true ? Visibility.Visible : Visibility.Collapsed;
            badge.IsEnabled = CanChangeConnection;
        }
        var skills = ComposerSkillsFor(route);
        var activeSkills = new HashSet<(Guid?, string?)>();
        if (skills is not null && _preferences.ToolChoice != ChatToolChoice.None)
        {
            foreach (var (id, name) in skills.Local) ShowSkill((id, null), name);
            foreach (var id in skills.Providers) ShowSkill((null, id), skills.ProviderNames.GetValueOrDefault(id, id));
        }
        foreach (var key in _skillBadges.Keys.Where(key => !activeSkills.Contains(key)).ToArray())
        {
            _contextBadges.Children.Remove(_skillBadges[key].Button);
            _skillBadges.Remove(key);
        }
        var agentPlugins = RefreshAgentPluginBadges();
        var nativeTools = RefreshNativeToolBadges(route);
        _contextBadgeScroll.Visibility = RefreshChatMcpBadges(route) || agentPlugins || nativeTools || activeSkills.Count > 0 || _pluginBadges.Values.Any(badge => badge.Visibility == Visibility.Visible)
            ? Visibility.Visible : Visibility.Collapsed;
        RefreshComposerUsage();
        ArrangeComposerMetadata(_composerMeta.ActualWidth);
        _refreshChatSettingsCounts?.Invoke();
        if (skills is not null && _preferences.ToolChoice != ChatToolChoice.None) _ = LoadComposerSkillNamesAsync(skills);

        void ShowSkill((Guid? Local, string? Provider) key, string label)
        {
            activeSkills.Add(key);
            if (!_skillBadges.TryGetValue(key, out var badge))
            {
                badge = ContextBadge(label, SkillsIcon, () => RemoveComposerSkill(key.Local, key.Provider));
                _skillBadges.Add(key, badge);
                _contextBadges.Children.Add(badge.Button);
            }
            else SetContextBadgeLabel(badge.Button, badge.Caption, label);
            badge.Button.IsEnabled = CanChangeConnection;
        }
    }

    private void RefreshComposerUsage()
    {
        if (_composerMeta is null) return;
        var messages = _conversation.Messages;
        for (; _summarizedChatMessages < messages.Count; _summarizedChatMessages++)
            _savedComposerUsage = _savedComposerUsage.Include(messages[_summarizedChatMessages]);
        var usage = _liveComposerReply is { } live ? _savedComposerUsage.Include(live) : _savedComposerUsage;
        var model = _preferences.ShowContextSize && usage.ModelId is { } id && usage.TokensUsed is not null
            ? _models.FirstOrDefault(item => item.Id == id && item.Type != "decision" && item.ContextWindow > 0) : null;
        if (model?.ContextWindow is { } window && usage.TokensUsed is { } used)
        {
            var details = $"Tokens used: {used:N0} of {window:N0}";
            if (model.MaxTokens is > 0 and var output)
                details += $" · Tokens available for output: {output:N0} · Available space: {Math.Max(0, window - used - output):N0}";
            var value = Math.Min(used, window);
            if (_contextBar.Maximum != window || _contextBar.Value != value || AutomationProperties.GetHelpText(_contextBar) != details)
            {
                _contextBar.Maximum = window;
                _contextBar.Value = value;
                _contextCount.Text = $"{Compact(used)}/{Compact(window)}";
                AutomationProperties.SetHelpText(_contextBar, details);
                ToolTipService.SetToolTip(_contextMeter, details);
            }
            _contextMeter.Visibility = Visibility.Visible;
        }
        else _contextMeter.Visibility = Visibility.Collapsed;

        if (usage.Cost is { } cost)
        {
            _costCaption.Text = $"{cost:0.00######}";
            AutomationProperties.SetName(_costCaption, L.Text("ConversationCost", _costCaption.Text));
            _conversationCost.Visibility = Visibility.Visible;
        }
        else _conversationCost.Visibility = Visibility.Collapsed;

        _composerUsage.Visibility = _contextMeter.Visibility == Visibility.Visible || _conversationCost.Visibility == Visibility.Visible || _scheduleSummary.Visibility == Visibility.Visible
            ? Visibility.Visible : Visibility.Collapsed;
        _composerMeta.Visibility = _composerUsage.Visibility == Visibility.Visible || _contextBadgeScroll.Visibility == Visibility.Visible
            ? Visibility.Visible : Visibility.Collapsed;

        static string Compact(double value) => value switch
        {
            >= 1_000_000_000 => $"{value / 1_000_000_000:0.#}B",
            >= 1_000_000 => $"{value / 1_000_000:0.#}M",
            >= 1_000 => $"{value / 1_000:0.#}K",
            _ => $"{value:N0}"
        };
    }
}

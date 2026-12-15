using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private (FrameworkElement View, Action Refresh) BuildChatToolPolicySettings(AgentChatRoute? route)
    {
        var panel = new StackPanel { Spacing = 8 };
        if (route is not { } active || !ChatRoutes.SupportsToolChoice(active.Target))
        {
            panel.Children.Add(BodyText(L.Ref("HostedAgentsManageTheirOwnToolChoice")));
            return (panel, () => { });
        }

        var choices = new RadioButtons();
        choices.Items.Add(Choice(ChatToolChoice.Automatic, "Automatic"));
        choices.Items.Add(Choice(ChatToolChoice.None, "None"));
        var required = Choice(ChatToolChoice.Required, "Required");
        var syncingChoice = false;
        var max = new NumberBox
        {
            Minimum = 1, Maximum = int.MaxValue, MinWidth = 132,
            Value = _preferences.ToolPolicy.MaxToolCalls is { } saved ? saved : double.NaN
        }.Localize(NumberBox.PlaceholderTextProperty, "UnlimitedToolCalls");
        var menu = new MenuFlyout();
        var summary = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis };
        var stop = new DropDownButton { Flyout = menu, Content = summary, MaxWidth = 240 };
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        string[] availableTools = [];
        AddCard("ToolChoice", choices);
        AddCard("MaximumToolCalls", max);
        AddCard("ToolsThatEndTheTurn", stop);

        choices.SelectionChanged += (_, _) =>
        {
            if (syncingChoice || !CanChangeConnection || choices.SelectedItem is not RadioButton { Tag: ChatToolChoice value }) return;
            if (_preferences.ToolChoice == value) return;
            _preferences.ToolChoice = value;
            SavePreferences();
            RefreshChatControls();
            ChatToolPreferencesChanged?.Invoke();
            _refreshSettingsConnectionActions?.Invoke();
        };
        max.ValueChanged += (_, args) =>
        {
            if (!CanChangeConnection) return;
            if (!double.IsNaN(args.NewValue) && (args.NewValue < 1 || args.NewValue > int.MaxValue || args.NewValue != Math.Truncate(args.NewValue)))
            {
                max.Value = args.OldValue;
                return;
            }
            var limit = double.IsNaN(args.NewValue) ? (int?)null : (int)args.NewValue;
            if (_preferences.ToolPolicy.MaxToolCalls == limit) return;
            _preferences.ToolPolicy = _preferences.ToolPolicy with { MaxToolCalls = limit };
            SavePolicy();
        };
        panel.Loaded += (_, _) =>
        {
            ChatMcpSelectionChanged += RefreshOptions;
            ChatToolPreferencesChanged += RefreshOptions;
            RefreshOptions();
        };
        panel.Unloaded += (_, _) =>
        {
            ChatMcpSelectionChanged -= RefreshOptions;
            ChatToolPreferencesChanged -= RefreshOptions;
        };
        return (panel, Refresh);

        static RadioButton Choice(ChatToolChoice value, string label) => new RadioButton { Tag = value }
            .Localize(ContentControl.ContentProperty, label);

        void AddCard(string label, Control input)
        {
            input.Localize(AutomationProperties.NameProperty, label);
            var card = new SettingsCard { Content = input }.Localize(SettingsCard.HeaderProperty, label);
            card.SizeChanged += (_, args) => card.ContentAlignment = args.NewSize.Width < 340 ? ContentAlignment.Vertical : ContentAlignment.Right;
            panel.Children.Add(card);
        }

        void Refresh()
        {
            choices.IsEnabled = max.IsEnabled = CanChangeConnection;
            stop.IsEnabled = CanChangeConnection && menu.Items.Count != 0;
        }

        void RefreshOptions()
        {
            options.Clear();
            if (CaptureChatMcp(active, preview: true, ignoreToolChoice: true) is { } turn)
                foreach (var tool in turn.Tools.OrderBy(ChatToolTitle, StringComparer.CurrentCulture))
                    options.TryAdd(tool.SettingsKey ?? tool.Name, ChatToolTitle(tool));
            availableTools = options.Keys.ToArray();
            foreach (var savedName in _preferences.ToolPolicy.StopTools)
                options.TryAdd(savedName, L.Text("UnavailableStopTool", savedName));
            menu.Items.Clear();
            foreach (var (name, label) in options)
            {
                var item = new ToggleMenuFlyoutItem { Text = label, IsChecked = _preferences.ToolPolicy.StopTools.Contains(name, StringComparer.Ordinal) };
                item.Click += (_, _) =>
                {
                    if (!CanChangeConnection) return;
                    var selected = _preferences.ToolPolicy.StopTools.ToHashSet(StringComparer.Ordinal);
                    if (item.IsChecked) selected.Add(name); else selected.Remove(name);
                    _preferences.ToolPolicy = _preferences.ToolPolicy with { StopTools = selected.Order(StringComparer.Ordinal).ToArray() };
                    SavePolicy();
                    UpdateSummary();
                };
                menu.Items.Add(item);
            }
            UpdateSummary();
            SyncChoice();
            Refresh();
        }

        void SavePolicy()
        {
            var policy = _preferences.ToolPolicy;
            if (!policy.CanRequire(policy.StopTools) && _preferences.ToolChoice == ChatToolChoice.Required)
                _preferences.ToolChoice = ChatToolChoice.Automatic;
            SavePreferences();
            SyncChoice();
        }

        void SyncChoice()
        {
            var policy = _preferences.ToolPolicy;
            var selected = policy.EffectiveChoice(_preferences.ToolChoice, availableTools);
            syncingChoice = true;
            if (policy.CanRequire(availableTools))
            {
                if (!choices.Items.Contains(required)) choices.Items.Add(required);
            }
            else choices.Items.Remove(required);
            choices.SelectedItem = selected switch
            {
                ChatToolChoice.None => choices.Items[1],
                ChatToolChoice.Required => required,
                _ => choices.Items[0]
            };
            syncingChoice = false;
        }

        void UpdateSummary()
        {
            var selected = _preferences.ToolPolicy.StopTools;
            summary.Text = selected.Length > 0 ? string.Join(", ", selected.Select(name => options.GetValueOrDefault(name, name)))
                : L.Text(options.Count == 0 ? "NoToolsEnabled" : "SelectStopTools");
            AutomationProperties.SetHelpText(stop, summary.Text);
            ToolTipService.SetToolTip(stop, summary.Text);
        }
    }

    private static string ChatToolTitle(LocalTool tool) => tool.Name switch
    {
        ChatMcpTurn.ToolSearchName => L.Text("ToolSearch"), ChatMcpTurn.ResourceSearchName => L.Text("ResourceSearch"),
        ChatMcpTurn.ReadName or ChatMcpTurn.ClientReadName => L.Text("ReadResource"), ChatSkillTurn.Discover => L.Text("SkillDiscovery"),
        var name when name == LocalPlugins.CurrentDateTime.Name => L.Text("DateTimeTool"),
        _ => tool.DisplayName ?? tool.Name
    };
}

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Streaik.Client;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private sealed record ChatToolEditorRow(ToolConfigurationKey Key, string Label, string Source, string? Group, bool Method, bool Search, bool Async = false);

    private FrameworkElement BuildChatToolEditor(List<ChatToolEditorRow> rows, Func<ChatMcpSettings> read,
        Action<ToolConfigurationKey[], ToolMethods?, bool?, bool?> save)
    {
        var panel = new StackPanel();
        var sync = new List<Action>();
        var hasMethod = rows.Any(row => row.Method);
        var syncing = false;
        AddRow(SettingsHeading(L.Text("Tool")), hasMethod ? ToolColumn(Icon.Code, "Method") : null,
            ToolColumn(Icon.Search, "ToolSearchColumn"), ToolColumn(Icon.Clock, "Async"));
        var sorted = rows.OrderBy(row => row.Group ?? "", StringComparer.CurrentCulture)
            .ThenBy(row => row.Label, StringComparer.CurrentCulture).ToArray();
        AddToolRow(L.Text("AllTools"), SettingsHeading(L.Text("AllTools")), sorted);
        string? previousGroup = null;
        foreach (var row in sorted)
        {
            var label = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            if (row.Group is { } group && group != previousGroup) label.Children.Add(Caption(L.Text("NamespaceGroup", group)));
            previousGroup = row.Group;
            label.Children.Add(BodyText(row.Label));
            label.Children.Add(Caption(row.Source));
            AddToolRow(row.Label, label, [row]);
        }
        Sync();
        return panel;

        static FrameworkElement ToolColumn(Icon icon, string resource)
        {
            var glyph = FluentIconOf(icon);
            var heading = new ContentControl { Content = glyph, IsTabStop = false, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(heading, L.Text(resource));
            ToolTipService.SetToolTip(heading, L.Text(resource));
            return heading;
        }

        void Sync()
        {
            syncing = true;
            try { foreach (var action in sync) action(); }
            finally { syncing = false; }
        }

        void Set(ToolConfigurationKey[] keys, ToolMethods? method, bool? search, bool? asyncTool = null)
        {
            if (syncing) return;
            if (CanChangeConnection) save(keys, method, search, asyncTool);
            Sync();
        }

        void AddToolRow(string title, FrameworkElement label, ChatToolEditorRow[] targets)
        {
            var methods = targets.Where(row => row.Method).Select(row => row.Key).Distinct().ToArray();
            var searchable = targets.Where(row => row.Search).Select(row => row.Key).Distinct().ToArray();
            FrameworkElement? methodControl = null;
            FrameworkElement? searchControl = null;
            if (methods.Length > 0)
            {
                var menu = new MenuFlyout();
                var direct = new ToggleMenuFlyoutItem { Text = L.Text("Direct") };
                var code = new ToggleMenuFlyoutItem { Text = L.Text("Programmatic") };
                menu.Items.Add(direct);
                menu.Items.Add(code);
                var text = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis };
                var button = new DropDownButton { Flyout = menu, Content = text, MaxWidth = 152, IsEnabled = CanChangeConnection };
                AutomationProperties.SetName(button, L.Text("MethodForTool", title));
                direct.Click += (_, _) => ApplyMethod();
                code.Click += (_, _) => ApplyMethod();
                sync.Add(() =>
                {
                    var state = read();
                    var common = methods.Select(key => ChatToolConfiguration.Read(state, key).Method)
                        .Aggregate(ToolMethods.Direct | ToolMethods.Programmatic, (a, b) => a & b);
                    direct.IsChecked = common.HasFlag(ToolMethods.Direct);
                    code.IsChecked = common.HasFlag(ToolMethods.Programmatic);
                    text.Text = (direct.IsChecked, code.IsChecked) switch
                    {
                        (true, true) => $"{direct.Text}, {code.Text}", (true, false) => direct.Text,
                        (false, true) => code.Text, _ => ""
                    };
                    AutomationProperties.SetHelpText(button, text.Text.Length > 0 ? text.Text : L.Text("Default"));
                });
                methodControl = button;

                void ApplyMethod() => Set(methods, (direct.IsChecked ? ToolMethods.Direct : ToolMethods.Default) |
                    (code.IsChecked ? ToolMethods.Programmatic : ToolMethods.Default), null);
            }
            if (searchable.Length > 0)
            {
                var toggle = new ToggleSwitch { OnContent = null, OffContent = null, MinWidth = 0, IsEnabled = CanChangeConnection };
                AutomationProperties.SetName(toggle, L.Text("SearchForTool", title));
                toggle.Toggled += (_, _) => Set(searchable, null, toggle.IsOn);
                sync.Add(() =>
                {
                    var state = read();
                    toggle.IsOn = searchable.All(key => ChatToolConfiguration.Read(state, key).Search);
                });
                searchControl = toggle;
            }
            ToggleSwitch? asyncControl = null;
            var asyncKeys = targets.Where(row => row.Async).Select(row => row.Key).Distinct().ToArray();
            if (asyncKeys.Length > 0)
            {
                var toggle = new ToggleSwitch { OnContent = null, OffContent = null, MinWidth = 0, IsEnabled = CanChangeConnection };
                AutomationProperties.SetName(toggle, $"{L.Text("Async")}: {title}");
                toggle.Toggled += (_, _) => Set(asyncKeys, null, null, toggle.IsOn);
                sync.Add(() => toggle.IsOn = asyncKeys.All(key => ChatToolConfiguration.IsAsync(read(), key)));
                asyncControl = toggle;
            }
            AddRow(label, methodControl, searchControl, asyncControl);
        }

        void AddRow(FrameworkElement name, FrameworkElement? method, FrameworkElement? search, FrameworkElement? asyncControl)
        {
            var row = new Grid { ColumnSpacing = 12, Padding = new(0, 6, 0, 6), BorderThickness = new(0, 0, 0, 1),
                BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"] };
            row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            if (hasMethod) row.ColumnDefinitions.Add(new() { Width = new(152) });
            row.ColumnDefinitions.Add(new() { Width = new(76) });
            row.ColumnDefinitions.Add(new() { Width = new(76) });
            row.Children.Add(name);
            if (method is not null) { Grid.SetColumn(method, 1); row.Children.Add(method); }
            if (search is not null) { Grid.SetColumn(search, hasMethod ? 2 : 1); row.Children.Add(search); }
            if (asyncControl is not null) { Grid.SetColumn(asyncControl, hasMethod ? 3 : 2); row.Children.Add(asyncControl); }
            panel.Children.Add(row);
        }
    }
}

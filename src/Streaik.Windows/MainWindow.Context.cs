using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Streaik.Client;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private RequestContext? _activeRequestContext;

    private RequestContext? CaptureContext(ChatTarget target) => target == ChatTarget.Gateway
        ? RequestContext.Capture(App.DisplayName, CultureInfo.CurrentUICulture.TwoLetterISOLanguageName,
            Shell.ActualTheme == ElementTheme.Dark, _edition.UserIdentity, DateTimeOffset.UtcNow,
            TimeZoneInfo.Local, RegionInfo.CurrentRegion.TwoLetterISORegionName)
        : null;

    private async Task ShowContextAsync()
    {
        if (!CanShowSettings) return;
        var context = _activeRequestContext ?? CaptureContext(_conversation.Target);
        const string omitted = "Hosted Agents use their own instructions. Streaik doesn’t send this context on the Agents route.";
        var tabs = new TabView
        {
            IsAddTabButtonVisible = false, CanDragTabs = false, CanReorderTabs = false,
            TabWidthMode = TabViewWidthMode.SizeToContent
        };
        AutomationProperties.SetName(tabs, "Context sections");
        AddTab("System", context?.SystemText(indented: true), "App information, time zone, and request time.");
        AddTab("User", context?.UserText(indented: true), "Language, appearance, and Microsoft account information when available.");
        tabs.SelectedIndex = 0;
        await ShowSettingsDialogAsync("Context", tabs, 600, 350);

        void AddTab(string name, string? json, string description)
        {
            FrameworkElement content = BodyText(omitted);
            if (json is not null)
            {
                var text = BodyText(json);
                text.IsTextSelectionEnabled = true;
                text.FontFamily = new FontFamily("Cascadia Mono, Consolas");
                var group = SettingsGroup($"{name} context", description, text);
                group.IsExpanded = true;
                content = group;
            }
            tabs.TabItems.Add(new TabViewItem { Header = name, IsClosable = false, Content = SettingsScroll(content) });
        }
    }
}

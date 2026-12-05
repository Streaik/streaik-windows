using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Streaik.Client;
using Icon = FluentIcons.Common.Icon;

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
        var tabs = SettingsSections("Context sections",
        [
            ("System", Icon.Settings, BuildSection("System", context?.SystemText(indented: true), "App information, time zone, and request time.")),
            ("User", Icon.Person, BuildSection("User", context?.UserText(indented: true), "Language, appearance, and Microsoft account information when available."))
        ]);
        await ShowSettingsDialogAsync("Context", tabs, 600, 350);

        FrameworkElement BuildSection(string name, string? json, string description)
        {
            if (json is null) return BodyText(omitted);
            var text = BodyText(json);
            text.IsTextSelectionEnabled = true;
            text.FontFamily = new FontFamily("Cascadia Mono, Consolas");
            var group = SettingsGroup($"{name} context", description, text);
            group.IsExpanded = true;
            return group;
        }
    }
}

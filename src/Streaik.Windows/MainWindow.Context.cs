using System.Globalization;
using Microsoft.UI.Xaml;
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
        var context = _activeRequestContext ?? (ActiveChatRoute is { } route ? CaptureContext(route.Target) : null);
        const string omitted = "Hosted Agents use their own instructions. Streaik doesn’t send this context on the Agents route.";
        var tabs = TopSections("Context sections",
        [
            ("System", BuildSection("System", context?.SystemText(indented: true), "App information, time zone, and request time.")),
            ("User", BuildSection("User", context?.UserText(indented: true), "Language, appearance, and Microsoft account information when available."))
        ]);
        await ShowSettingsDialogAsync("Context", tabs, 600, 350);

        FrameworkElement BuildSection(string name, string? json, string description)
        {
            if (json is null) return BodyText(omitted);
            var group = SettingsGroup($"{name} context", description, JsonViewer.ForText(json, $"{name} context"));
            group.IsExpanded = true;
            return group;
        }
    }
}

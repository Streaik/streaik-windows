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
            ("System", BuildSection("System context", context?.SystemText(indented: true))),
            ("User", BuildSection("User context", context?.UserText(indented: true)))
        ]);
        await ShowSettingsDialogAsync("Context", tabs, 600, 350);

        FrameworkElement BuildSection(string name, string? json) => json is null ? BodyText(omitted) : JsonViewer.ForText(json, name);
    }
}

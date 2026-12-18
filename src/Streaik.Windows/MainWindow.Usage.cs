using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private Action? _leaveUsagePage;

    private FrameworkElement BuildUsagePage(TextBlock heading)
    {
        var library = _conversationLibrary;
        var profile = _edition.Profile;
        var media = profile is null ? null : new MediaUsageLibrary(_state, profile, _centralContent);
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_contentLifetime?.Token ?? _lifetime.Token);
        var page = new UsagePage(heading, SectionNavigation(L.Text("Usage")),
            SectionNavigation(L.Text("UsageSections"), NavigationViewPaneDisplayMode.Left), lifetime.Token,
            library is null ? null : token => Task.Run(async () =>
                UsageAnalytics.Build(await library.ListAsync(token).ConfigureAwait(false), ct: token), token),
            media is null ? null : (kind, token) => Task.Run(() => media.ReadAsync(kind, token), token));
        _leaveUsagePage = () => { lifetime.Cancel(); lifetime.Dispose(); };
        return CenterColumn(page, 1140);
    }
}

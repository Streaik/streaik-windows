using System.Reflection;
using Microsoft.UI.Xaml;
using Streaik.Client;

namespace Streaik.Windows;

public partial class App : Application
{
    internal static readonly string ExecutableName = typeof(App).Assembly.GetName().Name!;
    internal static readonly string DisplayName = typeof(App).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(a => a.Key == "StreaikDisplayName")?.Value ?? "Streaik";
    internal static AppAgentCatalog LoadAppAgents()
    {
        using var stream = typeof(App).Assembly.GetManifestResourceStream("Streaik.AppAgents.json");
        return stream is not null ? AppAgentCatalog.Read(stream) : AppAgentCatalog.Empty;
    }
    private MainWindow? _window;

    public App() => InitializeComponent();

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _window = new MainWindow();
        _window.Activate();
    }
}

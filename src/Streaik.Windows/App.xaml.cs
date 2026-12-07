using System.Reflection;
using Microsoft.UI.Xaml;
using Streaik.Client;

namespace Streaik.Windows;

public partial class App : Application
{
    internal static readonly string ExecutableName = typeof(App).Assembly.GetName().Name!;
    internal static readonly string DisplayName = ReadMetadata("StreaikDisplayName") ?? "Streaik";
    internal static readonly string? BuildStamp = ReadMetadata("StreaikBuildStamp");

    private static string? ReadMetadata(string key) => typeof(App).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(attribute => attribute.Key == key)?.Value;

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

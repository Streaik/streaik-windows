using System.Reflection;
using Microsoft.UI.Xaml;

namespace Streaik.Windows;

public partial class App : Application
{
    internal static readonly string ExecutableName = typeof(App).Assembly.GetName().Name!;
    internal static readonly string DisplayName = typeof(App).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(a => a.Key == "StreaikDisplayName")?.Value ?? "Streaik";
    private MainWindow? _window;

    public App() => InitializeComponent();

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _window = new MainWindow();
        _window.Activate();
    }
}

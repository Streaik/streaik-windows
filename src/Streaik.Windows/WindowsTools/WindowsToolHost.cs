using System.Text.Json;
using Microsoft.UI.Dispatching;
using Streaik.Client;

namespace Streaik.Windows.Tools;

/// <summary>Per-turn native adapter bindings. Constructing them does not perform any OS action.</summary>
internal sealed class WindowsToolHost
{
    private readonly Dictionary<string, Func<string, JsonElement, CancellationToken, Task<JsonElement>>> _calls = new(StringComparer.Ordinal);

    internal WindowsToolHost(DispatcherQueue dispatcher, nint owner, Func<bool> isCurrent)
    {
        var clipboard = new NativeWindowsClipboard(dispatcher, isCurrent);
        var windows = new NativeWindowsWindowInspector(isCurrent);
        var capture = new NativeWindowsCapture(dispatcher, () => owner, isCurrent);
        var launcher = new NativeWindowsAppLauncher(isCurrent);
        Register("windows-search", new LocalWindowsSearchTools(isCurrent: isCurrent).CallAsync);
        Register("windows-clipboard", new LocalClipboardTools(clipboard.ReadAsync, clipboard.WriteAsync, isCurrent,
            clipboard.ReadImageAsync, clipboard.WriteImageAsync, clipboard.ReadFilesAsync, clipboard.WriteFilesAsync).CallAsync);
        Register("windows-window-inspector", new LocalWindowTools(windows.ActiveAsync, windows.ListAsync, windows.InspectAsync,
            isCurrent, windows.ScreensAsync, capture.CaptureAsync, windows.ManageAsync).CallAsync);
        Register("windows-ocr", new LocalOcrTools(isCurrent).CallAsync);
        Register("windows-system-information", new LocalSystemInformationTools(isCurrent).CallAsync);
        Register("windows-app-launcher", new LocalAppLauncherTools(launcher.ListAsync, launcher.LaunchAsync, isCurrent).CallAsync);
        Register("windows-powershell", new LocalPowerShellTools(new PowerShellExecutor(isCurrent)).CallAsync);

        void Register(string id, Func<string, JsonElement, CancellationToken, Task<JsonElement>> call)
        {
            foreach (var tool in LocalPlugins.All.Single(plugin => plugin.Id == id).Tools) _calls.Add(tool.Name, call);
        }
    }

    internal Task<JsonElement> CallAsync(string name, JsonElement input, CancellationToken ct) =>
        _calls.TryGetValue(name, out var run) ? run(name, input, ct) : throw new ClientFailure("Unknown Windows tool.");
}

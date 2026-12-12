using System.Text.Json;

namespace Streaik.Client;

internal static class WindowsLocalPlugins
{
    private const string Approval = "Uses Streaik's existing Gateway API Chat approval flow.";
    internal static IReadOnlyList<LocalPlugin> All { get; } = Load();
    private static readonly HashSet<string> Names = All.SelectMany(plugin => plugin.Tools).Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);
    internal static bool IsWindowsTool(string name) => Names.Contains(name);

    private static IReadOnlyList<LocalPlugin> Load()
    {
        using var stream = typeof(WindowsLocalPlugins).Assembly.GetManifestResourceStream("Streaik.WindowsTools.json")
            ?? throw new InvalidOperationException("Missing Windows tool contracts.");
        using var document = JsonDocument.Parse(stream);
        return Array.AsReadOnly(new[]
        {
            ("windows-search", "Windows Search", "LocalPluginWindowsSearch", "Search indexed local files using native Windows AQS."),
            ("windows-clipboard", "Windows clipboard", "LocalPluginClipboard", "Read and replace local clipboard text, images and file references."),
            ("windows-window-inspector", "Windows window inspector", "LocalPluginWindowInspector", "Inspect, capture and manage open windows and screens."),
            ("windows-ocr", "Windows OCR", "LocalPluginOcr", "Recognize text locally with installed Windows OCR languages."),
            ("windows-system-information", "Windows system information", "LocalPluginSystemInformation", "Read a local snapshot of system information and processes."),
            ("windows-app-launcher", "Windows app launcher", "LocalPluginAppLauncher", "Find installed applications and open supported targets."),
            ("windows-powershell", "Windows PowerShell", "LocalPluginPowerShell", "Execute non-interactive PowerShell with your Windows user's permissions. Not sandboxed.")
        }.Select(plugin => new LocalPlugin(plugin.Item1, plugin.Item2, plugin.Item4,
            Array.AsReadOnly(document.RootElement.GetProperty(plugin.Item1).EnumerateArray().Select(CreateTool).ToArray()))
            { LabelResource = plugin.Item3 }).ToArray());
    }

    private static LocalTool CreateTool(JsonElement contract)
    {
        var name = contract.GetProperty("name").GetString()!;
        var schema = contract.GetProperty("inputSchema").Clone();
        return new(name, contract.GetProperty("description").GetString()! + " " + Approval, schema,
            async (input, context, ct) =>
            {
                // Native validation handles field values, limits and cross-field requirements.
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var properties = schema.GetProperty("properties");
                foreach (var field in input.EnumerateObject())
                    if (!seen.Add(field.Name) || !properties.TryGetProperty(field.Name, out _))
                        throw new ClientFailure("Unknown or duplicate tool argument.");
                if (schema.TryGetProperty("required", out var required))
                    foreach (var field in required.EnumerateArray())
                        if (!input.TryGetProperty(field.GetString()!, out _)) throw new ClientFailure($"Missing argument: {field.GetString()}.");
                var run = context.RunWindowsTool ?? throw new ClientFailure("This Windows tool is unavailable in the current session.");
                return await run(name, input, ct);
            })
        {
            DisplayName = contract.GetProperty("title").GetString(), Annotations = contract.GetProperty("annotations").Clone(),
            ReturnsToolContent = true, RequiresGatewayApproval = true, ReplayCurrentTurnOnly = true
        };
    }
}

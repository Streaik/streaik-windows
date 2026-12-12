using System.Text.Json;

namespace Streaik.Windows.Tools;

public sealed class LocalPowerShellTools(PowerShellExecutor executor)
{
    public const string ToolName = "local_powershell_execute";
    public Task<JsonElement> CallAsync(string name, JsonElement input, CancellationToken ct) => WindowsToolResult.SafeAsync(async () =>
    {
        if (name != ToolName) throw new LocalToolException("Unknown PowerShell tool.");
        var results = await executor.ExecuteAsync(new[] { WindowsToolResult.Required(input, "script") },
            Limit(input, "timeoutMs"), Limit(input, "maxOutputLength"),
            input.TryGetProperty("workingDirectory", out _) ? WindowsToolResult.Required(input, "workingDirectory") : null, ct);
        return WindowsToolResult.Result(results[0]);
    }, ct);

    private static int? Limit(JsonElement input, string field) => input.TryGetProperty(field, out _)
        ? WindowsToolResult.Integer(input, field, 0) : null;
}

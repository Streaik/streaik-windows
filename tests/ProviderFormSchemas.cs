using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

internal static class ProviderFormSchemas
{
    internal static void AssertOutput(string provider, string type, string model, object output, string? route = null, string[]? tags = null)
    {
        var catalog = Environment.GetEnvironmentVariable("STREAIK_CATALOG_DIR") ?? "../streaik-catalog";
        var script = Path.GetFullPath(Path.Combine(catalog, "metadata", "tools", "validate-form-output.cjs"));
        if (!File.Exists(script))
            throw new InvalidOperationException($"Provider form validator not found at {script}. Use a current sibling streaik-catalog checkout or set STREAIK_CATALOG_DIR.");

        var start = new ProcessStartInfo("node")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardError = true, StandardInputEncoding = new UTF8Encoding(false)
        };
        start.ArgumentList.Add(script);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        process.StandardInput.Write(JsonSerializer.Serialize(new { context = new { provider, type, model, route, tags = tags ?? [] }, output }));
        process.StandardInput.Close();
        if (!process.WaitForExit(15_000))
        {
            process.Kill();
            throw new TimeoutException($"Catalog form validation timed out for {model} ({type}).");
        }
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Catalog form validation failed for {model} ({type}): {error.GetAwaiter().GetResult()}");
    }
}

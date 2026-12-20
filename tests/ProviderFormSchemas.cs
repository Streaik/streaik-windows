using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using Streaik.Client;

internal static class ProviderFormSchemas
{
    internal static void AssertSelection()
    {
        var catalog = Environment.GetEnvironmentVariable("STREAIK_CATALOG_DIR") ?? "../streaik-catalog";
        using var fixtures = JsonDocument.Parse(File.ReadAllText(Path.Combine(catalog, "metadata", "tools", "fixtures", "form-schemas.json")));
        foreach (var row in fixtures.RootElement.GetProperty("selection").EnumerateArray())
        {
            var context = row.GetProperty("context");
            string? Get(string name) => context.TryGetProperty(name, out var value) ? value.GetString() : null;
            var tags = context.TryGetProperty("tags", out var array) ? JsonSerializer.Deserialize<string[]>(array) : null;
            var actual = ProviderDirectory.Form(Get("provider")!, Get("type")!, Get("route")!, Get("model"), tags)?.Id;
            if (actual != row.GetProperty("schema").GetString()) throw new InvalidOperationException($"Form selection differs for {context}: {actual}");
        }
    }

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

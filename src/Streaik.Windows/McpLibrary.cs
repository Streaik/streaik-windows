using System.Security.Cryptography;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Streaik.Client;

namespace Streaik.Windows;

[SupportedOSPlatform("windows")]
internal sealed class McpLibrary(string directory)
{
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;

    internal McpServer[] Read(string profile)
    {
        var (file, key) = Location(profile);
        try
        {
            using var source = File.OpenRead(file);
            if (source.Length > 32 * 1024 * 1024) throw new JsonException();
            var encrypted = new byte[checked((int)source.Length)];
            source.ReadExactly(encrypted);
            var plaintext = ProtectedData.Unprotect(encrypted, key, DataProtectionScope.CurrentUser);
            try
            {
                var records = JsonSerializer.Deserialize<McpServer[]>(plaintext, Json);
                if (records is null || records.Length > McpCatalog.ServerLimit || records.Any(record => record is not
                    { Title.Length: > 0 and <= 160, Remote.Headers: not null, Values: not null, ExtraHeaders: not null }
                    || record.Id == Guid.Empty || McpCatalog.Endpoint(record.Remote.Endpoint)?.AbsoluteUri != record.Remote.Endpoint)
                    || records.Select(x => x.Id).Distinct().Count() != records.Length
                    || records.Select(x => x.Remote.Endpoint).Distinct(StringComparer.Ordinal).Count() != records.Length)
                    throw new JsonException();
                return records;
            }
            finally { CryptographicOperations.ZeroMemory(plaintext); }
        }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        { throw new ClientFailure("Windows could not read the installed MCP servers. The library was not changed."); }
    }

    internal McpServer[] Change(string profile, Func<McpServer[], McpServer[]> change)
    {
        // Read before writing so a locked or damaged library cannot be silently replaced.
        var updated = change(Read(profile));
        var (file, key) = Location(profile);
        if (updated.Length > McpCatalog.ServerLimit) throw new ClientFailure("Remove an MCP server before adding another.");
        if (updated.Select(x => x.Remote.Endpoint).Distinct(StringComparer.Ordinal).Count() != updated.Length)
            throw new ClientFailure("This MCP URL is already installed.");
        var temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(updated, Json);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(temporary, ProtectedData.Protect(plaintext, key, DataProtectionScope.CurrentUser));
            File.Move(temporary, file, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException)
        { throw new ClientFailure("Windows could not save the installed MCP servers."); }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return updated;
    }

    private (string File, byte[] Key) Location(string profile)
    {
        var key = SHA256.HashData(Encoding.UTF8.GetBytes("streaik.mcp:" + profile));
        return (Path.Combine(directory, "mcp", Convert.ToHexString(key) + ".bin"), key);
    }
}

internal static class McpRegistrySettings
{
    internal static Uri? Load()
    {
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "mcp.json")));
            if (json.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException();
            if (!json.RootElement.TryGetProperty("registryUrl", out var value) || value.ValueKind == JsonValueKind.Null) return null;
            if (value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(value.GetString())) return null;
            if (value.ValueKind == JsonValueKind.String && McpCatalog.WebUrl(value.GetString(), allowLocalHttp: true) is { Fragment.Length: 0 } url) return url;
            throw new JsonException();
        }
        catch (FileNotFoundException) { return null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        { throw new ClientFailure("The MCP registry URL is not configured correctly."); }
    }
}

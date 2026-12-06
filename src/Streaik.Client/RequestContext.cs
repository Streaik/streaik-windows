using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Streaik.Client;

public sealed record RequestUserIdentity(string? Name, string? Email, string? AccountId)
{
    public static RequestUserIdentity FromEntra(string? nameClaim, string? emailClaim, string? username,
        string? localAccountId, string? homeAccountId)
    {
        var name = Nonblank(nameClaim);
        var login = Nonblank(username);
        var email = Nonblank(emailClaim) ?? (login is not null && Regex.IsMatch(login, @"\A[^\s@]+@[^\s@]+\z") ? login : null);
        return name is not null || email is not null
            ? new(name, email, null)
            : new(null, null, Nonblank(localAccountId) ?? Nonblank(homeAccountId));
    }

    private static string? Nonblank(string? value) => value?.Trim() is { Length: > 0 } text ? text : null;
}

public sealed record SystemInformation(string AppName, string Timezone, string UtcNow, string LocalNow);
public sealed record SystemRequestContext(SystemInformation SystemInformation);
public sealed record UserRequestContext(string PreferredLanguage, bool DarkMode, string? Name, string? Email, string? AccountId);

/// <summary>A per-request snapshot, matching the System and User blocks in Streaik Web's chatContext.ts.</summary>
public sealed record RequestContext(SystemRequestContext System, UserRequestContext User)
{
    private static readonly JsonSerializerOptions Compact = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private static readonly JsonSerializerOptions Indented = new(Compact) { WriteIndented = true };
    public JsonElement? McpResourceCatalog { get; init; }
    public string? McpResourceInstructions { get; init; }
    public string? McpCatalogText(bool indented = false) => McpResourceCatalog is { } catalog
        ? JsonSerializer.Serialize(catalog, indented ? Indented : Compact) : null;

    public static RequestContext Capture(string appName, string preferredLanguage, bool darkMode, RequestUserIdentity? identity,
        DateTimeOffset now, TimeZoneInfo zone, string? region = null)
    {
        var timezone = TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.Id, region, out var iana) ? iana : zone.Id;
        return new(new(new(appName, timezone,
            now.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
            TimeZoneInfo.ConvertTime(now, zone).ToString("dd/MM/yyyy, HH:mm:ss", CultureInfo.InvariantCulture))),
            new(preferredLanguage, darkMode, identity?.Name, identity?.Email, identity?.AccountId));
    }

    public string SystemText(bool indented = false) => JsonSerializer.Serialize(System, indented ? Indented : Compact);
    public string UserText(bool indented = false) => JsonSerializer.Serialize(User, indented ? Indented : Compact);
}

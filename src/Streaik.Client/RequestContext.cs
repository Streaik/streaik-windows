using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Streaik.Client;

public sealed record RequestUserIdentity(string? Name, string? Email, string? Id)
{
    public static RequestUserIdentity FromEntra(string? nameClaim, string? emailClaim, string? username,
        string? localAccountId, string? homeAccountId)
    {
        var name = Nonblank(nameClaim);
        var login = Nonblank(username);
        var email = Nonblank(emailClaim) ?? (login is not null && Regex.IsMatch(login, @"\A[^\s@]+@[^\s@]+\z") ? login : null);
        return new(name, email, Nonblank(localAccountId) ?? Nonblank(homeAccountId));
    }

    private static string? Nonblank(string? value) => value?.Trim() is { Length: > 0 } text ? text : null;
}

public sealed record SystemInformation(string AppName, string Timezone);
public sealed record SystemRequestContext(SystemInformation SystemInformation);
public sealed record UserRequestContext(string PreferredLanguage, bool DarkMode, string? Name, string? Email, string? Id);

/// <summary>A per-request snapshot, matching the System and User blocks in Streaik Web's chatContext.ts.</summary>
public sealed record RequestContext(SystemRequestContext? System, UserRequestContext? User)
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
        TimeZoneInfo zone, string? region = null, bool shareSystemContext = true, bool shareUserContext = true)
    {
        SystemRequestContext? system = null;
        if (shareSystemContext)
        {
            var timezone = TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.Id, region, out var iana) ? iana : zone.Id;
            system = new(new(appName, timezone));
        }
        return new(system, shareUserContext ? new(preferredLanguage, darkMode, identity?.Name, identity?.Email, identity?.Id) : null);
    }

    public string? SystemText(bool indented = false) => System is { } system ? JsonSerializer.Serialize(system, indented ? Indented : Compact) : null;
    public string? UserText(bool indented = false) => User is { } user ? JsonSerializer.Serialize(user, indented ? Indented : Compact) : null;
}

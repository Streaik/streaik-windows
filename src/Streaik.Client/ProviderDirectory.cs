using System.Collections.Frozen;
using System.Text.Json;

namespace Streaik.Client;

public sealed record ProviderProfile(string Id, string Name, string? Description, string? Category,
    string? Country, IReadOnlyList<string>? Regions, string? HomepageOrigin)
{
    public IReadOnlyDictionary<string, string>? Urls { get; init; }
    public string? ApiBaseUrl { get; init; }
    public IReadOnlyDictionary<string, IReadOnlyList<string>>? Endpoints { get; init; }
    public IReadOnlyList<string>? ChatEndpoints { get; init; }
    public IReadOnlyDictionary<string, JsonElement>? TokenPricing { get; init; }
    public IReadOnlyDictionary<string, string>? Headers { get; init; }

    // Older snapshots only bundled chat hints when the source profile had an API base.
    internal IReadOnlyList<string> LanguageEndpointHints => Endpoints?.TryGetValue("language", out var paths) == true
        ? string.IsNullOrEmpty(ApiBaseUrl) ? [] : paths
        : ChatEndpoints ?? [];

    public Uri? PublicLink(string key) =>
        Uri.TryCreate(Urls?.GetValueOrDefault(key), UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps && uri.Host.Length > 0 && uri.UserInfo.Length == 0 ? uri : null;

    public Uri? FaviconUri()
    {
        if (!Uri.TryCreate(HomepageOrigin, UriKind.Absolute, out var homepage) || homepage.Scheme is not ("http" or "https")
            || homepage.UserInfo.Length > 0 || homepage.HostNameType != UriHostNameType.Dns || homepage.IsLoopback) return null;
        // Request the public origin only. The image loader never uses an authenticated Streaik client.
        var origin = homepage.GetLeftPart(UriPartial.Authority) + "/";
        return new($"https://t0.gstatic.com/faviconV2?client=SOCIAL&type=FAVICON&fallback_opts=TYPE,SIZE,URL&url={Uri.EscapeDataString(origin)}&size=128");
    }
}

/// <summary>Read-only directory data. Never grants access to or configures a provider.</summary>
public static class ProviderDirectory
{
    private sealed record Snapshot(string SourceManifestSha256, ProviderProfile[] Providers, ProviderFormDefinition[] Forms);

    internal static Stream OpenSnapshot() => typeof(ProviderDirectory).Assembly.GetManifestResourceStream("Streaik.ProviderDirectory.json")
            ?? throw new InvalidDataException("The bundled provider directory is missing.");

    private static readonly Lazy<Snapshot> Bundled = new(() =>
    {
        using var stream = OpenSnapshot();
        return JsonSerializer.Deserialize<Snapshot>(stream, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidDataException("The bundled provider directory is empty.");
    });

    private static readonly Lazy<IReadOnlyList<ProviderProfile>> Sorted = new(() => Array.AsReadOnly(Bundled.Value.Providers
        .OrderBy(provider => provider.Name, StringComparer.OrdinalIgnoreCase).ThenBy(provider => provider.Id, StringComparer.Ordinal).ToArray()));
    private static readonly Lazy<FrozenDictionary<string, ProviderProfile>> Index = new(() => All
        .ToFrozenDictionary(provider => provider.Id, StringComparer.OrdinalIgnoreCase));

    public static IReadOnlyList<ProviderProfile> All => Sorted.Value;
    public static string SourceManifestSha256 => Bundled.Value.SourceManifestSha256;
    public static ProviderProfile? Find(string id) => Index.Value.GetValueOrDefault(id);

    public static ProviderFormDefinition? Form(string provider, string type, string route, string? model = null, IReadOnlyList<string>? tags = null)
    {
        if (route.Length == 0 || model is not null && !model.StartsWith(provider + "/", StringComparison.Ordinal)) return null;
        ProviderFormDefinition? winner = null;
        var ambiguous = false;
        foreach (var form in Bundled.Value.Forms)
        {
            if (form.Provider != provider || form.Type != type || !form.Routes.Contains(route, StringComparer.Ordinal) ||
                form.Tag is not null && tags?.Contains(form.Tag, StringComparer.Ordinal) != true ||
                (form.Models is not null || form.ModelPrefixes is not null) && (model is null ||
                    form.Models?.Contains(model, StringComparer.Ordinal) != true &&
                    form.ModelPrefixes?.Any(prefix => model.StartsWith(prefix, StringComparison.Ordinal)) != true)) continue;
            if (winner is null || form.Priority > winner.Priority) { winner = form; ambiguous = false; }
            else if (form.Priority == winner.Priority) ambiguous = true;
        }
        if (ambiguous) throw new InvalidDataException($"Ambiguous provider form for {provider}/{type}/{route}.");
        return winner;
    }

    public static ProviderFormDefinition? Form(CatalogItem model, string type, string route) =>
        ChatProviderSettings.ProviderId(model.Id) is { } provider ? Form(provider, type, route, model.Id, model.Tags) : null;

    public static IReadOnlyList<ProviderProfile> Search(string query)
    {
        var term = query.Trim();
        return term.Length == 0 ? All : All.Where(provider => provider.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
            || provider.Id.Contains(term, StringComparison.OrdinalIgnoreCase)).ToArray();
    }
}

public sealed record ProviderFormDefinition(string Id, string Provider, string Type, IReadOnlyList<string> Routes, int Priority, JsonElement Schema)
{
    public IReadOnlyList<string>? Models { get; init; }
    public IReadOnlyList<string>? ModelPrefixes { get; init; }
    public string? Tag { get; init; }
}

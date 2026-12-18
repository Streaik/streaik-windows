using System.Text.Json;

namespace Streaik.Client;

public sealed class CatalogFavorites(IEnumerable<string>? models = null, IEnumerable<string>? agents = null)
{
    public HashSet<string> Models { get; } = Keys(models);
    public HashSet<string> Agents { get; } = Keys(agents);

    // The catalog can advertise multiple capabilities under the same provider-qualified ID.
    public static string ModelKey(CatalogItem model) => JsonSerializer.Serialize(new[] { model.Id, model.Type });

    private static HashSet<string> Keys(IEnumerable<string>? keys) =>
        (keys ?? []).Where(key => !string.IsNullOrWhiteSpace(key)).ToHashSet(StringComparer.Ordinal);
}

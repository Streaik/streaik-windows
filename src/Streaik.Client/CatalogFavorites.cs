using System.Text.Json;

namespace Streaik.Client;

public sealed class CatalogFavorites(IEnumerable<string>? models = null, IEnumerable<string>? agents = null, IEnumerable<string>? skills = null)
{
    public HashSet<string> Models { get; } = Keys(models);
    public HashSet<string> Agents { get; } = Keys(agents);
    public HashSet<string> Skills { get; } = Keys(skills);

    // The catalog can advertise multiple capabilities under the same provider-qualified ID.
    public static string ModelKey(CatalogItem model) => JsonSerializer.Serialize(new[] { model.Id, model.Type });

    // Local IDs are profile-scoped; central IDs are also scoped to their gateway.
    public static string SkillKey(Guid id) => SkillKey(id.ToString(), null);
    public static string SkillKey(string id, string? gatewayScope) => JsonSerializer.Serialize(new[] { id, gatewayScope });

    private static HashSet<string> Keys(IEnumerable<string>? keys) =>
        (keys ?? []).Where(key => !string.IsNullOrWhiteSpace(key)).ToHashSet(StringComparer.Ordinal);
}

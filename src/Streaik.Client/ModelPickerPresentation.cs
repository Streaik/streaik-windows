namespace Streaik.Client;

/// <summary>Model labels and provider groups for display. Catalog IDs remain unchanged for routing.</summary>
public static class ModelPickerPresentation
{
    public static string Label(CatalogItem model)
    {
        var name = model.Name.Trim();
        if (name.Length != 0 && !name.Equals(model.Id, StringComparison.Ordinal)) return name;
        return ShortId(model.Id);
    }

    public static string SelectionSummary(IEnumerable<CatalogItem> selected, IEnumerable<CatalogItem> visibleChoices)
    {
        var ids = visibleChoices.Select(model => model.Id).ToHashSet(StringComparer.Ordinal);
        var idsByShortId = ids.ToLookup(ShortId, StringComparer.Ordinal);
        return string.Join(", ", selected.Select(model =>
        {
            var shortId = ShortId(model.Id);
            // A nested ID without its provider can also match another visible model's full ID.
            return shortId == model.Id || (idsByShortId[shortId].Count() == 1 && !ids.Contains(shortId))
                ? Label(model) : model.Id;
        }));
    }

    public static string? ProviderId(CatalogItem model)
    {
        var prefix = PrefixLength(model.Id);
        if (prefix != 0) return model.Id[..prefix];
        var providers = model.Providers.Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        return providers.Length == 1 ? providers[0] : null;
    }

    public static string ProviderLabel(string? id) => id is null ? "Models" : ProviderDirectory.Find(id)?.Name ?? id;

    private static string ShortId(string id) => PrefixLength(id) is var prefix && prefix != 0 ? id[(prefix + 1)..] : id;

    private static int PrefixLength(string id) => id.IndexOf('/') is var slash && slash > 0 && slash < id.Length - 1 ? slash : 0;
}

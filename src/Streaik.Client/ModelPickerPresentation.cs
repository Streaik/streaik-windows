namespace Streaik.Client;

/// <summary>Model labels and provider groups for display. Catalog IDs remain unchanged for routing.</summary>
public static class ModelPickerPresentation
{
    public static string Label(CatalogItem model)
    {
        var name = model.Name.Trim();
        if (name.Length != 0 && !name.Equals(model.Id, StringComparison.Ordinal)) return name;
        var prefix = PrefixLength(model.Id);
        return prefix == 0 ? model.Id : model.Id[(prefix + 1)..];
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

    private static int PrefixLength(string id) => id.IndexOf('/') is var slash && slash > 0 && slash < id.Length - 1 ? slash : 0;
}

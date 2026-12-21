namespace Streaik.Client;

public static class ModelSelection
{
    private static bool IsVoice(CatalogItem model) => model.Tags.Contains("voice", StringComparer.Ordinal);

    public static IEnumerable<CatalogItem> VisibleModels(IEnumerable<CatalogItem> catalog, bool showVoiceModels) =>
        showVoiceModels ? catalog : catalog.Where(model => !IsVoice(model));

    // Null means the selection is unchanged; an empty replacement means use eligible defaults.
    public static string[]? WithoutHiddenVoiceChoices(IEnumerable<CatalogItem> catalog, IReadOnlyList<string>? ids, bool showVoiceModels)
    {
        if (showVoiceModels || ids is not { Count: > 0 }) return null;
        var choices = catalog.ToLookup(model => model.Id, StringComparer.Ordinal);
        return ids.Any(id => choices.Contains(id) && choices[id].All(IsVoice))
            ? ids.Where(id => choices[id].Any(model => !IsVoice(model))).ToArray() : null;
    }

    public static CatalogItem[] Pick(IEnumerable<CatalogItem> catalog, IReadOnlyList<string> ids, bool multiple)
    {
        if (ids.Count == 0) return [];
        // Selection and routing use IDs; several catalog capabilities can share the same ID.
        var byId = catalog.DistinctBy(model => model.Id, StringComparer.Ordinal).ToDictionary(model => model.Id, StringComparer.Ordinal);
        return ids.Distinct(StringComparer.Ordinal).Select(byId.GetValueOrDefault).OfType<CatalogItem>()
            .Take(multiple ? ids.Count : 1).ToArray();
    }

    public static CatalogItem[] ForChat(IEnumerable<CatalogItem> catalog, AppAgentDefinition? agent, IReadOnlyList<string>? ids, bool multiple)
    {
        // Only an untouched picker uses the app agent defaults or the Windows first-model fallback.
        if (ids is not null) return Pick(catalog, ids, multiple);
        var models = catalog.ToArray();
        var defaults = agent?.ConfiguredModels.Where(model => model.Type != "decision").Select(model => model.Id).ToArray() ?? [];
        var selected = Pick(models, defaults, multiple);
        return selected.Length > 0 ? selected : models.Take(1).ToArray();
    }

    public static string[] ApplyChange(IEnumerable<string> current, IEnumerable<string> removed, IEnumerable<string> added, bool multiple) =>
        (multiple ? current.Except(removed, StringComparer.Ordinal) : []).Concat(added).Distinct(StringComparer.Ordinal).ToArray();
}

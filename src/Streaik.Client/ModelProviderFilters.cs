using System.Text.Json.Serialization;

namespace Streaik.Client;

[JsonConverter(typeof(JsonStringEnumConverter<ModelProviderType>))]
public enum ModelProviderType { Language, Realtime, Image, Video, Speech, Transcription }

/// <summary>Picker visibility preferences, independent of API keys and route availability.</summary>
public sealed class ModelProviderFilters
{
    private readonly Dictionary<ModelProviderType, HashSet<string>> _disabled = [];

    public ModelProviderFilters(Dictionary<ModelProviderType, string[]>? disabled = null)
    {
        if (disabled is null) return;
        foreach (var (type, ids) in disabled)
            if (ids is not null && Enum.IsDefined(type))
                _disabled[type] = ids.Where(id => !string.IsNullOrWhiteSpace(id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public bool IsEnabled(ModelProviderType type, string provider) => _disabled.GetValueOrDefault(type)?.Contains(provider) != true;

    public void SetEnabled(ModelProviderType type, string provider, bool enabled)
    {
        if (enabled) _disabled.GetValueOrDefault(type)?.Remove(provider);
        else
        {
            if (!_disabled.TryGetValue(type, out var ids)) _disabled[type] = ids = new(StringComparer.OrdinalIgnoreCase);
            ids.Add(provider);
        }
    }

    internal Dictionary<ModelProviderType, string[]> Snapshot() => _disabled.Where(entry => entry.Value.Count > 0)
        .ToDictionary(entry => entry.Key, entry => entry.Value.Order(StringComparer.OrdinalIgnoreCase).ToArray());

    public CatalogItem[] VisibleChoices(ModelProviderType type, IEnumerable<CatalogItem> models, IEnumerable<string> selectedIds)
    {
        // An existing selection stays visible and usable until the user removes it.
        var selected = selectedIds.ToHashSet(StringComparer.Ordinal);
        return models.Where(model => selected.Contains(model.Id) || ModelPickerPresentation.ProviderId(model) is not { } provider
            || IsEnabled(type, provider)).ToArray();
    }

    public static string[] ProviderIds(IEnumerable<CatalogItem> models) => models.Select(ModelPickerPresentation.ProviderId)
        .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    public static bool IsRealtime(CatalogItem model) => model.Type == "realtime"
        || model.Type == "audio" && model.Tags.Contains("realtime", StringComparer.OrdinalIgnoreCase);
}

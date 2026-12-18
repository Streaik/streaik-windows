namespace Streaik.Client;

public sealed record CatalogPickerGroup(string Label, CatalogItem[] Items);

public static class CatalogPickerGroups
{
    public static CatalogPickerGroup[] Models(IEnumerable<CatalogItem> models, string term, string modelsLabel,
        string favoritesLabel, IReadOnlySet<string> favorites)
    {
        var starred = new List<CatalogItem>();
        var groups = new List<CatalogPickerGroup>();
        foreach (var group in models.DistinctBy(item => (item.Id, item.Type))
            .GroupBy(ModelPickerPresentation.ProviderId, StringComparer.OrdinalIgnoreCase)
            .Select(group => (Name: group.Key is null ? modelsLabel : ModelPickerPresentation.ProviderLabel(group.Key), Models: group))
            .OrderBy(group => group.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var providerMatches = Contains(group.Name, term) || HasId(group.Models.Key, term);
            var other = new List<CatalogItem>();
            foreach (var model in group.Models)
            {
                var item = model with { Name = ModelPickerPresentation.Label(model) };
                var favorite = favorites.Count > 0 && favorites.Contains(CatalogFavorites.ModelKey(model));
                if (providerMatches || Matches(item, term) || favorite && Contains(favoritesLabel, term))
                    (favorite ? starred : other).Add(item);
            }
            if (other.Count > 0) groups.Add(new(group.Name, other.ToArray()));
        }
        return WithFavorites(favoritesLabel, starred, groups);
    }

    public static CatalogPickerGroup[] Agents(IEnumerable<CatalogItem> agents, string term, string favoritesLabel,
        string centralLabel, string localLabel, Func<CatalogItem, bool> isCentral, IReadOnlySet<string> favorites)
    {
        var starred = new List<CatalogItem>();
        var metadata = new Dictionary<string, List<CatalogItem>>(StringComparer.Ordinal);
        var central = new List<CatalogItem>();
        var local = new List<CatalogItem>();
        foreach (var agent in agents.DistinctBy(agent => agent.Id).OrderBy(agent => agent.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var matches = Matches(agent, term);
            if (favorites.Contains(agent.Id))
            {
                if (matches || Contains(favoritesLabel, term)) starred.Add(agent);
                continue;
            }
            var labels = agent.OwnedBy?.Trim() is { Length: > 0 } owner ? [owner]
                : agent.Tags.Select(tag => tag.Trim()).Where(tag => tag.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
            if (labels.Length == 0)
            {
                var hosted = isCentral(agent);
                if (matches || Contains(hosted ? centralLabel : localLabel, term)) (hosted ? central : local).Add(agent);
            }
            foreach (var label in labels)
            {
                if (!matches && !Contains(label, term)) continue;
                if (!metadata.TryGetValue(label, out var group)) metadata.Add(label, group = []);
                group.Add(agent);
            }
        }
        return WithFavorites(favoritesLabel, starred,
            metadata.OrderBy(group => group.Key, StringComparer.CurrentCultureIgnoreCase)
                .Select(group => new CatalogPickerGroup(group.Key, group.Value.ToArray()))
                .Append(new(centralLabel, central.ToArray())).Append(new(localLabel, local.ToArray())));
    }

    private static CatalogPickerGroup[] WithFavorites(string label, IEnumerable<CatalogItem> favorites, IEnumerable<CatalogPickerGroup> rest) =>
        rest.Prepend(new(label, favorites.ToArray())).Where(group => group.Items.Length > 0).ToArray();

    private static bool Matches(CatalogItem item, string term) => Contains(item.Name, term) || HasId(item.Id, term);
    private static bool Contains(string value, string term) => value.Contains(term, StringComparison.CurrentCultureIgnoreCase);
    private static bool HasId(string? value, string term) => value?.Contains(term, StringComparison.OrdinalIgnoreCase) == true;
}

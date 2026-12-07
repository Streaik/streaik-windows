namespace Streaik.Client;

public sealed record AppAgentLibrary(Dictionary<string, AppAgentDefinition> Local, Dictionary<string, AppAgentDefinition> Overrides)
{
    public static AppAgentLibrary Empty => new([], []);

    public AppAgentCatalog Apply(AppAgentCatalog catalog) => catalog with
    {
        Defaults = catalog.Defaults.Select(entry => Overrides.TryGetValue(entry.Id, out var definition)
            ? entry with { Definition = definition with { Name = entry.Definition.Name }, IsOverride = true } : entry)
            .Concat(Local.Select(entry => new AppAgentEntry(entry.Key, entry.Value) { IsLocal = true })).ToArray()
    };

    public AppAgentLibrary Save(AppAgentCatalog catalog, AppAgentEntry? entry, AppAgentDefinition definition)
    {
        if (!ValidDefinition(definition)) throw new ClientFailure("Invalid agent definition.");
        if (entry is not { IsLocal: false })
        {
            var id = entry?.Id ?? Guid.NewGuid().ToString("N");
            if (entry is not null && !Local.ContainsKey(id)) throw new ClientFailure("This local agent is no longer available.");
            return this with { Local = new(Local, StringComparer.Ordinal) { [id] = definition } };
        }

        if (catalog.Defaults.FirstOrDefault(item => item.Id == entry.Id) is not { } bundled)
            throw new ClientFailure("This bundled agent is no longer available.");
        return this with { Overrides = new(Overrides, StringComparer.Ordinal) { [entry.Id] = definition with { Name = bundled.Definition.Name } } };
    }

    internal bool IsValid() => Local is not null && Overrides is not null
        && Local.All(entry => Guid.TryParseExact(entry.Key, "N", out _) && ValidDefinition(entry.Value))
        && Overrides.All(entry => AppAgentCatalog.ValidId(entry.Key) && ValidDefinition(entry.Value));

    private static bool ValidDefinition(AppAgentDefinition? definition) => definition is not null
        && !string.IsNullOrWhiteSpace(definition.Name) && !string.IsNullOrWhiteSpace(definition.Description)
        && !string.IsNullOrWhiteSpace(definition.Instructions)
        && (definition.Model is null || !string.IsNullOrWhiteSpace(definition.Model.Id))
        && (definition.Models is null || definition.Models.All(model => model is not null && !string.IsNullOrWhiteSpace(model.Id)));
}

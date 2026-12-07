namespace Streaik.Client;

public enum AgentDestination { Chat, Images, Videos, Speech, Transcriptions }

public sealed record AgentLaunchTarget(AgentDestination Destination, string[] ModelIds)
{
    public static AgentLaunchTarget[] Resolve(AppAgentDefinition definition, ILookup<string, CatalogItem> catalog)
    {
        // The catalog can list decision and language variants under the same ID.
        // Only recognized primary models contribute actions, never auxiliary models.
        return definition.ConfiguredModels.SelectMany(model => catalog[model.Id])
            .Select(model => (model.Id, Destination: DestinationFor(model)))
            .Where(model => model.Destination.HasValue)
            .GroupBy(model => model.Destination.GetValueOrDefault())
            .Select(group => new AgentLaunchTarget(group.Key, group.Select(model => model.Id).Distinct(StringComparer.Ordinal).ToArray()))
            .ToArray();
    }

    private static AgentDestination? DestinationFor(CatalogItem model) => model.Type switch
    {
        "image" => AgentDestination.Images,
        "video" => AgentDestination.Videos,
        "speech" or "text-to-speech" => AgentDestination.Speech,
        "transcription" => AgentDestination.Transcriptions,
        _ => AgentChatRoute.IsLanguageModel(model) ? AgentDestination.Chat : null
    };

    public string[] PickModels(IEnumerable<CatalogItem> compatible, bool multiple) =>
        ModelSelection.Pick(compatible, ModelIds, multiple).Select(model => model.Id).ToArray();
}

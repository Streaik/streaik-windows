namespace Streaik.Client;

public enum AgentDestination { Chat, Images, Videos, Speech, Transcriptions }

public sealed record AgentLaunchTarget(AgentDestination Destination, string[] ModelIds)
{
    public static AgentLaunchTarget[] Resolve(AppAgentDefinition definition, ILookup<string, CatalogItem> catalog)
    {
        var models = definition.ConfiguredModels.ToArray();
        if (models.Length == 0) return [new(AgentDestination.Chat, [])];

        // Only primary models drive the launch action. Auxiliary models (for example,
        // live transcription on a chat agent) do not change the agent's destination.
        return models.Select(model => (Model: model, Type: EffectiveType(model)))
            .Where(item => item.Type != "decision")
            .GroupBy(item => item.Type switch
            {
                "image" => AgentDestination.Images,
                "video" => AgentDestination.Videos,
                "speech" or "text-to-speech" => AgentDestination.Speech,
                "transcription" => AgentDestination.Transcriptions,
                _ => AgentDestination.Chat
            })
            .Select(group => new AgentLaunchTarget(group.Key, group.Select(item => item.Model.Id).Distinct(StringComparer.Ordinal).ToArray()))
            .ToArray();

        string? EffectiveType(AppAgentModel model)
        {
            if (!string.IsNullOrWhiteSpace(model.Type)) return model.Type.Trim().ToLowerInvariant();
            // The directory can have both an answer model and a decision model with the same ID.
            var onlyDecisions = catalog.Contains(model.Id);
            foreach (var match in catalog[model.Id])
            {
                var type = match.Type?.Trim().ToLowerInvariant();
                if (type == "decision") continue;
                if (!string.IsNullOrEmpty(type)) return type;
                onlyDecisions = false;
            }
            return onlyDecisions ? "decision" : null;
        }
    }

    public string[] PickModels(IEnumerable<CatalogItem> compatible, bool multiple) =>
        ModelSelection.Pick(compatible, ModelIds, multiple).Select(model => model.Id).ToArray();
}

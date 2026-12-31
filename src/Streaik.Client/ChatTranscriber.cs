using System.Text.Json;
using System.Text.Json.Nodes;
using static Streaik.Client.RealtimeTranscriptionRequest;

namespace Streaik.Client;

public sealed record ChatTranscriber(CatalogItem Model, string? Language)
{
    public bool SupportsSpeechStart => RealtimeTranscriptionModels.Provider(Model) is "reson8" or "shihab" or "vatistech" or "meetwave" or "duudlaga" or "voicelab";
    public bool DrainOnStop => ReportsFinalUsage || RealtimeTranscriptionModels.Provider(Model) is "reson8" or "vatistech" or "duudlaga" or "voicelab";
    public bool ReportsFinalUsage => RealtimeTranscriptionModels.Provider(Model) is "shihab" or "meetwave";
    internal JsonObject? Native { get; init; }

    public static ChatTranscriber? Choose(IEnumerable<CatalogItem> catalog, AppAgentDefinition? agent, AppAgentDefinition? fallback,
        IReadOnlyDictionary<string, JsonObject>? liveOptions = null)
    {
        var candidates = new List<AppAgentModel>();
        if (agent?.Extra?.GetValueOrDefault("transcription") is { ValueKind: JsonValueKind.Object } primary
            && ReadString(primary, "id") is { Length: > 0 } id)
        {
            var metadata = Field(primary, "providerMetadata");
            candidates.Add(new(id, ReadString(primary, "type")) { Extra = new() { ["providerMetadata"] = metadata } });
        }
        candidates.AddRange(fallback?.ConfiguredModels ?? []);
        foreach (var candidate in candidates)
        {
            if (candidate.Type is not (null or "transcription")) continue;
            var model = catalog.FirstOrDefault(item => item.Id == candidate.Id);
            if (model is null) continue;
            var settings = Field(candidate.Extra?.GetValueOrDefault("providerMetadata") ?? default, model.Id.Split('/')[0]);
            if (!RealtimeTranscriptionModels.SupportsChatTurns(model, ReadString(settings, "language"))) continue;
            if (RealtimeTranscriptionModels.Provider(model) is "reson8" or "fourhz" or "vatistech" or "meetwave" or "duudlaga" or "voicelab")
            {
                var options = liveOptions?.GetValueOrDefault(model.Id)?.DeepClone().AsObject() ?? new JsonObject();
                if (settings.ValueKind == JsonValueKind.Object)
                    foreach (var item in settings.EnumerateObject()) options[item.Name] = JsonNode.Parse(item.Value.GetRawText());
                if (RealtimeTranscriptionModels.Provider(model) == "fourhz") return new(model, ReadString(settings, "language_code")) { Native = options };
                if (RealtimeTranscriptionModels.Provider(model) is "reson8" or "duudlaga" or "voicelab") return new(model, ReadString(settings, "language")) { Native = options };
                if (model.Id.StartsWith("meetwave/", StringComparison.Ordinal))
                    return new(model, model.Id.Split('/').ElementAtOrDefault(2) ?? ReadString(settings, "language")) { Native = options };
                options["commit"] = "turn";
                return new(model, null) { Native = options };
            }
            var input = Field(Field(Field(Field(settings, "session"), "audio"), "input"), "transcription");
            var language = ReadString(input, "language") ?? FirstLanguage(Field(input, "languages")) ?? ReadString(settings, "language")
                ?? FirstLanguage(Field(Field(Field(settings, "bidiGenerateContentSetup"), "inputAudioTranscription"), "languageCodes"));
            return new(model, language)
            {
                Native = RealtimeTranscriptionModels.Provider(model) == "morph" && Field(settings, "session") is { ValueKind: JsonValueKind.Object } session
                    ? JsonNode.Parse(session.GetRawText())?.AsObject()
                    : RealtimeTranscriptionModels.Provider(model) == "shihab" && settings.ValueKind == JsonValueKind.Object
                        ? JsonNode.Parse(settings.GetRawText())?.AsObject() : null
            };
        }
        return null;
    }

    private static string? FirstLanguage(JsonElement values) => values.ValueKind == JsonValueKind.Array
        ? values.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString())
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) : null;
}

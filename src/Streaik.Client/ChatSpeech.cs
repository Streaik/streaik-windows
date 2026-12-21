using System.Text.Json;
using System.Text.Json.Nodes;
using static Streaik.Client.RealtimeTranscriptionRequest;

namespace Streaik.Client;

public sealed record ChatSpeech(CatalogItem Model, SpeechSettings Settings)
{
    public static ChatSpeech? Choose(IEnumerable<CatalogItem> catalog, AppAgentDefinition? agent, AppAgentDefinition? fallback, SpeechSettings? preferences = null)
    {
        var speech = agent?.Extra?.GetValueOrDefault("speech") ?? default;
        var configured = ReadString(Field(speech, "model"), "id");
        var model = configured is null ? fallback?.ConfiguredModels.Select(row => Find(row.Id)).OfType<CatalogItem>().FirstOrDefault() : Find(configured);
        if (model is null) return null;
        var format = Field(speech, "outputFormat");
        var type = ReadString(format, "type") switch
        {
            "audio/mpeg" => "mp3", "audio/wav" => "wav", "audio/ogg" => "opus", "audio/aac" => "aac", "audio/flac" => "flac",
            "audio/pcm" or "audio/l16" => "pcm", var other => other
        };
        var speed = Field(speech, "speed");
        var provider = RealtimeSpeechModels.Provider(model);
        var realtime = IsRealtimeChatSpeech(provider);
        var newProvider = provider is "evomlabs" or "zeligate" or "addisai";
        var stored = newProvider ? preferences?.Normalized() ?? new SpeechSettings() : new();
        var settings = stored with { Route = newProvider ? SpeechRoute.Automatic : realtime ? SpeechRoute.WebSocket : SpeechRoute.ApiSpeech,
            Vercel = new(ReadString(speech, "voice") ?? stored.Vercel.Voice, ReadString(speech, "instructions") ?? stored.Vercel.Instructions,
                speed.ValueKind == JsonValueKind.Number && speed.TryGetDouble(out var value) ? value : stored.Vercel.Speed,
                (realtime && type == "pcm" ? "wav" : type) ?? stored.Vercel.OutputFormat, ReadString(speech, "language") ?? stored.Vercel.Language) };
        if (Field(format, "rate") is { ValueKind: JsonValueKind.Number } rate && rate.TryGetInt32(out var hz)
            && type is "pcm" or "wav" && provider is not ("cartesia" or "mistral" or "evomlabs" or "zeligate")) settings.Providers[provider ?? "breadtts"] = new JsonObject { ["sample_rate"] = hz };
        return new(model, settings);

        CatalogItem? Find(string id) => catalog.FirstOrDefault(row => row.Id == id &&
            (id is "breadtts/bread-1" or "breadtts/bread-premium-2" && row.Type is "speech" or "text-to-speech"
                || IsRealtimeChatSpeech(RealtimeSpeechModels.Provider(row))));
    }

    private static bool IsRealtimeChatSpeech(string? provider) => provider is "smallestai" or "cartesia" or "deepgram" or "mistral" or "evomlabs" or "zeligate" or "addisai";
}

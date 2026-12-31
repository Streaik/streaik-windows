using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Streaik.Client;

[JsonConverter(typeof(JsonStringEnumConverter<TranscriptionRoute>))]
public enum TranscriptionRoute { ApiTranscriptions, AudioTranscriptions, ApiStream }

public static class TranscriptionRoutes
{
    public static string Path(this TranscriptionRoute route) => route switch
    {
        TranscriptionRoute.ApiTranscriptions => "api/transcriptions",
        TranscriptionRoute.AudioTranscriptions => "v1/audio/transcriptions",
        TranscriptionRoute.ApiStream => "api/transcriptions/stream",
        _ => throw new ArgumentOutOfRangeException(nameof(route))
    };

    public static int UploadLimit(this TranscriptionRoute route) => route == TranscriptionRoute.AudioTranscriptions
        ? 25 * 1024 * 1024 - 16 * 1024 : (30_000_000 - 64 * 1024) * 3 / 4;

    // The chosen route or provider reports unsupported uploads; realtime tags only describe live sessions.
    public static bool SupportsFile(this TranscriptionRoute route, CatalogItem model) => model.Type == "transcription" && model.Id != "voicelab/sado-v2-live";
}

public sealed record TranscriptionSettings
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, JsonObject>? ByProvider { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, JsonObject>? LiveOptions { get; init; }
    public TranscriptionRoute Route { get; init; }
    public string? Model { get; init; }
    public string[] TimestampGranularities { get; init; } = [];
    public OpenAITranscriptionSettings OpenAI { get; init; } = new();
    public OpenAITranscriptionSettings BreadTTS { get; init; } = new();
    public string? VoiceMakerLanguage { get; init; }
    public string? KhayaLanguage { get; init; }
    public string? KhayaTimestamps { get; init; }
    public bool? NavanaDiagnostics { get; init; }
    public bool? NavanaParseNumber { get; init; }
    public string? SpeechmaticsRegion { get; init; }
    public string? SpeechmaticsLanguage { get; init; }
    public string? SmallestPulseLanguage { get; init; }
    public string? CartesiaWhisperLanguage { get; init; }
    public TranscriptionSplitPreferences Split { get; init; } = new();

    public string? RealtimeLanguage(CatalogItem model) => model.Id switch
    {
        "smallestai/pulse-2" => "en", "smallestai/pulse" => SmallestPulseLanguage,
        "cartesia/transcription/realtime/manual/ink-whisper" => CartesiaWhisperLanguage,
        _ => RealtimeTranscriptionModels.Provider(model) switch
        {
            "speechmatics" => SpeechmaticsLanguage, "openai" => OpenAI.Language,
            "breadtts" => BreadTTS.Language, "voicemaker" => VoiceMakerLanguage, _ => null
        }
    };

    public JsonObject LiveDraft(CatalogItem model)
    {
        if (LiveOptions?.GetValueOrDefault(model.Id) is { } saved) return (JsonObject)saved.DeepClone();
        var language = RealtimeLanguage(model);
        return RealtimeTranscriptionModels.Provider(model) switch
        {
            "speechmatics" => new() { ["region"] = SpeechmaticsRegion, ["transcription_config"] = new JsonObject { ["language"] = language } },
            "openai" when language is not null => new() { ["audio"] = new JsonObject { ["input"] = new JsonObject
            { ["transcription"] = model.Id.StartsWith("openai/gpt-live-transcribe", StringComparison.Ordinal)
                ? new JsonObject { ["languages"] = new JsonArray(language) } : new JsonObject { ["language"] = language } } } },
            "voicemaker" or "breadtts" or "smallestai" or "cartesia" when language is not null => new() { ["language"] = language },
            _ => new()
        };
    }

    internal TranscriptionSettings Normalized() => this with
    {
        Route = Enum.IsDefined(Route) ? Route : TranscriptionRoute.ApiTranscriptions,
        OpenAI = (OpenAI ?? new()).Normalized(),
        TimestampGranularities = (TimestampGranularities ?? []).Where(value => value is "word" or "segment").Distinct(StringComparer.Ordinal).ToArray(),
        BreadTTS = (BreadTTS ?? new()).Normalized(),
        SpeechmaticsRegion = SpeechmaticsRegion is "global" or "eu" or "us" or "au" ? SpeechmaticsRegion : null,
        Split = (Split ?? new()).Normalized()
    };
}

public sealed record TranscriptionSplitPreferences
{
    public const int MinOverlap = 0, MaxOverlap = 60, MinChunkSizeMb = 1, MaxChunkSizeMb = 100;
    public const int BytesPerMb = 1024 * 1024;
    public const int MaxInputBytes = 100 * BytesPerMb;
    public const int MaxDurationSeconds = 2 * 60 * 60;

    public bool Enabled { get; init; } = true;
    public int OverlapSeconds { get; init; } = 5;
    public int ChunkSizeMb { get; init; } = 15;

    public int ChunkLimit(TranscriptionRoute route) => Math.Min(route.UploadLimit(), Math.Clamp(ChunkSizeMb, MinChunkSizeMb, MaxChunkSizeMb) * BytesPerMb);

    internal TranscriptionSplitPreferences Normalized() => this with
    {
        OverlapSeconds = Math.Clamp(OverlapSeconds, MinOverlap, MaxOverlap),
        ChunkSizeMb = Math.Clamp(ChunkSizeMb, MinChunkSizeMb, MaxChunkSizeMb)
    };
}

public sealed record OpenAITranscriptionSettings
{
    public string? Language { get; init; }
    public string? Prompt { get; init; }
    public double? Temperature { get; init; }
    public string? ResponseFormat { get; init; }
    public string[] Timestamps { get; init; } = [];

    public static bool IsDiarized(string model) => model.Contains("transcribe-diarize", StringComparison.Ordinal);
    public static string[] Formats(string model) => model is "openai/whisper-1" or "moses/stt" or "sm/sm-asr-v1" or "sm/sm-asr-v2" or "meetwave/batch"
        || model == "kittenml/kitten-asr-pro-enhanced" || model.StartsWith("qevron/", StringComparison.Ordinal)
        || model.StartsWith("breadtts/", StringComparison.Ordinal) || model.StartsWith("fluence/", StringComparison.Ordinal) ? ["verbose_json", "json", "text", "srt", "vtt"]
        : model == "readaloudai/speech-to-text" ? ["verbose_json", "json", "text"]
        : IsDiarized(model) ? ["diarized_json", "json", "text"] : ["json", "text"];

    public string FormatFor(string model)
    {
        var formats = Formats(model);
        return ResponseFormat is { } format && formats.Contains(format) ? format : formats[0];
    }

    internal OpenAITranscriptionSettings Normalized() => this with
    {
        Language = Trim(Language, 35), Prompt = Trim(Prompt, 1000),
        Temperature = Temperature is >= 0 and <= 1 ? Temperature : null,
        Timestamps = (Timestamps ?? []).Where(value => value is "word" or "segment").Distinct(StringComparer.Ordinal).ToArray()
    };

    internal JsonObject Options(TranscriptionRoute route, string model)
    {
        var native = route == TranscriptionRoute.AudioTranscriptions;
        var format = FormatFor(model);
        var options = new JsonObject();
        if (Language is { } language) options["language"] = language;
        if (!IsDiarized(model))
        {
            if (Prompt is { } prompt) options["prompt"] = prompt;
            if (Temperature is { } temperature) options["temperature"] = temperature;
        }
        else if (route != TranscriptionRoute.ApiStream) options["chunking_strategy"] = "auto";

        if (native) options["response_format"] = format;
        if ((model == "openai/whisper-1" || model.StartsWith("breadtts/", StringComparison.Ordinal) || model.StartsWith("fluence/", StringComparison.Ordinal)) && Timestamps.Length > 0)
        {
            // Native multipart repeats the field. The SDK batch adapter accepts one value per key.
            if (native && format == "verbose_json") options["timestamp_granularities[]"] = new JsonArray(Timestamps.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray());
            else if (route == TranscriptionRoute.ApiTranscriptions) options["timestamp_granularities[]"] = Timestamps[0];
        }
        return options;
    }

    private static string? Trim(string? value, int max) => value?.Trim() is { Length: > 0 } trimmed ? trimmed[..Math.Min(trimmed.Length, max)] : null;
}

public static class TranscriptionAudioFiles
{
    private static readonly Dictionary<string, string> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        [".mp3"] = "audio/mpeg", [".mpga"] = "audio/mpeg", [".mpeg"] = "audio/mpeg", [".wav"] = "audio/wav",
        [".m4a"] = "audio/mp4", [".mp4"] = "audio/mp4", [".webm"] = "audio/webm", [".flac"] = "audio/flac",
        [".ogg"] = "audio/ogg", [".oga"] = "audio/ogg", [".opus"] = "audio/ogg", [".aac"] = "audio/aac",
        [".aif"] = "audio/aiff", [".aiff"] = "audio/aiff", [".wma"] = "audio/x-ms-wma", [".mov"] = "audio/quicktime"
    };

    public static IEnumerable<string> Extensions => Types.Keys;

    public static string? MediaType(string fileName, string? contentType = null)
    {
        if (Types.TryGetValue(System.IO.Path.GetExtension(fileName), out var type)) return type;
        if (contentType?.Split(';', 2)[0].Trim().ToLowerInvariant() is { Length: > 6 and <= 80 } audio
            && audio.StartsWith("audio/", StringComparison.Ordinal)
            && audio.AsSpan(6).IndexOfAnyExcept("abcdefghijklmnopqrstuvwxyz0123456789.+-_") < 0) return audio;
        return null;
    }
}

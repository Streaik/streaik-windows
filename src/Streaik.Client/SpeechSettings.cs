using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Streaik.Client;

[JsonConverter(typeof(JsonStringEnumConverter<SpeechRoute>))]
public enum SpeechRoute { ApiSpeech, ApiStream, AudioSpeech, Automatic, WebSocket }

public sealed record SpeechOptions(string? Voice = null, string? Instructions = null, double? Speed = null,
    string? OutputFormat = null, string? Language = null, string? StreamFormat = null)
{
    internal SpeechOptions Normalize(bool native) => new(
        Limit(Voice, 200), Limit(Instructions, 4096), Speed >= (native ? .25 : .5) && Speed <= (native ? 4 : 2) ? Speed : null,
        OutputFormat is { } format && SpeechSettings.Formats.Contains(format) ? format : null,
        native ? null : Limit(Language, 35), native && StreamFormat is ("sse" or "audio") ? StreamFormat : null);

    internal static string? Limit(string? value, int max) => value?.Trim() is { Length: > 0 } text ? text[..Math.Min(text.Length, max)] : null;
}

public sealed record SpeechProviderField(string Key, string Label, double? Min = null, double? Max = null, double Step = .01, string[]? Choices = null);

public sealed record SpeechSettings
{
    public static IReadOnlyList<string> Formats { get; } = Array.AsReadOnly(new[] { "mp3", "wav", "opus", "aac", "flac", "pcm" });
    public static IReadOnlyList<string> Voices { get; } = Array.AsReadOnly(new[] { "alloy", "ash", "ballad", "coral", "echo", "fable", "onyx", "nova", "sage", "shimmer", "verse", "marin", "cedar" });
    public static IReadOnlyDictionary<string, SpeechProviderField[]> ProviderFields { get; } = new Dictionary<string, SpeechProviderField[]>
    {
        ["breadtts"] = [new("normalize", "Normalize"), new("chunk_silence_ms", "Pause (ms)", 0, 2000, 1), new("sample_rate", "Sample rate", 8000, 48000, 1)],
        ["deepgram"] = [new("sample_rate", "Sample rate", 8000, 48000, 1), new("bit_rate", "Bit rate", 8000, 320000, 1), new("mip_opt_out", "Opt out of model improvement")],
        ["smallestai"] = [new("sample_rate", "Sample rate", 8000, 44100, 1)],
        ["elevenlabs"] = [new("stability", "Stability", 0, 1), new("similarity_boost", "Similarity boost", 0, 1), new("style", "Style", 0, 1), new("use_speaker_boost", "Speaker boost")],
        ["evomlabs"] = [new("cfg_value", "CFG value", 0, 4, .1), new("dit_steps", "DIT steps", 0, 64, 1)],
        ["zeligate"] = [new("stability", "Stability", 0, 1), new("style", "Style", 0, 1)],
        ["khayaai"] = [new("stream", "Stream")],
        ["navana"] = [new("lang", "Language", Choices: ["bn", "en", "gu", "hi", "kn", "ml", "mr", "or", "ta", "te"]),
            new("output_format", "Encoding", Choices: ["8000:pcm16", "16000:pcm16", "24000:pcm16", "8000:float32", "16000:float32", "24000:float32"]),
            new("num_step", "Steps", 1, 100, 1), new("romanized", "Romanized")],
        ["mayaresearch"] = [new("language", "Language", Choices: ["hi", "te", "bn", "gu", "kn", "ml", "mr", "or", "pa", "ta", "en"]),
            new("sample_rate", "Sample rate", Choices: ["8000", "16000", "24000"]), new("encoding", "Encoding", Choices: ["pcm_s16le", "mulaw"])]
    };

    public SpeechRoute Route { get; init; } = SpeechRoute.Automatic;
    [JsonInclude]
    internal int RoutePreferenceVersion { get; init; }
    public SpeechOptions Vercel { get; init; } = new();
    public SpeechOptions Native { get; init; } = new();
    public Dictionary<string, JsonObject> Providers { get; init; } = new(StringComparer.Ordinal);
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GoogleSingleSpeech? GoogleSpeech { get; init; }
    public GoogleSpeechSpeaker[] GoogleSpeakers { get; init; } = [];

    public SpeechSettings Normalized()
    {
        var providers = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var (provider, input) in Providers ?? [])
            if (input is not null) providers[provider] = NativeOptions(provider, input);
        var speakers = (GoogleSpeakers ?? []).Take(2).Where(row => row?.Speaker is { } speaker && !string.IsNullOrWhiteSpace(speaker)
            && GoogleSpeechTranscript.Voices.Contains(row.Voice)).Select(row => row with { Speaker = row.Speaker.Trim()[..Math.Min(row.Speaker.Trim().Length, 128)] }).ToArray();
        return this with { Route = Enum.IsDefined(Route) ? Route : SpeechRoute.Automatic,
            Vercel = (Vercel ?? new()).Normalize(false), Native = (Native ?? new()).Normalize(true), Providers = providers,
            GoogleSpeech = GoogleSpeech?.Normalized(), GoogleSpeakers = speakers };

    }

    public static string? FieldContainer(string provider) => provider is "elevenlabs" or "zeligate" ? "voice_settings" : null;

    private static JsonObject NativeOptions(string provider, JsonObject input)
    {
        var options = (JsonObject)input.DeepClone();
        var container = FieldContainer(provider);
        if (container is not null && (!options.ContainsKey(container) || options[container] is JsonObject))
        {
            var nested = options[container] as JsonObject ?? new();
            foreach (var field in ProviderFields[provider])
                if (!nested.ContainsKey(field.Key) && options.Remove(field.Key, out var stored)) nested[field.Key] = stored;
            if (nested.Count > 0 && nested.Parent is null) options[container] = nested;
        }
        if (provider == "mayaresearch" && options["sample_rate"] is JsonValue value && value.TryGetValue<string>(out var hz)
            && hz is "8000" or "16000" or "24000" && int.TryParse(hz, out var rate)) options["sample_rate"] = rate;
        return options;
    }

    internal SpeechOptions ForProvider(string provider)
    {
        var options = Route == SpeechRoute.AudioSpeech ? Native : Vercel;
        if (provider == "openai" && Route != SpeechRoute.AudioSpeech)
            options = options with { Voice = Native.Voice ?? options.Voice, Speed = Native.Speed ?? options.Speed,
                Instructions = Native.Instructions ?? options.Instructions, OutputFormat = Native.OutputFormat ?? options.OutputFormat };
        if (provider == "openai") options = options with { Voice = options.Voice ?? "alloy" };
        if (provider == "google") options = options with { OutputFormat = options.OutputFormat ?? "wav" };
        return options;
    }

    internal JsonObject? Extensions(string provider)
    {
        return Providers.GetValueOrDefault(provider) is { Count: > 0 } preferences ? NativeOptions(provider, preferences) : null;
    }
}

public static class SpeechRoutes
{
    public static SpeechRoute ForPreview(CatalogItem model) => RealtimeChatModels.IsOpenAIRealtime(model.Id) || model.Id == "palabraai/tts"
        ? SpeechRoute.WebSocket : model.Id.StartsWith("raya/", StringComparison.Ordinal) ? SpeechRoute.ApiStream : SpeechRoute.ApiSpeech;

    public const int MaxAudioBytes = 25 * 1024 * 1024;
    public const int MaxTextBytes = 10 * 1024 * 1024;
    public static SpeechRoute Resolve(this SpeechRoute route, CatalogItem model) => RealtimeSpeechModels.Provider(model) == "openai"
        ? SpeechRoute.WebSocket : model.Id.StartsWith("raya/", StringComparison.Ordinal) && route is SpeechRoute.Automatic or SpeechRoute.WebSocket
        ? SpeechRoute.ApiStream : route == SpeechRoute.Automatic
        ? model.SupportsRealtimeSpeech() && !model.Id.StartsWith("fishaudio/", StringComparison.Ordinal) ? SpeechRoute.WebSocket : SpeechRoute.ApiSpeech : route;

    public static string Path(this SpeechRoute route) => route switch
    {
        SpeechRoute.ApiSpeech => "api/speech", SpeechRoute.ApiStream => "api/speech/stream",
        SpeechRoute.AudioSpeech => "v1/audio/speech", _ => throw new ArgumentOutOfRangeException(nameof(route))
    };
}

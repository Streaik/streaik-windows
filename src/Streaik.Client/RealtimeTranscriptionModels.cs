using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Streaik.Client;

public static class RealtimeTranscriptionModels
{
    private static readonly Regex OpenAI = new(@"^openai/(?:gpt-live-transcribe|gpt-realtime-whisper)(?:-[0-9]{4}-[0-9]{2}-[0-9]{2})?\z", RegexOptions.CultureInvariant);

    public static bool SupportsRealtime(this CatalogItem model) => Provider(model) is not null;

    internal static bool SupportsChatTurns(CatalogItem model) => Provider(model) is "google" or "openai" or "breadtts";

    internal static bool IsGoogleLive(string model) => model is "google/gemini-3.5-transcribe-live" or GoogleLiveTranscriptionMeter.Model;

    internal static string? Provider(CatalogItem model) => model.Type == "transcription" && model.Tags.Contains("realtime") ? model.Id switch
    {
        var id when IsGoogleLive(id) => "google",
        "mistral/voxtral-mini-transcribe-realtime-2602" or "mistral/voxtral-mini-transcribe-realtime-3"
            or "mistral/voxtral-mini-transcribe-realtime-3-0" => "mistral",
        var id when OpenAI.IsMatch(id) => "openai",
        "fishaudio/transcribe-stream-2" or "fishaudio/transcribe-stream-1" => "fishaudio",
        "breadtts/bread-stt-1" => "breadtts",
        "voicemaker/transcribe" => "voicemaker",
        _ => null
    } : null;
}

internal sealed class RealtimeTranscriptionRequest(CatalogItem model, string provider, string? language)
{
    private const string GoogleSocket = "wss://generativelanguage.googleapis.com/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContentConstrained";
    private const string BreadSocket = "wss://api.breadtts.com/v1/audio/transcriptions/stream";
    private string? Language { get; } = language?.Trim() is { Length: > 0 } value ? value : null;
    internal string Provider => provider;
    internal string VoiceMakerLanguage => Language?.ToLowerInvariant() switch
    {
        null or "auto" => "en",
        "en" or "yo" or "ig" or "ha" or "pcm" => Language.ToLowerInvariant(),
        _ => throw new ClientFailure("VoiceMaker live transcription requires en, yo, ig, ha, or pcm.")
    };
    internal string NativeModel => model.Id[(provider.Length + 1)..];
    internal JsonObject FishConfig() => new()
    {
        ["type"] = "config",
        ["audio"] = new JsonObject { ["format"] = "pcm_s16le", ["sample_rate"] = 16000, ["channels"] = 1 },
        ["results"] = new JsonObject { ["drafts"] = true, ["ignore_timestamps"] = false, ["diarize"] = false, ["tag_audio_events"] = false },
        ["language_hints"] = NativeModel == "transcribe-stream-2" && Language is { } hint ? new JsonArray(hint) : null
    };
    internal GoogleLiveTranscriptionMeter? GooglePricing() => GoogleLiveTranscriptionMeter.Create(model);
    internal string Path => provider == "openai" ? "v1/realtime/client_secrets"
        : $"api/realtime/token/{provider}/{Uri.EscapeDataString(model.Id[(provider.Length + 1)..])}";

    internal JsonObject GoogleSetup() => new()
    {
        ["model"] = $"models/{model.Id["google/".Length..]}",
        ["generationConfig"] = new JsonObject { ["responseModalities"] = new JsonArray("TEXT") },
        ["inputAudioTranscription"] = new JsonObject
        {
            ["languageCodes"] = Language is { } lang ? new JsonArray(lang) : new JsonArray(),
            ["mode"] = "VERBATIM"
        }
    };

    internal JsonObject MistralUpdate() => new()
    {
        ["type"] = "session.update",
        ["session"] = MistralSession()
    };

    private JsonObject MistralSession()
    {
        var session = new JsonObject
        {
            ["audio_format"] = new JsonObject { ["encoding"] = "pcm_s16le", ["sample_rate"] = 16000 },
            ["target_streaming_delay_ms"] = 480
        };
        if (Language?.ToLowerInvariant() is { } lang)
        {
            if (lang.Length != 2 || lang.Any(c => c is < 'a' or > 'z')) throw new ClientFailure("Use a two-letter transcription language code.");
            session["language"] = lang;
        }
        return session;
    }

    internal JsonObject Body()
    {
        if (provider == "breadtts") return new();
        if (provider == "voicemaker") { _ = VoiceMakerLanguage; return new(); }
        if (provider == "openai")
        {
            var transcription = new JsonObject { ["model"] = model.Id };
            if (Language is { } lang)
            {
                if (model.Id.StartsWith("openai/gpt-live-transcribe", StringComparison.Ordinal)) transcription["languages"] = new JsonArray(lang);
                else transcription["language"] = lang;
            }
            return new() { ["session"] = new JsonObject
            {
                ["type"] = "transcription",
                ["audio"] = new JsonObject { ["input"] = new JsonObject
                {
                    ["format"] = new JsonObject { ["type"] = "audio/pcm", ["rate"] = 24000 },
                    ["transcription"] = transcription, ["turn_detection"] = null
                } }
            } };
        }
        var options = provider == "google" ? new JsonObject { ["uses"] = 1, ["bidiGenerateContentSetup"] = GoogleSetup() }
            : new JsonObject { ["ttl_seconds"] = 60 };
        return new() { ["sessionConfig"] = new JsonObject { ["providerOptions"] = new JsonObject { [provider] = options } } };
    }

    internal RealtimeSocketTarget ReadTarget(JsonElement payload, DateTimeOffset now)
    {
        if (provider == "fishaudio") return FishAudioWire.Target(payload, "v1/asr/realtime", NativeModel, now);
        if (provider == "voicemaker") return VoiceMakerWire.Target(payload, "transcribe", $"language={VoiceMakerLanguage}&sample_rate=16000", now);
        var expiry = Field(payload, "expiresAt");
        if (expiry.ValueKind is JsonValueKind.Undefined) expiry = Field(payload, "expires_at");
        if (expiry.ValueKind is not JsonValueKind.Undefined || provider != "openai")
        {
            if (expiry.ValueKind != JsonValueKind.Number || !expiry.TryGetInt64(out var seconds)) throw InvalidCredential();
            if (seconds <= now.ToUnixTimeSeconds()) throw new ClientFailure("The microphone session credential expired. Start again.");
        }
        if (provider == "openai" && ReadString(payload, "value") is { } secret && IsProtocolToken(secret))
            return new(new("wss://api.openai.com/v1/realtime?intent=transcription"), ["realtime", $"openai-insecure-api-key.{secret}"]);

        var url = ReadString(payload, "url");
        var token = ReadString(payload, "token");
        if (provider == "breadtts" && url == BreadSocket && token is { Length: > 3 } && token.StartsWith("rt_", StringComparison.Ordinal)
            && IsProtocolToken(token) && expiry.GetInt64() <= now.ToUnixTimeSeconds() + 65)
        {
            var lang = Language?.ToLowerInvariant();
            if (lang is not (null or "auto" or "en" or "prefer_en")) throw new ClientFailure("BreadTTS live language must be auto, en, or prefer_en.");
            return new(new($"{BreadSocket}?encoding=pcm_s16le&sample_rate=16000&output=json" + (lang is null ? "" : $"&language={lang}")), ["bread-stt", token]);
        }
        if (provider == "google" && url == GoogleSocket && token is { Length: > 0 and <= 4096 }
            && token.All(c => !char.IsWhiteSpace(c) && !char.IsControl(c)))
            return new(new($"{GoogleSocket}?access_token={Uri.EscapeDataString(token)}"), []);
        var mistral = $"wss://api.mistral.ai/v1/audio/transcriptions/realtime?model={Uri.EscapeDataString(model.Id[(provider.Length + 1)..])}";
        if (provider == "mistral" && url == mistral && token is { Length: > 3 } && token.StartsWith("rt_", StringComparison.Ordinal) && IsProtocolToken(token))
            return new(new(mistral), ["realtime", token]);
        throw InvalidCredential();
    }

    internal static bool IsProtocolToken(string token) => token.Length is > 0 and <= 4096
        && token.All(c => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c));

    private static ClientFailure InvalidCredential() => new("The gateway did not return a valid microphone session credential.");

    internal static JsonElement Field(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var result) ? result : default;

    internal static string? ReadString(JsonElement value, string name) =>
        Field(value, name) is { ValueKind: JsonValueKind.String } result ? result.GetString() : null;
}

internal sealed class RealtimeSocketTarget(Uri uri, string[] subprotocols)
{
    internal Uri Uri { get; } = uri;
    internal string[] Subprotocols { get; } = subprotocols;
    internal string? Bearer { get; init; }
}

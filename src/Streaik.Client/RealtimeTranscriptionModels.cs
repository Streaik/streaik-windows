using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Streaik.Client;

public static class RealtimeTranscriptionModels
{
    private static readonly Regex OpenAI = new(@"^openai/(?:gpt-live-transcribe|gpt-realtime-whisper)(?:-[0-9]{4}-[0-9]{2}-[0-9]{2})?\z", RegexOptions.CultureInvariant);
    private static readonly Regex Cartesia = new(@"^cartesia/transcription/realtime/(?:(?:auto|manual)/ink-(?:2|preview)|manual/ink-whisper)\z", RegexOptions.CultureInvariant);
    private static readonly Regex DeepL = new(@"\Adeepl/voice-realtime(?:/translate-to/[a-z]{2,3}(?:-[a-z0-9]{2,8})*)?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool SupportsRealtime(this CatalogItem model) => Provider(model) is not null;

    internal static bool SupportsChatTurns(CatalogItem model) => Provider(model) is "google" or "openai" or "breadtts" or "deepgram" or "deepl"
        || Provider(model) == "cartesia" && model.Id.StartsWith("cartesia/transcription/realtime/auto/", StringComparison.Ordinal);

    internal static bool IsGoogleLive(string model) => model is "google/gemini-3.5-transcribe-live" or GoogleLiveTranscriptionMeter.Model;

    internal static string? Provider(CatalogItem model) => model.Type == "transcription" && model.Tags.Contains("realtime") ? model.Id switch
    {
        var id when IsGoogleLive(id) => "google",
        "mistral/voxtral-mini-transcribe-realtime-2602" or "mistral/voxtral-mini-transcribe-realtime-3"
            or "mistral/voxtral-mini-transcribe-realtime-3-0" => "mistral",
        var id when OpenAI.IsMatch(id) => "openai",
        "fishaudio/transcribe-stream-2" or "fishaudio/transcribe-stream-1" => "fishaudio",
        "breadtts/bread-stt-1" => "breadtts",
        "deepgram/nova-2" or "deepgram/nova-3" => "deepgram",
        var id when id.Length <= 96 && id.StartsWith("deepl/", StringComparison.Ordinal) && DeepL.IsMatch(id) => "deepl",
        "voicemaker/transcribe" => "voicemaker",
        "speechmatics/standard" or "speechmatics/enhanced" or "speechmatics/melia-1" or "speechmatics/oak-1" or "speechmatics/linden-1" => "speechmatics",
        "smallestai/pulse" or "smallestai/pulse-2" => "smallestai",
        var id when Cartesia.IsMatch(id) => "cartesia",
        _ => null
    } : null;
}

internal sealed class RealtimeTranscriptionRequest(CatalogItem model, string provider, string? language, string? region = null, bool chat = false)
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
    internal string? TranslationTarget => provider == "deepl" && NativeModel.StartsWith("voice-realtime/translate-to/", StringComparison.OrdinalIgnoreCase)
        ? NativeModel.Split('/')[^1] : null;
    internal bool IsCartesiaAuto => provider == "cartesia" && NativeModel.StartsWith("transcription/realtime/auto/", StringComparison.Ordinal);
    internal string? Locale => Language?.ToLowerInvariant();
    internal string SpeechmaticsLocale => NativeModel is "melia-1" or "oak-1" ? "multi" : Locale ?? "en";
    private string SpeechmaticsRegion => region switch
    {
        null or "global" => "global", "eu" or "us" or "au" => region,
        _ => throw new ClientFailure("Choose a supported Speechmatics region.")
    };
    internal JsonObject SpeechmaticsSetup()
    {
        if (NativeModel is not ("melia-1" or "oak-1") && !Regex.IsMatch(SpeechmaticsLocale, @"\A[a-z]{2,3}(?:-[a-z0-9]{2,8})*\z", RegexOptions.CultureInvariant))
            throw new ClientFailure("Choose a Speechmatics language.");
        var setup = new JsonObject
        {
            ["message"] = "StartRecognition",
            ["audio_format"] = new JsonObject { ["type"] = "raw", ["encoding"] = "pcm_s16le", ["sample_rate"] = 16000 },
            ["transcription_config"] = new JsonObject { ["model"] = NativeModel, ["language"] = SpeechmaticsLocale, ["enable_partials"] = true }
        };
        if (NativeModel == "linden-1") setup["turn_config"] = new JsonObject { ["turn_detection_mode"] = "vad" };
        return setup;
    }
    internal JsonObject FishConfig() => new()
    {
        ["type"] = "config",
        ["audio"] = new JsonObject { ["format"] = "pcm_s16le", ["sample_rate"] = 16000, ["channels"] = 1 },
        ["results"] = new JsonObject { ["drafts"] = true, ["ignore_timestamps"] = false, ["diarize"] = false, ["tag_audio_events"] = false },
        ["language_hints"] = NativeModel == "transcribe-stream-2" && Language is { } hint ? new JsonArray(hint) : null
    };
    internal GoogleLiveTranscriptionMeter? GooglePricing() => GoogleLiveTranscriptionMeter.Create(model);
    internal string Path => provider == "openai" ? "v1/realtime/client_secrets"
        : $"api/realtime/token/{provider}/{string.Join('/', NativeModel.Split('/').Select(Uri.EscapeDataString))}";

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
        if (provider is "breadtts" or "deepgram" or "deepl") return new();
        if (provider == "voicemaker") { _ = VoiceMakerLanguage; return new(); }
        if (provider == "smallestai" && NativeModel == "pulse-2" && Locale is not (null or "en"))
            throw new ClientFailure("Smallest AI Pulse 2 supports English only.");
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
        var options = provider switch
        {
            "google" => new JsonObject { ["uses"] = 1, ["bidiGenerateContentSetup"] = GoogleSetup() },
            "speechmatics" => new JsonObject { ["ttl"] = 60, ["region"] = SpeechmaticsRegion },
            "cartesia" => new JsonObject { ["expires_in"] = 60 },
            _ => new JsonObject { ["ttl_seconds"] = 60 }
        };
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
        if (provider == "deepgram" && url == $"wss://api.deepgram.com/v1/listen?model={NativeModel}"
            && token is { Length: > 0 and <= 4096 } && token.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.'))
        {
            var query = "&encoding=linear16&sample_rate=16000&channels=1&interim_results=true&punctuate=true";
            if (Language is { } lang) query += $"&language={Uri.EscapeDataString(lang)}";
            if (chat) query += "&endpointing=500";
            return new(new(url + query), ["bearer", token]);
        }
        if (provider == "deepl" && token is { Length: > 0 and <= 4096 } && token.All(c => c is >= '!' and <= '~')
            && Uri.TryCreate(url, UriKind.Absolute, out var address) && address.Scheme == "wss" && address.IsDefaultPort
            && address.IdnHost.EndsWith(".deepl.com", StringComparison.OrdinalIgnoreCase) && address.UserInfo.Length == 0 && address.Fragment.Length == 0
            && !address.Query.TrimStart('?').Split('&').Any(pair => Uri.UnescapeDataString(pair.Split('=', 2)[0]) == "token"))
            return new(new UriBuilder(address) { Query = address.Query.TrimStart('?') + (address.Query.Length == 0 ? "" : "&") + $"token={Uri.EscapeDataString(token)}" }.Uri, []);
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
        if (token is { Length: > 0 and <= 8192 } && token.All(c => c is >= '!' and <= '~'))
        {
            var escaped = Uri.EscapeDataString(token);
            if (provider == "speechmatics" && url == $"wss://{SpeechmaticsRegion}.rt.speechmatics.com/v2{(NativeModel == "linden-1" ? "/agent" : "")}")
                return new(new($"{url}?jwt={escaped}"), []);
            if (provider == "smallestai" && url == $"wss://api.smallest.ai/waves/v1/stt/live?model={NativeModel}"
                && token.StartsWith("wat_", StringComparison.Ordinal) && token.Length > 4
                && token.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.'))
                return new(new($"{url}&api_key={escaped}&language={Uri.EscapeDataString(Locale ?? "en")}&encoding=linear16&sample_rate=16000&word_timestamps=true"), []);
            if (provider == "cartesia")
            {
                var ink = NativeModel.Split('/')[^1];
                var expected = $"wss://api.cartesia.ai/stt/{(IsCartesiaAuto ? "turns/" : "")}websocket?cartesia_version=2026-08-14&model={ink}";
                if (url == expected)
                    return new(new($"{expected}&encoding=pcm_s16le&sample_rate=16000&access_token={escaped}" +
                        (ink == "ink-whisper" && Locale is { } lang ? $"&language={Uri.EscapeDataString(lang)}" : "")), []);
            }
        }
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
    internal string? InputToken { get; init; }
    internal Uri Uri { get; } = uri;
    internal string[] Subprotocols { get; } = subprotocols;
    internal string? Bearer { get; init; }
}

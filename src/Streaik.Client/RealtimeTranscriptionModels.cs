using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Streaik.Client;

public static class RealtimeTranscriptionModels
{
    private static readonly Regex OpenAI = new(@"^openai/(?:gpt-live-transcribe|gpt-realtime-whisper)(?:-[0-9]{4}-[0-9]{2}-[0-9]{2})?\z", RegexOptions.CultureInvariant);
    private static readonly Regex Cartesia = new(@"^cartesia/transcription/realtime/(?:(?:auto|manual)/ink-(?:2|preview)|manual/ink-whisper)\z", RegexOptions.CultureInvariant);
    private static readonly Regex DeepL = new(@"\Adeepl/voice-realtime(?:/translate-to/[a-z]{2,3}(?:-[a-z0-9]{2,8})*)?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Soniox = new(@"\Asoniox/stt-rt-[a-z0-9][a-z0-9._-]*\z", RegexOptions.CultureInvariant);

    public static bool SupportsRealtime(this CatalogItem model) => Provider(model) is not null;

    internal static bool SupportsChatTurns(CatalogItem model, string? language = null) => Provider(model) is "google" or "openai" or "morph" or "breadtts" or "deepgram" or "deepl"
        or "reson8" or "fourhz" or "assemblyai" or "elevenlabs" or "soniox" or "gladia" or "shihab" or "duudlaga" or "voicelab" or "plotweaver"
        || Provider(model) == "meetwave" && MeetWaveSession.Live(model.Id.Split('/').ElementAtOrDefault(2) ?? language)
        || Provider(model) == "vatistech" && model.Id.StartsWith("vatistech/vatis_ro_", StringComparison.Ordinal)
        || Provider(model) == "aircapsai" && model.Id == "aircapsai/aircaps-live-1"
        || Provider(model) == "cartesia" && model.Id.StartsWith("cartesia/transcription/realtime/auto/", StringComparison.Ordinal);

    internal static bool IsGoogleLive(string model) => model is "google/gemini-3.5-transcribe-live" or GoogleLiveTranscriptionMeter.Model;

    internal static string? Provider(CatalogItem model) => model.Type == "transcription" && model.Tags.Contains("realtime")
        ? KnownProvider(model.Id) ?? (model.Id.Split('/', 2) is [var provider, { Length: > 0 }] && provider.Length > 0
            && provider.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-')
            && provider is not ("fourhz" or "kittenml" or "duudlaga" or "voicelab" or "openai" or "google" or "addisai" or "mistral" or "morph" or "fishaudio" or "breadtts" or "giggy"
                or "aquavoice" or "reson8" or "returnzero" or "deepgram" or "assemblyai" or "elevenlabs" or "soniox" or "gladia" or "deepl" or "voicemaker" or "aircapsai" or "sm" or "shihab" or "plotweaver"
            or "speechmatics" or "smallestai" or "cartesia" or "evomlabs" or "zeligate" or "vatistech" or "superagentslabs" or "meetwave") ? provider : null) : null;

    internal static string? KnownProvider(string model) => model switch
    {
        "meetwave/realtime" => "meetwave",
        "duudlaga/duudlaga-stt-1" => "duudlaga",
        "fourhz/fourhz-spectrum" or "fourhz/fourhz-focus" => "fourhz",
        "voicelab/stt" => "voicelab",
        _ when model.Split('/') is ["meetwave", "realtime", var code] && MeetWaveSession.Live(code) => "meetwave",
        _ when Regex.IsMatch(model, @"\Avatistech/vatis_[a-z0-9_]+_realtime\z") => "vatistech",
        _ when model.StartsWith("speechall/", StringComparison.Ordinal) => "speechall",
        var id when IsGoogleLive(id) => "google",
        var id when AddisRealtime.ScribeModel.IsMatch(id) => "addisai",
        "mistral/voxtral-mini-transcribe-realtime-2602" or "mistral/voxtral-mini-transcribe-realtime-3"
            or "mistral/voxtral-mini-transcribe-realtime-3-0" => "mistral",
        var id when OpenAI.IsMatch(id) => "openai",
        "morph/morph-transcribe" or "morph/morph-transcribe-live" => "morph",
        "fishaudio/transcribe-stream-2" or "fishaudio/transcribe-stream-1" => "fishaudio",
        "breadtts/bread-stt-1" => "breadtts",
        GiggyRealtime.Stt => "giggy",
        "deepgram/nova-2" or "deepgram/nova-3" => "deepgram",
        "shihab/shihab-asr-v1" => "shihab",
        "assemblyai/assemblyai-stt-3-7-realtime" or "assemblyai/assemblyai-stt-3-7-realtime-agent" or "assemblyai/universal-3-6-pro" => "assemblyai",
        "elevenlabs/scribe_v2_realtime" or "elevenlabs/scribe_v2_realtime_turbo" or "elevenlabs/scribe_v2_realtime_lite" or "elevenlabs/scribe_v3_live" => "elevenlabs",
        var id when id.Length <= 96 && Soniox.IsMatch(id) => "soniox",
        "gladia/solaria-3" => "gladia",
        var id when id.Length <= 96 && id.StartsWith("deepl/", StringComparison.Ordinal) && DeepL.IsMatch(id) => "deepl",
        "voicemaker/transcribe" => "voicemaker",
        "plotweaver/storm-asr-2.0" => "plotweaver",
        "aquavoice/dictation" => "aquavoice",
        "reson8/rumble-2" or "reson8/resonant-1" => "reson8",
        "aircapsai/aircaps-live-1" or "aircapsai/a5s-streaming-v1" => "aircapsai",
        "speechmatics/standard" or "speechmatics/enhanced" or "speechmatics/melia-1" or "speechmatics/oak-1" or "speechmatics/linden-1" => "speechmatics",
        "smallestai/pulse" or "smallestai/pulse-2" => "smallestai",
        var id when Cartesia.IsMatch(id) => "cartesia",
        _ => null
    };
}

internal sealed class RealtimeTranscriptionRequest(CatalogItem model, string provider, string? language, string? region = null, bool chat = false, JsonObject? native = null)
{
    private string? addisRequestId;
    internal string AddisRequestId => addisRequestId ??= AddisRealtime.RequestId(Text(native?["request_id"]));
    internal string AddisLanguage => model.Id.Split('/')[^1];

    private JsonObject AddisOptions()
    {
        var options = Options();
        options["request_id"] = AddisRequestId;
        return options;
    }
    private const string GoogleSocket = "wss://generativelanguage.googleapis.com/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContentConstrained";
    private const string BreadSocket = "wss://api.breadtts.com/v1/audio/transcriptions/stream";
    private string? Language => (native is null ? language : Text(native["language"]) ?? Text(native["language_code"])
        ?? Text((native["transcription_config"] as JsonObject)?["language"]))?.Trim() is { Length: > 0 } value ? value : null;
    private JsonObject Options()
    {
        var config = native is null ? new JsonObject() : (JsonObject)native.DeepClone();
        foreach (var key in config.Select(pair => pair.Key).ToArray())
            if (key.ToLowerInvariant() is "model" or "type" or "tools" or "tool_choice" or "headers" or "authorization" or "api_key" or "api-key") config.Remove(key);
        return config;
    }
    private static string? Text(JsonNode? value) => value is JsonValue text && text.TryGetValue<string>(out var result) ? result : null;
    internal string Provider => provider;
    internal JsonObject? AquaContext => Options()["context"]?.DeepClone() as JsonObject;
    internal bool Reson8Turns => (Text(native?["mode"]) ?? (chat ? "turns" : "realtime")) == "turns";
    internal bool? RejectBackground => native?["reject_background_speech"]?.GetValue<bool>();
    internal string CommitLanguage => Language ?? language ?? "auto";
    internal bool TicketedBinary => RealtimeTranscriptionModels.KnownProvider(model.Id) is null && RealtimeTranscriptionModels.Provider(model) == provider;
    internal JsonObject GiggySetup() => GiggyLiveTranscript.Setup(TranscriptionLanguage, Options());
    internal JsonObject AirCapsSetup() => AirCapsTranscript.Setup(NativeModel, Language, chat, Options());
    internal JsonObject? PlotWeaverSetup() => PlotWeaverTranscript.Setup(Options());
    internal string VatisCommit => chat ? "turn" : Text(native?["commit"]) ?? "vad";
    internal string MeetWaveLanguage => model.Id.Split('/').ElementAtOrDefault(2) ?? Text(native?["language"]) ?? language ?? "auto";
    internal string MeetWaveTier => Text(native?["tier"]) ?? "text";
    internal bool IsOpenAIWire => provider is "openai" or "morph";
    private JsonObject? MorphInput => (native?["audio"] as JsonObject)?["input"] as JsonObject;
    internal bool ManualCommit => provider != "morph" || MorphInput?["turn_detection"] is null;
    internal int SampleRate => provider switch
    {
        "openai" => 24000,
        "morph" when (MorphInput?["format"] as JsonObject)?["rate"] is null => 24000,
        "morph" when (MorphInput?["format"] as JsonObject)?["rate"] is JsonValue value
            && value.TryGetValue<int>(out var rate) && rate is 16000 or 24000 => rate,
        "morph" => throw new ClientFailure("Morph requires 16 or 24 kHz PCM audio."),
        _ => 16000
    };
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
    private string? TranscriptionLanguage => Locale is "auto" ? null : Locale;

    internal JsonObject SonioxSetup()
    {
        var setup = Options();
        setup["model"] = NativeModel;
        setup["audio_format"] = "pcm_s16le";
        setup["sample_rate"] = 16000;
        setup["num_channels"] = 1;
        setup["enable_endpoint_detection"] = true;
        if (TranscriptionLanguage is { } lang && !setup.ContainsKey("language_hints")) setup["language_hints"] = new JsonArray(lang);
        return setup;
    }

    private JsonObject GladiaOptions()
    {
        var messages = new JsonObject { ["receive_partial_transcripts"] = true, ["receive_final_transcripts"] = true,
            ["receive_lifecycle_events"] = true };
        var options = Options();
        options["encoding"] = "wav/pcm";
        options["bit_depth"] = 16;
        options["sample_rate"] = 16000;
        options["channels"] = 1;
        options["messages_config"] = messages;
        if (chat) { options["end_of_turn"] = true; options["finals"] = "end_of_turn"; }
        if (TranscriptionLanguage is { } lang)
        {
            var config = options["language_config"] as JsonObject ?? new();
            config["languages"] ??= new JsonArray(lang);
            if (config.Parent is null) options["language_config"] = config;
        }
        return options;
    }
    internal string SpeechmaticsLocale => NativeModel is "melia-1" or "oak-1" ? "multi" : Locale ?? "en";
    private string SpeechmaticsRegion => (native is null ? region : Text(native["region"])) switch
    {
        null or "global" => "global", "eu" or "us" or "au" => (native is null ? region : Text(native["region"]))!,
        _ => throw new ClientFailure("Choose a supported Speechmatics region.")
    };
    internal JsonObject SpeechmaticsSetup()
    {
        if (NativeModel is not ("melia-1" or "oak-1") && !Regex.IsMatch(SpeechmaticsLocale, @"\A[a-z]{2,3}(?:-[a-z0-9]{2,8})*\z", RegexOptions.CultureInvariant))
            throw new ClientFailure("Choose a Speechmatics language.");
        var setup = Options();
        setup.Remove("region");
        setup["message"] = "StartRecognition";
        setup["audio_format"] = new JsonObject { ["type"] = "raw", ["encoding"] = "pcm_s16le", ["sample_rate"] = 16000 };
        var config = setup["transcription_config"] as JsonObject ?? new();
        config["model"] = NativeModel;
        config["language"] = SpeechmaticsLocale;
        config["enable_partials"] = true;
        if (config.Parent is null) setup["transcription_config"] = config;
        if (NativeModel == "linden-1") setup["turn_config"] = new JsonObject { ["turn_detection_mode"] = "vad" };
        return setup;
    }
    internal JsonObject FishConfig()
    {
        var setup = Options();
        setup["type"] = "config";
        setup["audio"] = new JsonObject { ["format"] = "pcm_s16le", ["sample_rate"] = 16000, ["channels"] = 1 };
        setup["results"] ??= new JsonObject { ["drafts"] = true, ["ignore_timestamps"] = false, ["diarize"] = false, ["tag_audio_events"] = false };
        if (!setup.ContainsKey("language_hints")) setup["language_hints"] = NativeModel == "transcribe-stream-2" && Language is { } hint ? new JsonArray(hint) : null;
        return setup;
    }
    internal GoogleLiveTranscriptionMeter? GooglePricing() => GoogleLiveTranscriptionMeter.Create(model);
    internal string Path => IsOpenAIWire ? "v1/realtime/client_secrets"
        : $"api/realtime/token/{provider}/{string.Join('/', NativeModel.Split('/').Select(Uri.EscapeDataString))}";

    internal JsonObject GoogleSetup()
    {
        var setup = Options();
        setup["model"] = $"models/{model.Id["google/".Length..]}";
        setup["generationConfig"] = new JsonObject { ["responseModalities"] = new JsonArray("TEXT") };
        var transcription = setup["inputAudioTranscription"] as JsonObject ?? new();
        transcription["languageCodes"] ??= Language is { } lang ? new JsonArray(lang) : new JsonArray();
        transcription["mode"] ??= "VERBATIM";
        if (transcription.Parent is null) setup["inputAudioTranscription"] = transcription;
        return setup;
    }

    internal JsonObject MistralUpdate() => new()
    {
        ["type"] = "session.update",
        ["session"] = MistralSession()
    };

    private JsonObject MistralSession()
    {
        var session = Options();
        session["audio_format"] = new JsonObject { ["encoding"] = "pcm_s16le", ["sample_rate"] = 16000 };
        session["target_streaming_delay_ms"] = 480;
        if (Language?.ToLowerInvariant() is { } lang)
        {
            if (lang.Length != 2 || lang.Any(c => c is < 'a' or > 'z')) throw new ClientFailure("Use a two-letter transcription language code.");
            session["language"] = lang;
        }
        return session;
    }

    internal JsonObject Body()
    {
        if (provider == "aquavoice") return Text(native?["Aqua-User"]) is { } member
            ? new() { ["sessionConfig"] = new JsonObject { ["providerOptions"] = new JsonObject
                { [provider] = new JsonObject { ["Aqua-User"] = member } } } } : new();
        if (provider == "reson8") return new();
        if (provider == "speechall") return new() { ["sessionConfig"] = new JsonObject { ["providerOptions"] = new JsonObject
            { ["speechall"] = new JsonObject { ["language"] = Language ?? "en" } } } };
        if (TicketedBinary)
        {
            var config = new JsonObject { ["providerOptions"] = new JsonObject { [provider] = Options() } };
            if (Language is { } hint && hint != "auto") config["inputAudioTranscription"] = new JsonObject { ["language"] = hint };
            return new() { ["sessionConfig"] = config };
        }
        if (provider is "fourhz" or "duudlaga" or "voicelab" or "breadtts" or "deepgram" or "deepl" or "shihab" or "vatistech" or "meetwave") return new();
        if (provider == "voicemaker") { _ = VoiceMakerLanguage; return new(); }
        if (provider == "smallestai" && NativeModel == "pulse-2" && Locale is not (null or "en"))
            throw new ClientFailure("Smallest AI Pulse 2 supports English only.");
        if (IsOpenAIWire)
        {
            var session = Options();
            var audio = session["audio"] as JsonObject ?? new();
            var input = audio["input"] as JsonObject ?? new();
            var transcription = input["transcription"] as JsonObject ?? new();
            transcription["model"] = model.Id;
            if (provider == "morph")
            {
                if (!transcription.ContainsKey("language") && !transcription.ContainsKey("languages") && language?.Trim() is { Length: > 0 } hint)
                    transcription["language"] = hint;
                var format = input["format"] as JsonObject ?? new();
                format["type"] = "audio/pcm";
                format["rate"] = SampleRate;
                if (format.Parent is null) input["format"] = format;
                if (ManualCommit) input["turn_detection"] = null;
            }
            else
            {
                if (Language is { } lang)
                {
                    if (model.Id.StartsWith("openai/gpt-live-transcribe", StringComparison.Ordinal)) transcription["languages"] = new JsonArray(lang);
                    else transcription["language"] = lang;
                }
                input["format"] = new JsonObject { ["type"] = "audio/pcm", ["rate"] = 24000 };
                input["turn_detection"] = null;
            }
            if (transcription.Parent is null) input["transcription"] = transcription;
            if (input.Parent is null) audio["input"] = input;
            if (audio.Parent is null) session["audio"] = audio;
            session["type"] = "transcription";
            session.Remove("model");
            var result = new JsonObject { ["session"] = session };
            if (provider == "morph") result["expires_after"] = new JsonObject { ["anchor"] = "created_at", ["seconds"] = 60 };
            return result;
        }
        var options = provider switch
        {
            "addisai" => AddisOptions(),
            "google" => new JsonObject { ["uses"] = 1, ["bidiGenerateContentSetup"] = GoogleSetup() },
            "speechmatics" => new JsonObject { ["ttl"] = 60, ["region"] = SpeechmaticsRegion },
            "cartesia" or "aircapsai" => new JsonObject { ["expires_in"] = 60 },
            "assemblyai" or "soniox" => new JsonObject { ["expires_in_seconds"] = 60 },
            "elevenlabs" => new JsonObject(),
            "gladia" => GladiaOptions(),
            _ => new JsonObject { ["ttl_seconds"] = 60 }
        };
        return new() { ["sessionConfig"] = new JsonObject { ["providerOptions"] = new JsonObject { [provider] = options } } };
    }

    internal RealtimeSocketTarget ReadTarget(JsonElement payload, DateTimeOffset now)
    {
        if (provider == "addisai") return AddisRealtime.Target(payload, AddisRealtime.ScribeSocket, now);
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
        if (provider == "morph" && Field(payload, "expires_at") is { ValueKind: JsonValueKind.Number } morphExpiration
            && morphExpiration.TryGetInt64(out var morphExpiry) && morphExpiry > now.ToUnixTimeSeconds()
            && ReadString(payload, "value") is { Length: 35 } ephemeral && ephemeral.StartsWith("ek_", StringComparison.Ordinal)
            && ephemeral[3..].All(Uri.IsHexDigit))
            return new(new($"wss://api.morphllm.com/v1/realtime?intent=transcription&model={NativeModel}"), ["realtime", $"openai-insecure-api-key.{ephemeral}"]);

        var url = ReadString(payload, "url");
        var token = ReadString(payload, "token");
        if (provider == "aquavoice")
        {
            if (model.Id != "aquavoice/dictation" || url != "wss://api.aquavoice.com/v1/dictations/ws" || token is null ||
                !Regex.IsMatch(token, @"\Aaqcs_[a-zA-Z0-9._-]{1,8192}\z") || expiry.GetInt64() > now.ToUnixTimeSeconds() + 65)
                throw InvalidCredential();
            var partials = native?["partials"]?.GetValue<bool>() != false ? "true" : "false";
            var target = url + "?input_format=pcm_16000&partials=" + partials;
            if ((Language ?? language) is { Length: > 0 } lang) target += "&language=" + Uri.EscapeDataString(lang);
            return new(new Uri(target), ["aqua", token]);
        }
        if (provider == "reson8")
        {
            if (RealtimeTranscriptionModels.KnownProvider(model.Id) != provider || url != "wss://api.reson8.dev/v1/speech-to-text/realtime"
                || token is null || !Regex.IsMatch(token, @"\A[A-Za-z0-9._-]{1,8192}\z") || expiry.GetInt64() > now.ToUnixTimeSeconds() + 605)
                throw InvalidCredential();
            return new(Reson8Transcript.Target(NativeModel, Reson8Turns, Language ?? language, Options()), ["bearer", token]);
        }
        if (provider == "plotweaver")
        {
            if (model.Id != "plotweaver/storm-asr-2.0" || url != "wss://api.plotweaver.app/v1/transcriptions/stream"
                || token is null || !Regex.IsMatch(token, @"\Apw_tmp_[A-Za-z0-9._-]{1,4096}\z")
                || expiry.GetInt64() > now.ToUnixTimeSeconds() + 65) throw InvalidCredential();
            var query = $"?api_key={Uri.EscapeDataString(token)}&encoding=pcm_s16le&sample_rate={SampleRate}";
            if ((Language ?? language) is { Length: > 0 } hint && hint != "auto") query += "&language=" + Uri.EscapeDataString(hint);
            if (native?["endpoint_ms"] is { } pause)
            {
                if (pause is not JsonValue value || !value.TryGetValue<int>(out var ms) || ms is < 200 or > 5000)
                    throw new ClientFailure("Invalid PlotWeaver pause.");
                query += $"&endpoint_ms={ms}";
            }
            return new(new Uri(url + query), []);
        }
        if (provider == "fourhz")
        {
            if (url != $"wss://api.fourhz.ai/v1/asr/realtime?speech_model={NativeModel}" || token is not { Length: > 0 and <= 8192 }
                || token.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))) throw InvalidCredential();
            var focus = NativeModel == "fourhz-focus";
            if (focus && string.IsNullOrWhiteSpace(Text(native?["fourhz_enrollment_id"]))) throw new ClientFailure("Focus requires an enrollment ID.");
            string[] fields = focus ? ["fourhz_enrollment_id", "speaker_vad"] : ["language_code", "cleanup_level", "translate_mode",
                "target_language", "cleanup_text_emotion", "keyterms_prompt", "hotword_pool_id"];
            foreach (var name in fields)
            {
                if (name == "target_language" && native?["translate_mode"]?.GetValue<bool>() != true) continue;
                var value = native?[name] switch
                {
                    JsonArray list => string.Join(',', list.Select(Text)),
                    JsonValue flag when flag.TryGetValue<bool>(out var enabled) => enabled ? "true" : "false",
                    var item => Text(item) ?? (name == "language_code" && Language != "auto" ? Language : null)
                };
                if (!string.IsNullOrWhiteSpace(value)) url += "&" + name + "=" + Uri.EscapeDataString(value);
            }
            return new(new Uri(url + "&token=" + Uri.EscapeDataString(token)), []);
        }
        if (provider == "duudlaga")
        {
            if (url != "wss://api.duudlaga.dev/v1/stt/stream" || token == null || !Regex.IsMatch(token, @"\Adst_[A-Za-z0-9._-]{1,4092}\z")) throw InvalidCredential();
            var languages = native?["languages"] is JsonArray list ? string.Join(',', list.Select(Text)) : Text(native?["languages"]) ?? Language;
            if (!string.IsNullOrWhiteSpace(languages) && languages != "auto") url += "?languages=" + Uri.EscapeDataString(languages);
            return new(new Uri(url), ["duudlaga-bearer", token]);
        }
        if (provider == "voicelab") return new(VoiceLabSocket.Target(payload, "stt/stream", now), []);
        if (provider == "meetwave")
        {
            if (url != "wss://stream.meetwave.io/v1/stream" || token == null || !Regex.IsMatch(token, @"\Amwst_[A-Za-z0-9._~-]{1,4091}\z"))
                throw InvalidCredential();
            return new(new Uri(url + "?token=" + Uri.EscapeDataString(token)), []);
        }
        if (provider == "vatistech") return VatisTranscript.Target(NativeModel, VatisCommit, Options(), url, token);
        if (provider == "shihab")
        {
            if (model.Id != "shihab/shihab-asr-v1" || url != "wss://api.shihab.co.uk/v1/listen/stream"
                || expiry.GetInt64() > now.ToUnixTimeSeconds() + 65 || token is not { Length: > 4 and <= 4096 }
                || !token.StartsWith("sht_", StringComparison.Ordinal) || !token.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.'))
                throw InvalidCredential();
            var endpointing = chat ? 500 : 800;
            if (native?["endpointing"] is { } timeout && (timeout is not JsonValue ms || !ms.TryGetValue(out endpointing) || endpointing is < 300 or > 3000))
                throw new ClientFailure("Endpointing must be 300–3000 ms.");
            var query = "?model=shihab-asr-v1&encoding=linear16&sample_rate=16000&channels=1&interim_results=true"
                + $"&language={Uri.EscapeDataString(Language is null or "auto" ? "ar" : Language)}&endpointing={endpointing}";
            if (chat || native?["vad_events"]?.ToJsonString() == "true") query += "&vad_events=true";
            if (native?["numerals"]?.ToJsonString() == "true") query += "&numerals=true";
            if (native?["tag"] is { } tags)
            {
                var values = tags is JsonArray array ? array.ToArray() : [tags];
                if (values.Length > 5 || values.Any(v => Text(v) is null)) throw new ClientFailure("Expected up to five tags.");
                foreach (var tag in values) query += "&tag=" + Uri.EscapeDataString(Text(tag)!);
            }
            return new(new(url + query), ["token", token]);
        }
        if (provider == "speechall")
        {
            var expected = "wss://api.speechall.com/v1/transcribe?model=" + Uri.EscapeDataString(NativeModel)
                + "&language=" + Uri.EscapeDataString(Language ?? "en") + "&output_format=json";
            if (url != expected || token is not { Length: > 0 and <= 4096 } || !IsProtocolToken(token)
                || expiry.GetInt64() > now.ToUnixTimeSeconds() + 65) throw InvalidCredential();
            return new(new(expected), ["speechall.streaming.v1", "sa-stream." + token]);
        }
        if (TicketedBinary)
        {
            if (token is not { Length: > 0 and <= 4096 } || token.Any(char.IsWhiteSpace) || expiry.GetInt64() > now.ToUnixTimeSeconds() + 65
                || !Uri.TryCreate(url, UriKind.Absolute, out var target) || target.Scheme != "wss" || !target.IsDefaultPort
                || target.Host.Length == 0 || target.UserInfo.Length != 0 || target.Fragment.Length != 0 || target.Query.Length != 0
                || target.AbsolutePath != "/v1/audio/realtime") throw InvalidCredential();
            return new(new UriBuilder(target) { Query = "ticket=" + Uri.EscapeDataString(token) }.Uri, []);
        }
        if (provider == "giggy" && url == GiggyRealtime.SttSocket && GiggyRealtime.ValidToken(token, expiry.GetInt64(), now))
            return GiggyRealtime.Target(url, token!);
        if (provider == "aircapsai")
        {
            if (url != "wss://api.aircaps.com/v1/realtime" || token is null || !Regex.IsMatch(token, @"\Aaircaps_rt_[A-Za-z0-9_-]{1,1024}\z")
                || expiry.GetInt64() > now.ToUnixTimeSeconds() + 65) throw InvalidCredential();
            return new(new Uri(url + "?token=" + Uri.EscapeDataString(token)), []);
        }
        if (provider == "gladia" && url is { Length: > 0 and <= 8192 } && expiry.GetInt64() <= now.ToUnixTimeSeconds() + 65
            && Uri.TryCreate(url, UriKind.Absolute, out var gladia) && gladia.Scheme == "wss" && gladia.IsDefaultPort
            && gladia.IdnHost is "eu.api.gladia.io" or "us.api.gladia.io" && gladia.UserInfo.Length == 0 && !url.Contains('#'))
        {
            var signed = gladia.Query.TrimStart('?').Split('&').Select(pair => pair.Split('=', 2))
                .Where(pair => Uri.UnescapeDataString(pair[0]) == "token").ToArray();
            if (signed is [[_, var credential]] && !string.IsNullOrWhiteSpace(Uri.UnescapeDataString(credential.Replace('+', ' '))))
                return new(gladia, []);
        }
        if (provider == "soniox" && url == "wss://stt-rt.soniox.com/transcribe-websocket"
            && token is { Length: > 9 } && token.StartsWith("snx_temp_", StringComparison.Ordinal) && IsProtocolToken(token)
            && expiry.GetInt64() <= now.ToUnixTimeSeconds() + 65) return new(new(url), []) { Bearer = token };
        if (token is { Length: > 0 and <= 4096 } && token.All(c => c is >= '!' and <= '~'))
        {
            var encoded = Uri.EscapeDataString(token);
            if (provider == "assemblyai" && (url == $"wss://streaming.assemblyai.com/v3/ws?sample_rate=16000&speech_model={NativeModel}"
                || url == $"wss://streaming.eu.assemblyai.com/v3/ws?sample_rate=16000&speech_model={NativeModel}")
                && expiry.GetInt64() <= now.ToUnixTimeSeconds() + 65)
            {
                var codes = native?["language_codes"] as JsonArray ?? (TranscriptionLanguage is { } languageCode ? new JsonArray(languageCode) : null);
                var steering = NativeModel == "universal-3-6-pro" && codes is { Count: > 0 }
                    ? $"&language_codes={Uri.EscapeDataString(codes.ToJsonString())}" : "";
                return new(new($"{url}&encoding=pcm_s16le&language_detection=true{steering}&token={encoded}"), []);
            }
            if (provider == "elevenlabs" && url == $"wss://api.elevenlabs.io/v1/speech-to-text/realtime?model_id={NativeModel}"
                && expiry.GetInt64() <= now.ToUnixTimeSeconds() + 905)
            {
                var hint = TranscriptionLanguage is { } languageCode ? $"&language_code={Uri.EscapeDataString(languageCode)}" : "";
                return new(new($"{url}&audio_format=pcm_16000&commit_strategy={(chat ? "vad" : "manual")}{hint}&token={encoded}"), []);
            }
        }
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

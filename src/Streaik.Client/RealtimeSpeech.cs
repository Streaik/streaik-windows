using System.Globalization;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Streaik.Client.RealtimeTranscriptionRequest;

namespace Streaik.Client;

public static class RealtimeSpeechModels
{
    private static readonly Regex CartesiaModel = new(@"^cartesia/tts/sonic-3\.6/[A-Za-z0-9_-]+\z", RegexOptions.CultureInvariant);
    private static readonly Regex SmallestModel = new(@"^smallestai/lightning_v3\.1(?:_pro)?(?:/[A-Za-z0-9_.-]{1,256})?\z", RegexOptions.CultureInvariant);
    private static readonly Regex HasabModel = new(@"\Ahasabai/tts(?:/[A-Za-z0-9_-]+(?:/[A-Za-z0-9_-]+)?)?\z", RegexOptions.CultureInvariant);
    internal static readonly Regex ReadAloudModel = new(@"\Areadaloudai/(live|studio)(?:/([A-Za-z0-9_-]{1,128}))?\z", RegexOptions.CultureInvariant);

    public static bool SupportsRealtimeSpeech(this CatalogItem model) => Provider(model) is not null;

    internal static string? Provider(CatalogItem model) => model.Type == "speech" && model.Tags.Contains("realtime") ? model.Id switch
    {
        var id when RealtimeChatModels.IsOpenAIRealtime(id) => "openai",
        var id when id == GiggyRealtime.Speech || GiggyRealtime.Voice(id) is not null => "giggy",
        "palabraai/tts" => "palabraai",
        "deepgram/aura-2-asteria-en" => "deepgram",
        "mistral/voxtral-mini-tts-3-0" => "mistral",
        var id when CartesiaModel.IsMatch(id) => "cartesia",
        var id when SmallestModel.IsMatch(id) => "smallestai",
        var id when ReadAloudModel.IsMatch(id) => "readaloudai",
        var id when AddisRealtime.VoiceModel.IsMatch(id) => "addisai",
        var id when HasabModel.IsMatch(id) => "hasabai",
        var id when Regex.IsMatch(id, @"\Avoicelab/lison(?:-v[12])?(?:/[\w-]+/[\w-]+)?\z") => "voicelab",
        "voicemaker/tts" => "voicemaker",
        "evomlabs/loly-3.5" => "evomlabs",
        "zeligate/zeli-turbo" => "zeligate",
        "fishaudio/s3-pro" or "fishaudio/s3-pro-free" or "fishaudio/s2.1-pro" or "fishaudio/s2-pro" or "fishaudio/drama-3" => "fishaudio",
        _ => null
    } : null;
}

internal sealed partial class RealtimeSpeechRequest
{
    private const int FrameLimit = 2 * 1024 * 1024;
    private const string DeepgramSocket = "wss://api.deepgram.com/v1/speak?model=aura-2-asteria-en";
    private const string MistralSocket = "wss://api.mistral.ai/v1/audio/speech/realtime?model=voxtral-mini-tts-3-0";
    private const string CartesiaSocket = "wss://api.cartesia.ai/tts/websocket?cartesia_version=2026-08-14";
    private const string SmallestSocket = "wss://api.smallest.ai/waves/v1/tts/live";
    private const string HasabSocket = "wss://api.hasab.ai/ws/stream";
    private readonly string _text;
    private readonly SpeechOptions _options;
    private readonly bool? _optOut;
    private readonly string _voice;
    private readonly string _context = Guid.NewGuid().ToString();
    private readonly int _rate = 24000;
    private readonly JsonObject? _fishConfig;
    private readonly OpenAIRealtimeSpeech? _openAI;
    private readonly JsonObject? _readAloudInput;
    private readonly string? _voiceMakerQuery;
    private readonly JsonObject? _smallestConfig;
    private readonly JsonObject? _palabraInit;
    private readonly JsonObject? _hasabOptions;
    private readonly JsonObject? _voiceLabInput;
    private readonly JsonObject? _giggyInput;
    private readonly string? _giggyQuery;

    internal string Provider { get; }
    internal string Path { get; }
    internal JsonObject Credential => _openAI?.Credential() ?? (Provider switch
    {
        "smallestai" => TokenOptions(new() { ["ttl_seconds"] = 60 }),
        "addisai" => TokenOptions((JsonObject)_addisOptions!.DeepClone()),
        "hasabai" => TokenOptions((JsonObject)_hasabOptions!.DeepClone()),
        "giggy" => TokenOptions(new() { ["voice_id"] = _voice }),
        "evomlabs" => TokenOptions(EvomTokenOptions()),
        "zeligate" => TokenOptions(new() { ["voice_id"] = _voice }),
        "palabraai" => TokenOptions(new() { ["connection_type"] = "ws", ["expires_in_seconds"] = 90, ["single_use"] = true }),
        _ => new()
    });

    internal RealtimeSpeechRequest(CatalogItem model, string text, SpeechSettings settings)
    {
        Provider = RealtimeSpeechModels.Provider(model)
            ?? throw new ClientFailure("This model does not support WebSocket speech. Choose an HTTP speech route or a compatible model.");
        if (GoogleSpeechTranscript.Parse(text) is not null)
            throw new ClientFailure("Choose a Google speech model and a Gateway route for this transcript.");
        if (string.IsNullOrWhiteSpace(text) || text.Length > 100_000)
            throw new ClientFailure("Enter between 1 and 100,000 characters for WebSocket speech.");
        _text = text;
        Path = Provider == "openai" ? "v1/realtime/client_secrets" : "api/realtime/token/" + string.Join('/', model.Id.Split('/').Select(Uri.EscapeDataString));
        _options = Provider == "openai" ? settings.Vercel : settings.ForProvider(Provider);
        if (Provider == "addisai")
        {
            if (_options.OutputFormat is not (null or "mp3") || _options.Instructions is not null || _options.Speed is not null || text.EnumerateRunes().Count() > 5000)
                throw Unsupported("These Addis Voices 2 settings");
            var native = settings.Providers.GetValueOrDefault(Provider);
            if (native?.Any(option => option.Key is not ("voice_id" or "client_request_id" or "max_text_characters" or "max_audio_seconds")) == true)
                throw Unsupported("These native Addis Voices 2 settings");
            _voice = ProviderText(native, "voice_id") ?? _options.Voice ?? "";
            _addisId = AddisRealtime.RequestId(ProviderText(native, "client_request_id"));
            _addisOptions = new() { ["audio_format"] = "mp3" };
            if (_voice.Length > 0) _addisOptions["voice_id"] = _voice;
            foreach (var name in new[] { "max_text_characters", "max_audio_seconds" })
                if (native?[name] is { } value) _addisOptions[name] = value.DeepClone();
            return;
        }
        if (Provider == "openai")
        {
            // The Realtime wire format is fixed PCM; HTTP format and language preferences do not apply.
            _voice = RealtimeChatModels.OpenAIRealtimeIdentity(model.Id)?.Voice ?? _options.Voice ?? "marin";
            if (_options.Speed is < .25 or > 1.5) throw Unsupported("The selected speed");
            _openAI = new(model.Id, text, _voice, _options.Speed ?? 1, _options.Instructions);
            return;
        }
        if (_options.OutputFormat is not (null or "wav")) throw Unsupported("The selected output format");
        if (_options.Instructions is not null) throw Unsupported("Instructions");

        var providerOptions = settings.Providers.GetValueOrDefault(Provider);
        if (Provider == "giggy")
        {
            if (text.EnumerateRunes().Count() > 8000 || _options.Speed is < .25 or > 4 || _options.StreamFormat is not null ||
                providerOptions?.Any(field => field.Value is not null && field.Key is not ("voice_id" or "output_format" or "language_code" or "inactivity_timeout"
                    or "voice_settings" or "pronunciation_rules" or "pronunciation_dictionary_locators")) == true) throw Unsupported("These Giggy speech settings");
            _voice = GiggyRealtime.Voice(model.Id) ?? GiggyRealtime.Uuid(ProviderText(providerOptions, "voice_id") ?? _options.Voice)
                ?? throw Unsupported("The selected Giggy voice UUID");
            var format = ProviderText(providerOptions, "output_format") ?? "pcm_24000";
            _rate = format switch { "pcm_8000" => 8000, "pcm_16000" => 16000, "pcm_24000" => 24000, _ => throw Unsupported("The selected PCM format") };
            _giggyQuery = "?output_format=" + format;
            if ((ProviderText(providerOptions, "language_code") ?? _options.Language) is { } language)
            {
                if (!Regex.IsMatch(language, @"\A[a-z]{2,3}(?:-[a-z0-9]{2,8})?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) throw Unsupported("Language");
                _giggyQuery += "&language_code=" + Uri.EscapeDataString(language);
            }
            if (providerOptions?["inactivity_timeout"] is { } inactivity)
            {
                if (inactivity is not JsonValue json || !json.TryGetValue<int>(out var seconds) || seconds is < 1 or > 180) throw Unsupported("Inactivity timeout");
                _giggyQuery += FormattableString.Invariant($"&inactivity_timeout={seconds}");
            }
            _giggyInput = new() { ["text"] = text };
            var voiceSettings = providerOptions?["voice_settings"]?.DeepClone();
            if (voiceSettings is not (null or JsonObject)) throw Unsupported("Voice settings");
            if (_options.Speed is { } speed)
            {
                voiceSettings ??= new JsonObject();
                voiceSettings["speed"] ??= speed;
            }
            if (voiceSettings is not null) _giggyInput["voice_settings"] = voiceSettings;
            foreach (var name in new[] { "pronunciation_rules", "pronunciation_dictionary_locators" })
                if (providerOptions?[name] is { } value) _giggyInput[name] = value.DeepClone();
            if (JsonSerializer.SerializeToUtf8Bytes(_giggyInput).Length > 64 * 1024) throw Unsupported("The speech request size");
            return;
        }
        if (Provider == "readaloudai")
        {
            var identity = RealtimeSpeechModels.ReadAloudModel.Match(model.Id);
            var live = identity.Groups[1].Value == "live";
            if (text.EnumerateRunes().Count() > 5000) throw Unsupported("Text over 5,000 characters");
            if (_options.Language is not null || _options.StreamFormat is not null || _options.Speed is < .25 or > 4
                || providerOptions?.Any(field => field.Value is not null && field.Key is not ("format" or "first_chunk_split")) == true)
                throw Unsupported("The selected ReadAloud speech settings");
            _voice = identity.Groups[2].Success ? identity.Groups[2].Value : _options.Voice ?? "default";
            if (!Regex.IsMatch(_voice, @"\A[A-Za-z0-9_-]{1,128}\z", RegexOptions.CultureInvariant) || _voice.StartsWith("clone-", StringComparison.Ordinal))
                throw Unsupported("The selected ReadAloud voice");
            var format = !live || providerOptions?["format"] is null ? "pcm_24000" : ProviderText(providerOptions, "format");
            if (format != "pcm_24000" && !(live && format == "pcm_8000")) throw Unsupported("The selected PCM format");
            _rate = format == "pcm_8000" ? 8000 : 24000;
            _readAloudInput = new() { ["type"] = "synthesize", ["text"] = text,
                ["voice"] = _voice == "readaloud-default" ? "default" : _voice, ["speed"] = _options.Speed ?? 1 };
            if (live) _readAloudInput["format"] = format;
            if (live && providerOptions?["first_chunk_split"] is { } split)
            {
                if (split is not JsonValue json || !json.TryGetValue<bool>(out var enabled)) throw Unsupported("First chunk split");
                _readAloudInput["first_chunk_split"] = enabled;
            }
            return;
        }
        if (Provider == "voicelab")
        {
            var parts = model.Id.Split('/');
            var language = parts.ElementAtOrDefault(2) ?? ProviderText(providerOptions, "language") ?? _options.Language;
            _voice = parts.ElementAtOrDefault(3) ?? ProviderText(providerOptions, "voice_id") ?? _options.Voice ?? "";
            if (string.IsNullOrWhiteSpace(language) || string.IsNullOrWhiteSpace(_voice) || _options.Speed is < 0.5 or > 2
                || parts[1] == "lison-v2" && _options.Speed is not (null or 1)
                || providerOptions?.Any(p => p.Key is not ("voice_id" or "language")) == true) throw Unsupported("VoiceLab speech settings");
            _voiceLabInput = new() { ["text"] = text, ["language"] = language, ["voice_id"] = _voice, ["model_id"] = parts[1], ["speed"] = _options.Speed ?? 1 };
            return;
        }
        if (Provider == "hasabai")
        {
            if (text.EnumerateRunes().Count() > 5000) throw Unsupported("Text over 5,000 characters");
            if (_options.Speed is not null || _options.StreamFormat is not null
                || providerOptions?.Any(option => option.Key is not ("language" or "speaker_name" or "sample_rate")) == true)
                throw Unsupported("The selected Hasab speech settings");
            var parts = model.Id.Split('/');
            var language = parts.ElementAtOrDefault(2) ?? ProviderText(providerOptions, "language") ?? _options.Language;
            _voice = parts.ElementAtOrDefault(3) ?? ProviderText(providerOptions, "speaker_name") ?? _options.Voice ?? "";
            if (string.IsNullOrWhiteSpace(language) || string.IsNullOrWhiteSpace(_voice)) throw Unsupported("Speech without a Hasab language and speaker");
            _hasabOptions = new() { ["text"] = text, ["language"] = language, ["speaker_name"] = _voice };
            if (providerOptions?["sample_rate"] is { } sample)
            {
                if (sample is not JsonValue json || !TryProviderNumber(json, out var hz) || !double.IsFinite(hz)
                    || hz != Math.Truncate(hz) || hz < int.MinValue || hz > int.MaxValue) throw Unsupported("The selected sample rate");
                _hasabOptions["sample_rate"] = (int)hz;
            }
            return;
        }
        if (Provider == "palabraai")
        {
            var nativeVoice = providerOptions?["voice_options"] as JsonObject;
            _voice = ProviderText(nativeVoice, "voice_id") ?? _options.Voice ?? "default_low";
            _palabraInit = PalabraInit(providerOptions, nativeVoice);
            return;
        }
        if (Provider == "evomlabs")
        {
            _voice = ProviderText(providerOptions, "voice_id") ?? _options.Voice ?? "";
            _evomStart = ConfigureEvom(providerOptions);
            return;
        }
        if (Provider == "zeligate")
        {
            _voice = ProviderText(providerOptions, "voice_id") ?? _options.Voice ?? "zeli-voice-1";
            _zeliOpening = ConfigureZeligate(settings.Extensions(Provider));
            return;
        }
        if (Provider == "mistral")
        {
            if (_options.Speed is not null || _options.Language is not null || _options.StreamFormat is not null || providerOptions?.Count > 0)
                throw Unsupported("The selected Mistral speech settings");
            _voice = _options.Voice ?? "voice_447";
            if (!Regex.IsMatch(_voice, @"\Avoice_[0-9]{1,20}\z", RegexOptions.CultureInvariant)) throw Unsupported("The selected voice");
            return;
        }
        if (Provider == "smallestai")
        {
            var parts = model.Id.Split('/');
            _voice = parts.Length == 3 ? parts[2] : _options.Voice ?? "";
            if (!Regex.IsMatch(_voice, @"\A[A-Za-z0-9_.-]{1,256}\z", RegexOptions.CultureInvariant)) throw Unsupported("Speech without a Smallest AI voice");
            if (_options.Speed is < .5 or > 2) throw Unsupported("The selected speed");
            if (_options.Language is { } locale && !Regex.IsMatch(locale, @"\A(?:auto|[a-z]{2})\z", RegexOptions.CultureInvariant))
                throw Unsupported("The selected language");
            if (providerOptions?["sample_rate"] is JsonValue rate)
            {
                if (!TryProviderNumber(rate, out var value) || value is not (8000 or 16000 or 24000 or 44100)) throw Unsupported("The selected sample rate");
                _rate = (int)value;
            }
            _smallestConfig = new JsonObject
            {
                ["model"] = parts[1], ["voice_id"] = _voice, ["context_id"] = _context, ["sample_rate"] = _rate,
                ["output_format"] = "pcm", ["speed"] = _options.Speed ?? 1, ["max_buffer_delay_ms"] = 200, ["complete_backoff_ms"] = 0
            };
            if (_options.Language is not null) _smallestConfig["language"] = _options.Language;
            return;
        }
        if (Provider == "voicemaker")
        {
            if (text.Length > 5000) throw Unsupported("Text over 5,000 characters");
            if (providerOptions?.Any(field => field.Key is not ("voice_id" or "language" or "speed" or "quality")) == true)
                throw Unsupported("A provider speech setting");
            _voice = Option("voice_id") ?? _options.Voice ?? "aisha";
            if (string.IsNullOrWhiteSpace(_voice) || _voice.Length > 256) throw Unsupported("The selected voice");
            var language = Option("language") ?? _options.Language;
            if (language is not (null or "en" or "yo" or "ig" or "ha" or "pcm")) throw Unsupported("The selected language");
            var quality = Option("quality");
            if (quality is not (null or "standard" or "high")) throw Unsupported("Quality");
            var speed = _options.Speed;
            if (providerOptions?["speed"] is { } nativeSpeed)
            {
                if (nativeSpeed is not JsonValue json || !TryProviderNumber(json, out var value)) throw Unsupported("The selected speed");
                speed = value;
            }
            if (speed is { } pace && (!double.IsFinite(pace) || pace is < .5 or > 2)) throw Unsupported("The selected speed");
            _voiceMakerQuery = "voice_id=" + Uri.EscapeDataString(_voice);
            if (language is not null) _voiceMakerQuery += "&language=" + language;
            if (speed is { } rate) _voiceMakerQuery += "&speed=" + rate.ToString(CultureInfo.InvariantCulture);
            if (quality is not null) _voiceMakerQuery += "&quality=" + quality;
            return;

            string? Option(string name) => providerOptions?[name] is not { } entry ? null
                : entry is JsonValue scalar && scalar.TryGetValue<string>(out var value) ? value : throw Unsupported(name);
        }
        if (Provider == "fishaudio")
        {
            _voice = model.Id["fishaudio/".Length..];
            _fishConfig = providerOptions?.DeepClone() as JsonObject ?? new();
            if (_fishConfig["sample_rate"] is JsonValue rate)
            {
                if (!TryProviderNumber(rate, out var value) || value is not (8000 or 16000 or 24000 or 32000 or 44100))
                    throw Unsupported("The selected sample rate");
                _rate = (int)value;
            }
            _fishConfig.Remove("model");
            _fishConfig["format"] = "pcm";
            _fishConfig["sample_rate"] = _rate;
            _fishConfig["text"] = "";
            _fishConfig["latency"] ??= "balanced";
            if (_options.Voice is { } fishVoice) _fishConfig["reference_id"] = fishVoice;
            if (_options.Language is { } fishLanguage) _fishConfig["language"] = fishLanguage;
            if (_options.Speed is { } fishSpeed)
            {
                var prosody = _fishConfig["prosody"] as JsonObject;
                if (prosody is null) _fishConfig["prosody"] = prosody = new();
                prosody["speed"] = fishSpeed;
            }
        }
        else if (Provider == "deepgram")
        {
            _voice = model.Id["deepgram/".Length..];
            if (_options.Language is not null) throw Unsupported("Language");
            if (_options.Speed is < .7 or > 1.5) throw Unsupported("The selected speed");
            if (providerOptions?["sample_rate"] is JsonValue rate)
            {
                if (!TryProviderNumber(rate, out var value) || value is not (8000 or 16000 or 24000 or 32000 or 48000))
                    throw Unsupported("The selected sample rate");
                _rate = (int)value;
            }
            if (providerOptions?["bit_rate"] is not null) throw Unsupported("Bit rate");
            if (providerOptions?["mip_opt_out"] is JsonValue optOut && optOut.TryGetValue<bool>(out var flag)) _optOut = flag;
        }
        else
        {
            _voice = model.Id[(model.Id.LastIndexOf('/') + 1)..];
            if (_options.Speed is < .6 or > 1.5) throw Unsupported("The selected speed");
        }
        if (_fishConfig is null && _options.Voice is { } voice && voice != _voice) throw Unsupported("The selected voice");
    }

    internal RealtimeSocketTarget ReadTarget(JsonElement lease, DateTimeOffset now)
    {
        if (_voiceLabInput != null) return new(VoiceLabSocket.Target(lease, "tts/stream", now), []);
        if (Provider == "addisai") return AddisRealtime.Target(lease, AddisRealtime.VoiceSocket, now);
        if (_voiceMakerQuery is not null) return VoiceMakerWire.Target(lease, "tts", _voiceMakerQuery, now);
        if (_openAI is not null) return OpenAIRealtimeSocket.FromLease(_openAI.NativeModel, lease, now);
        if (_fishConfig is not null) return FishAudioWire.Target(lease, "v1/tts/live", _voice, now);
        var url = ReadString(lease, "url");
        var token = ReadString(lease, "token");
        if (Field(lease, "expiresAt") is not { ValueKind: JsonValueKind.Number } expiry || !expiry.TryGetInt64(out var seconds)
            || seconds <= now.ToUnixTimeSeconds() || token is not { Length: > 0 and <= 4096 }
            || token.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))) throw InvalidCredential();

        if (Provider == "deepgram" && url == DeepgramSocket && IsProtocolToken(token))
        {
            var target = DeepgramSocket + $"&encoding=linear16&sample_rate={_rate}";
            if (_options.Speed is { } speed) target += "&speed=" + speed.ToString(CultureInfo.InvariantCulture);
            if (_optOut is { } optOut) target += optOut ? "&mip_opt_out=true" : "&mip_opt_out=false";
            return new(new(target), ["bearer", token]);
        }
        if (Provider == "readaloudai" && seconds <= now.ToUnixTimeSeconds() + 65 && token.All(c => c is >= '!' and <= '~')
            && !token.StartsWith("rtts_", StringComparison.OrdinalIgnoreCase) && url is { Length: > 0 and <= 512 }
            && Uri.TryCreate(url, UriKind.Absolute, out var readAloud) && readAloud.Scheme == "wss" && readAloud.IsDefaultPort
            && readAloud.HostNameType == UriHostNameType.Dns && (readAloud.IdnHost == "readaloudai.org" || readAloud.IdnHost.EndsWith(".readaloudai.org", StringComparison.Ordinal))
            && readAloud.AbsolutePath == "/tts" && readAloud.UserInfo.Length == 0 && readAloud.Query.Length == 0 && readAloud.Fragment.Length == 0
            && readAloud.AbsoluteUri == url)
            return new(new(url + "?token=" + Uri.EscapeDataString(token)), []);
        if (_giggyQuery is not null && url == GiggyRealtime.TtsSocket(_voice) && GiggyRealtime.ValidToken(token, seconds, now))
            return GiggyRealtime.Target(url + _giggyQuery, token);
        if (Provider == "mistral" && url == MistralSocket && token.Length > 3 && token.StartsWith("rt_", StringComparison.Ordinal) && IsProtocolToken(token))
            return new(new(MistralSocket), ["realtime", token]);
        if (Provider == "cartesia" && url == CartesiaSocket)
            return new(new(CartesiaSocket + "&access_token=" + Uri.EscapeDataString(token)), []);
        if (_palabraInit is not null && url == PalabraSocket)
            return new(new(PalabraSocket + "?token=" + Uri.EscapeDataString(token)), []);
        if (Provider == "smallestai" && url == SmallestSocket && Regex.IsMatch(token, @"\Awat_[A-Za-z0-9_.-]+\z", RegexOptions.CultureInvariant))
            return new(new(SmallestSocket + "?api_key=" + Uri.EscapeDataString(token)), []);
        if (_hasabOptions is not null && url == HasabSocket && seconds <= now.ToUnixTimeSeconds() + 60 && token.All(c => c is >= '!' and <= '~'))
            return new(new(HasabSocket + "?ticket=" + Uri.EscapeDataString(token)), []);
        if (Provider == "evomlabs" && url == EvomSocket && seconds <= now.ToUnixTimeSeconds() + 65
            && Regex.IsMatch(token, @"\A[A-Za-z0-9_.~\-]+\z", RegexOptions.CultureInvariant)
            && !token.Contains("_sk_live_", StringComparison.OrdinalIgnoreCase) && !token.Contains("_ak_live_", StringComparison.OrdinalIgnoreCase))
            return new(new(url + "?token=" + Uri.EscapeDataString(token)), []);
        if (Provider == "zeligate" && url == ZeliSocket && seconds <= now.ToUnixTimeSeconds() + 305
            && Regex.IsMatch(token, @"\Azsk_temp_[A-Za-z0-9_.-]+\z", RegexOptions.CultureInvariant))
            return new(new(url + "?output_format=pcm_24000"), []) { InputToken = token };
        throw InvalidCredential();
    }

    internal IEnumerable<JsonObject> Input(string? inputToken = null)
    {
        if (_hasabOptions is not null || _voiceLabInput != null) yield break;
        if (_giggyInput is not null)
        {
            yield return (JsonObject)_giggyInput.DeepClone();
            yield return new() { ["text"] = "" };
            yield break;
        }
        if (_readAloudInput is not null)
        {
            yield return (JsonObject)_readAloudInput.DeepClone();
            yield break;
        }
        if (_palabraInit is not null)
        {
            yield return (JsonObject)_palabraInit.DeepClone();
            yield break;
        }
        if (_evomStart is not null)
        {
            yield return (JsonObject)_evomStart.DeepClone();
            yield break;
        }
        if (_zeliOpening is not null)
        {
            var opening = (JsonObject)_zeliOpening.DeepClone();
            opening["authorization"] = "Bearer " + (inputToken ?? throw InvalidCredential());
            yield return opening;
        }
        if (_openAI is not null)
        {
            yield return _openAI.Update();
            yield break;
        }
        if (_fishConfig is not null) yield return new() { ["event"] = "start", ["request"] = _fishConfig.DeepClone() };
        for (var start = 0; start < _text.Length;)
        {
            var end = Math.Min(start + (_voiceMakerQuery is null ? 1000 : 2000), _text.Length);
            if ((_voiceMakerQuery is not null || _zeliOpening is not null) && end < _text.Length)
                for (var index = end - 1; index > start; index--)
                    if (char.IsWhiteSpace(_text[index])) { end = index + 1; break; }
            if (end < _text.Length && char.IsHighSurrogate(_text[end - 1]) && char.IsLowSurrogate(_text[end])) end--;
            var part = _text[start..end];
            yield return _zeliOpening is not null ? new() { ["text"] = part }
                : _fishConfig is not null ? new() { ["event"] = "text", ["text"] = part }
                : _voiceMakerQuery is not null ? new() { ["type"] = "Text", ["text"] = part }
                : Provider == "deepgram" ? new() { ["type"] = "Speak", ["text"] = part }
                : Provider == "mistral" ? new() { ["type"] = "input_text.append", ["text"] = part }
                : _smallestConfig is not null ? SmallestInput(part) : CartesiaInput(part, true);
            start = end;
        }
        yield return _zeliOpening is not null ? new() { ["text"] = "" }
            : _fishConfig is not null ? new() { ["event"] = "stop" }
            : _voiceMakerQuery is not null ? new() { ["type"] = "CloseStream" }
            : Provider == "deepgram" ? new() { ["type"] = "Flush" }
            : Provider == "mistral" ? new() { ["type"] = "input_text.end" }
            : _smallestConfig is not null ? new() { ["context_id"] = _context, ["voice_id"] = _voice, ["continue"] = false } : CartesiaInput("", false);

        JsonObject SmallestInput(string value)
        {
            var payload = (JsonObject)_smallestConfig!.DeepClone();
            payload["text"] = value;
            payload["continue"] = true;
            return payload;
        }
    }

    private JsonObject CartesiaInput(string transcript, bool more)
    {
        var body = new JsonObject
        {
            ["model_id"] = "sonic-3.6", ["voice"] = new JsonObject { ["id"] = _voice }, ["context_id"] = _context,
            ["output_format"] = new JsonObject { ["container"] = "raw", ["encoding"] = "pcm_s16le", ["sample_rate"] = _rate },
            ["max_buffer_delay_ms"] = 200, ["transcript"] = transcript, ["continue"] = more
        };
        if (_options.Language is { } language) body["language"] = language;
        if (_options.Speed is { } speed) body["generation_config"] = new JsonObject { ["speed"] = speed };
        return body;
    }

    internal async Task<SpeechAudio> RunAsync(WebSocket socket, Action<SpeechChunk>? preview, CancellationToken token, TimeSpan? wavesQuietPeriod = null,
        string? inputToken = null, Func<string, string, CancellationToken, Task<SpeechAudio>>? recoverAddisClip = null)
    {
        if (Provider == "addisai") return await RunAddisAsync(socket, preview, inputToken, recoverAddisClip, token).ConfigureAwait(false);
        var wave = Provider == "mistral" ? new RealtimePcmWave() : null;
        var mistralPhase = 0;
        int? hasabRate = null;
        var hasabChunks = 0;
        if (_voiceMakerQuery is null && wave is null) await SendInputAsync().ConfigureAwait(false);
        bool ready = false;
        bool readAloudChunk = false;
        byte? pendingZeliSample = null;
        int? chunkIndex = null;
        var pendingWaves = new HashSet<string>();
        var wavesCompleted = false;

        using var pcm = new MemoryStream();
        using var frame = new MemoryStream();
        var buffer = new byte[16384];
        var giggySegments = _giggyInput is null ? null : new Dictionary<int, string>();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var wavesDraining = wavesCompleted && pendingWaves.Count == 0 && pcm.Length > 0 && frame.Length == 0;
            using var drain = wavesDraining ? CancellationTokenSource.CreateLinkedTokenSource(token) : null;
            drain?.CancelAfter(wavesQuietPeriod ?? TimeSpan.FromSeconds(5));
            ValueWebSocketReceiveResult packet;
            try { packet = _voiceLabInput != null || _readAloudInput is not null || _giggyInput is not null ? await ReceiveWithCancelAsync().ConfigureAwait(false)
                    : await socket.ReceiveAsync(buffer.AsMemory(), drain?.Token ?? token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (drain?.IsCancellationRequested == true && !token.IsCancellationRequested) { break; }
            if (packet.MessageType == WebSocketMessageType.Close)
            {
                if (wavesDraining && socket.CloseStatus == WebSocketCloseStatus.NormalClosure) break;
                throw new ClientFailure("The speech WebSocket closed before completion.");
            }
            if (frame.Length + packet.Count > FrameLimit) throw InvalidAudio();
            frame.Write(buffer, 0, packet.Count);
            if (!packet.EndOfMessage) continue;

            if (_fishConfig is not null)
            {
                if (packet.MessageType != WebSocketMessageType.Binary) throw InvalidAudio();
                using var document = FishAudioWire.Decode(frame.GetBuffer().AsMemory(0, (int)frame.Length));
                var data = document.RootElement;
                var kind = ReadString(data, "event");
                if (kind == "error") throw new ClientFailure("Fish Audio rejected the speech session.");
                if (kind == "finish")
                {
                    if (ReadString(data, "reason") != "stop") throw InvalidAudio();
                    break;
                }
                if (kind == "audio")
                {
                    if (Field(data, "audio") is not { ValueKind: JsonValueKind.String } encoded || !encoded.TryGetBytesFromBase64(out var bytes)) throw InvalidAudio();
                    Append(bytes);
                }
            }
            else if (packet.MessageType == WebSocketMessageType.Binary)
            {
                if (_readAloudInput is not null)
                {
                    if (!readAloudChunk || frame.Length == 0 || frame.Length % 2 != 0) throw InvalidAudio();
                    readAloudChunk = false;
                }
                else if (Provider is "evomlabs" or "voicelab")
                {
                    if (!ready || frame.Length == 0 || frame.Length % 2 != 0) throw InvalidAudio();
                }
                else if (_hasabOptions is not null)
                {
                    if (hasabRate is null || frame.Length == 0 || frame.Length % 2 != 0) throw InvalidAudio();
                    hasabChunks++;
                }
                else if (Provider != "deepgram" && (_voiceMakerQuery is null || chunkIndex is null || frame.Length % 2 != 0)) throw InvalidAudio();
                Append(frame.ToArray());
            }
            else
            {
                using var document = JsonDocument.Parse(frame.GetBuffer().AsMemory(0, (int)frame.Length));
                var data = document.RootElement;
                if (data.ValueKind != JsonValueKind.Object) throw InvalidAudio();
                var type = ReadString(data, "type");
                if (type is "error" or "Error" || ReadString(data, "status") == "error" || ReadString(data, "message_type") == "error"
                    || (Field(data, "status_code") is { ValueKind: JsonValueKind.Number } status && status.GetDouble() >= 400))
                    throw new ClientFailure("The provider reported a WebSocket speech error. Check the selected model and settings.");
                if (giggySegments is not null)
                {
                    if (type == "cancelled" || Field(data, "error").ValueKind == JsonValueKind.Object) throw InvalidAudio();
                    if (Field(data, "audio") is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } encoded)
                    {
                        if (encoded.ValueKind != JsonValueKind.String || !encoded.TryGetBytesFromBase64(out var bytes) || bytes.Length == 0 ||
                            GiggyRealtime.Uuid(ReadString(data, "generation_uuid")) is not { } id ||
                            Field(data, "segment") is not { ValueKind: JsonValueKind.Number } number || !number.TryGetInt32(out var index) || index < 0 ||
                            (giggySegments.TryGetValue(index, out var previous) ? previous != id : index != giggySegments.Count)) throw InvalidAudio();
                        giggySegments[index] = id;
                        Append(bytes);
                    }
                    if (Field(data, "isFinal").ValueKind == JsonValueKind.True) break;
                }
                if (_readAloudInput is not null)
                {
                    if (readAloudChunk || type == "cancelled") throw InvalidAudio();
                    if (type == "done") break;
                    if (type == "chunk_meta")
                    {
                        var format = ProviderText(_readAloudInput, "format");
                        if ((format is not null || Field(data, "sample_rate").ValueKind != JsonValueKind.Undefined) && !IsInteger(data, "sample_rate", _rate)
                            || (format is not null || Field(data, "format").ValueKind != JsonValueKind.Undefined) && ReadString(data, "format") != (format ?? "pcm_24000"))
                            throw InvalidAudio();
                        readAloudChunk = true;
                    }
                }
                if (Provider == "evomlabs")
                {
                    if (type == "start" && !ready && IsInteger(data, "channels", 1) && IsInteger(data, "sample_rate", _rate)
                        && ReadString(data, "format") == "pcm16") ready = true;
                    else if (type == "done" && ready) break;
                    else throw InvalidAudio();
                }
                if (_voiceLabInput != null)
                {
                    var kind = ReadString(data, "event");
                    if (kind == "done" && ready) break;
                    if (kind != "ready" || ready || !IsInteger(data, "channels", 1) || !IsInteger(data, "sample_rate", 24000)
                        || ReadString(data, "format") != "pcm_s16le") throw InvalidAudio();
                    ready = true;
                    await SendAsync(_voiceLabInput).ConfigureAwait(false);
                }
                if (_hasabOptions is not null)
                {
                    if (type == "start" && hasabRate is null && IsInteger(data, "channels", 1) && IsInteger(data, "bit_depth", 16)
                        && Field(data, "sample_rate") is { ValueKind: JsonValueKind.Number } rate && rate.TryGetInt32(out var hz)
                        && hz is 8000 or 16000 or 22500) hasabRate = hz;
                    else if (type == "end" && hasabRate is not null && hasabChunks > 0 && IsInteger(data, "chunks_sent", hasabChunks)) break;
                    else throw InvalidAudio();
                }
                if (Provider == "zeligate" && ReadZeliFrame(data, ref pendingZeliSample, Append)) break;
                if (_palabraInit is not null)
                {
                    var message = ReadString(data, "message_type");
                    if (message == "init_response")
                    {
                        if (ready) throw InvalidAudio();
                        ready = true;
                        foreach (var input in PalabraInput()) await SendAsync(input).ConfigureAwait(false);
                    }
                    else if (message == "audio_chunk")
                    {
                        if (!ready) throw InvalidAudio();
                        if (ReadPalabraAudio(Field(data, "data"), Append)) break;
                    }
                }
                if (_openAI is not null && await _openAI.OnEventAsync(type, data, SendAsync, Append).ConfigureAwait(false)) break;
                if (Provider == "deepgram" && type == "Flushed") break;
                if (wave is not null)
                {
                    if (type == "session.created")
                    {
                        if (mistralPhase != 0) throw InvalidAudio();
                        mistralPhase = 1;
                        await SendAsync(new() { ["type"] = "session.update", ["session"] = new JsonObject
                        { ["voice"] = _voice, ["streaming_mode"] = "responsive", ["response_format"] = "wav" } }).ConfigureAwait(false);
                    }
                    else if (type == "session.updated")
                    {
                        var session = Field(data, "session");
                        if (mistralPhase != 1 || ReadString(session, "voice") != _voice || ReadString(session, "streaming_mode") != "responsive"
                            || ReadString(session, "response_format") != "wav") throw InvalidAudio();
                        mistralPhase = 2;
                        await SendInputAsync().ConfigureAwait(false);
                    }
                    else if (type == "speech.audio.delta")
                    {
                        if (mistralPhase != 2 || Field(data, "audio_data") is not { ValueKind: JsonValueKind.String } encoded
                            || !encoded.TryGetBytesFromBase64(out var bytes) || bytes.Length == 0) throw InvalidAudio();
                        wave.Push(bytes, Append);
                    }
                    else if (type == "speech.audio.done")
                    {
                        if (mistralPhase != 2) throw InvalidAudio();
                        wave.Finish();
                        break;
                    }
                }
                if (_smallestConfig is not null && (Field(data, "context_id").ValueKind == JsonValueKind.Undefined || ReadString(data, "context_id") == _context))
                {
                    var key = Field(data, "request_id") is { ValueKind: JsonValueKind.Number } index ? index.GetRawText() : ReadString(data, "request_id") ?? "segment";
                    if (ReadString(data, "status") == "chunk")
                    {
                        if (key.Length > 256 || pendingWaves.Count >= 1024) throw InvalidAudio();
                        pendingWaves.Add(key);
                        if (Field(Field(data, "data"), "audio") is not { ValueKind: JsonValueKind.String } encoded
                            || !encoded.TryGetBytesFromBase64(out var bytes) || bytes.Length == 0 || bytes.Length % 2 != 0) throw InvalidAudio();
                        Append(bytes);
                    }
                    else if (ReadString(data, "status") == "complete")
                    {
                        pendingWaves.Remove(key);
                        wavesCompleted = true;
                    }
                }
                if (_voiceMakerQuery is not null)
                {
                    if (type == "session.begin")
                    {
                        if (ready || ReadString(data, "encoding") != "pcm_s16le"
                            || Field(data, "sample_rate") is not { ValueKind: JsonValueKind.Number } rate || !rate.TryGetInt32(out var sampleRate) || sampleRate != _rate)
                            throw InvalidAudio();
                        ready = true;
                        await SendInputAsync().ConfigureAwait(false);
                    }
                    else if (type is "chunk.start" or "chunk.end")
                    {
                        if (!ready || Field(data, "index") is not { ValueKind: JsonValueKind.Number } field || !field.TryGetInt32(out var index)
                            || (type == "chunk.start" ? chunkIndex is not null : chunkIndex != index)) throw InvalidAudio();
                        chunkIndex = type == "chunk.start" ? index : null;
                    }
                    else if (type == "session.end")
                    {
                        if (!ready || chunkIndex is not null || ReadString(data, "reason") != "client_close") throw InvalidAudio();
                        break;
                    }
                }
                if (Provider == "cartesia" && ReadString(data, "context_id") == _context)
                {
                    if (type == "chunk")
                    {
                        if (Field(data, "data") is not { ValueKind: JsonValueKind.String } encoded || !encoded.TryGetBytesFromBase64(out var bytes)
                            || bytes.Length == 0) throw InvalidAudio();
                        Append(bytes);
                    }
                    if (type == "done" || type == "chunk" && Field(data, "done").ValueKind == JsonValueKind.True) break;
                }
            }
            frame.SetLength(0);
        }
        token.ThrowIfCancellationRequested();
        if (pcm.Length == 0 || pcm.Length % 2 != 0) throw InvalidAudio();
        return new(SpeechWire.PcmWave(pcm.ToArray(), hasabRate ?? wave?.Rate ?? _rate), "audio/wav", "wav", DateTimeOffset.UtcNow, [])
        { SpeechResponse = _openAI?.UsageResponse() ?? (giggySegments is null ? null : JsonSerializer.SerializeToElement(new
            { providerMetadata = new { giggy = new { input_characters = _text.EnumerateRunes().Count(), segments = giggySegments.Count, output_audio_ms = pcm.Length * 500d / _rate } } })) };

        ValueTask SendAsync(JsonObject input) => socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(input).AsMemory(), WebSocketMessageType.Text, true, token);
        async Task<ValueWebSocketReceiveResult> ReceiveWithCancelAsync()
        {
            using var receiveCancellation = new CancellationTokenSource();
            var receive = socket.ReceiveAsync(buffer.AsMemory(), receiveCancellation.Token).AsTask();
            try { return await receive.WaitAsync(token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Cancelling ClientWebSocket.ReceiveAsync aborts the connection. Send stop before cancelling the read.
                if (socket.State == WebSocketState.Open)
                {
                    using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
                    var message = _voiceLabInput != null ? "{\"action\":\"interrupt\"}"u8.ToArray()
                        : _giggyInput is null ? "{\"type\":\"stop\"}"u8.ToArray() : "{\"type\":\"cancel\"}"u8.ToArray();
                    try { await socket.SendAsync(message.AsMemory(), WebSocketMessageType.Text, true, stop.Token).ConfigureAwait(false); }
                    catch (Exception error) when (error is WebSocketException or OperationCanceledException or InvalidOperationException) { }
                }
                receiveCancellation.Cancel();
                try { await receive.ConfigureAwait(false); }
                catch (Exception error) when (error is WebSocketException or OperationCanceledException or InvalidOperationException) { }
                throw;
            }
        }

        async Task SendInputAsync()
        {
            foreach (var input in Input(inputToken))
                if (_fishConfig is not null) await FishAudioWire.SendAsync(socket, input, token).ConfigureAwait(false);
                else await SendAsync(input).ConfigureAwait(false);
        }

        void Append(byte[] bytes)
        {
            token.ThrowIfCancellationRequested();
            if (pcm.Length + bytes.Length > SpeechRoutes.MaxAudioBytes) throw new ClientFailure("Speech audio is too large.");
            if (bytes.Length == 0) return;
            pcm.Write(bytes);
            preview?.Invoke(new(bytes, "audio/pcm", hasabRate ?? wave?.Rate ?? _rate));
        }
    }

    private static ClientFailure Unsupported(string setting) => new($"{setting} is not supported by this speech WebSocket. Change the setting or choose a Gateway route.");
    private static ClientFailure InvalidAudio() => new("The provider returned invalid or incomplete WebSocket speech.");
    private static ClientFailure InvalidCredential() => new("The gateway returned an invalid or expired speech credential.");
}

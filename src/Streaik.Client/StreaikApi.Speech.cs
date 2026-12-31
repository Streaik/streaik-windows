using System.Buffers.Binary;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Streaik.Client;

public sealed partial class StreaikApi
{
    private static readonly HashSet<string> ReservedSpeechFields = new(StringComparer.OrdinalIgnoreCase)
    { "model", "input", "text", "files", "voice", "instructions", "speed", "response_format", "stream_format", "providerOptions" };

    internal static JsonObject SpeechBody(string model, string provider, string text, SpeechSettings settings)
    {
        var native = settings.Route == SpeechRoute.AudioSpeech;
        var options = settings.ForProvider(provider);
        if (model is "google/lyria-3-clip-preview" or "google/lyria-3.5" or "google/lyria-4")
        {
            var format = model != "google/lyria-3-clip-preview" && options.OutputFormat == "wav" ? "wav" : "mp3";
            var music = new JsonObject { ["model"] = model, [native ? "input" : "text"] = settings.Route == SpeechRoute.ApiStream
                ? new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }) : JsonValue.Create(text) };
            music[native ? "response_format" : "outputFormat"] = settings.Route == SpeechRoute.ApiStream
                ? new JsonObject { ["type"] = format } : JsonValue.Create(format);
            if (options.Instructions is { } direction) music["instructions"] = direction;
            return music;
        }
        var transcript = GoogleSpeechTranscript.Parse(text);
        var extensions = settings.Extensions(provider);
        if (provider == "readaloudai" && extensions is not null)
        {
            extensions.Remove("format");
            extensions.Remove("first_chunk_split");
            if (extensions.Count == 0) extensions = null;
        }
        var transcriptOptions = transcript?.Options(provider, settings.GoogleSpeakers);
        var speech = transcript is not null ? transcriptOptions?["generation_config"]?["speech_config"]?.DeepClone()
            : provider == "google" ? settings.GoogleSpeech?.SpeechConfig(options.Voice) : null;
        if (speech is not null)
        {
            extensions ??= new();
            if (extensions["generation_config"] is not JsonObject generation) extensions["generation_config"] = generation = new JsonObject();
            generation["speech_config"] = speech;
        }
        var body = new JsonObject { ["model"] = model };
        if (transcript is null && options.Voice is { } voice) body["voice"] = voice;
        if (transcript is null && options.Instructions is { } instructions) body["instructions"] = instructions;
        if (options.Speed is { } speed) body["speed"] = speed;
        if (native)
        {
            body["input"] = text;
            if (options.OutputFormat is { } format) body["response_format"] = format;
            if (options.StreamFormat is { } stream) body["stream_format"] = stream;
            if (extensions is not null)
                foreach (var (key, value) in extensions)
                    if (!ReservedSpeechFields.Contains(key)) body[key] = value?.DeepClone();
        }
        else
        {
            var stream = settings.Route == SpeechRoute.ApiStream;
            body["text"] = stream ? new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }) : JsonValue.Create(text);
            if (options.Language is { } language) body["language"] = language;
            if ((options.OutputFormat ?? (provider == "raya" && stream ? "pcm" : null)) is { } format)
                body["outputFormat"] = stream ? new JsonObject { ["type"] = format } : JsonValue.Create(format);
            if (extensions is not null) body["providerOptions"] = new JsonObject { [provider] = extensions };
        }
        return body;
    }

    public async Task<SpeechAudio> GenerateSpeechAsync(CatalogItem model, string text, SpeechSettings settings,
        CancellationToken token, Action<SpeechChunk>? preview = null)
    {
        if (ChatDecisions.QualifiedProvider(model.Id) is not { } provider || model.Type != "speech")
            throw new ClientFailure("Choose a speech model supported by the gateway.");
        text = text.Trim();
        if (text.Length == 0) throw new ClientFailure("Enter text to generate speech.");
        if (Encoding.UTF8.GetByteCount(text) > SpeechRoutes.MaxTextBytes) throw new ClientFailure("Speech text must be 10 MB or less.");
        settings = settings.Normalized();
        var automatic = settings.Route == SpeechRoute.Automatic;
        settings = settings with { Route = settings.Route.Resolve(model) };
        if (settings.Route == SpeechRoute.WebSocket)
        {
            // Validate preferences before making a potentially billable token request.
            RealtimeSpeechRequest? realtime = null;
            var gatewayFallback = automatic && provider is "evomlabs" or "zeligate" or "addisai";
            try { realtime = new(model, text, settings); }
            catch (ClientFailure) when (gatewayFallback) { }
            if (realtime is not null)
                try { return await GenerateRealtimeSpeechAsync(model, realtime, preview, token).ConfigureAwait(false); }
                catch (ClientFailure error) when (gatewayFallback && provider == "zeligate" && error.StatusCode == System.Net.HttpStatusCode.NotImplemented) { }
            settings = settings with { Route = SpeechRoute.ApiSpeech };
        }
        var options = settings.ForProvider(provider);
        var body = SpeechBody(model.Id, provider, text, settings);
        var pyaiRate = provider == "pyai" && body["sample_rate"] is JsonValue value && value.TryGetValue<int>(out var hz) && hz is >= 8000 and <= 48000
            ? hz : (int?)null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(provider == "kittenml" ? 30 : 5));
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(root, settings.Route.Path()))
        { Content = JsonContent.Create(body) };
        request.Headers.Accept.ParseAdd(settings.Route switch
        {
            SpeechRoute.ApiSpeech => "application/json",
            SpeechRoute.ApiStream => "text/event-stream",
            _ when options.StreamFormat == "sse" => "text/event-stream, audio/*, application/octet-stream, application/zip",
            _ => "audio/*, application/octet-stream, application/zip"
        });
        request.Headers.CacheControl = new() { NoStore = true };
        try
        {
            using var response = await SendAsync(request, new(ApiOperation.Speech, model, provider), deadline.Token).ConfigureAwait(false);
            return await SpeechWire.ReadAsync(response, settings.Route, provider, options.OutputFormat, preview, deadline.Token, model.Id, pyaiRate).ConfigureAwait(false);
        }
        catch (JsonException) { throw new ClientFailure("The gateway returned an unreadable speech response."); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new ClientFailure("Speech generation timed out."); }
    }
}

public sealed record SpeechChunk(byte[] Bytes, string MediaType, int? PcmRate);
public sealed record SpeechAudio(byte[] Bytes, string MediaType, string? Format, DateTimeOffset Timestamp, IReadOnlyList<string> Warnings)
{
    public decimal? GatewayCost { get; init; }
    public JsonElement? SpeechResponse { get; init; }
    internal int OriginalAudioOffset { get; init; }
}

internal static class SpeechWire
{
    private const string Binary = "application/octet-stream";
    private const string Sse = "text/event-stream";
    private static readonly Dictionary<string, string> MediaTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["mp3"] = "audio/mpeg", ["mpeg"] = "audio/mpeg", ["wav"] = "audio/wav", ["x-wav"] = "audio/wav", ["wave"] = "audio/wav",
        ["opus"] = "audio/ogg", ["ogg"] = "audio/ogg", ["aac"] = "audio/aac", ["flac"] = "audio/flac", ["webm"] = "audio/webm",
        ["m4a"] = "audio/mp4", ["mp4"] = "audio/mp4", ["zip"] = "application/zip", ["pcm"] = Binary, ["pcm16"] = Binary, ["pcm_s16le"] = Binary,
        ["g711_ulaw"] = "audio/basic", ["g711_alaw"] = "audio/basic"
    };

    private static string? AudioType(string? value)
    {
        var type = value?.Split(';', 2)[0].Trim().ToLowerInvariant();
        return type is Binary or "application/zip" || (type is { Length: > 6 and <= 80 } && type.StartsWith("audio/", StringComparison.Ordinal)
            && type[6..].All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '+' or '-' or '_')) ? type : null;
    }

    private static string TypeFor(string? format) => format switch { "mulaw" => "audio/basic", "float32" => "audio/pcm-f32le", _ => AudioType(format) ?? MediaTypes.GetValueOrDefault(format ?? "") ?? Binary };
    private static JsonElement Property(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var result) ? result : default;
    private static string? Text(JsonElement value, string name) => String(Property(value, name));
    private static string? String(JsonElement value) => value.ValueKind == JsonValueKind.String && value.GetString() is { } text && !string.IsNullOrWhiteSpace(text) ? text : null;
    private static DateTimeOffset? Timestamp(JsonElement value) => Property(value, "timestamp") is { ValueKind: JsonValueKind.String } time
        && time.TryGetDateTimeOffset(out var stamp) ? stamp : null;

    internal static async Task<SpeechAudio> ReadAsync(HttpResponseMessage response, SpeechRoute route, string provider, string? format,
        Action<SpeechChunk>? preview, CancellationToken token, string? model = null, int? requestedRate = null)
    {
        var contentType = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
        var mediaType = Binary;
        var timestamp = DateTimeOffset.UtcNow;
        int? rate = null;
        decimal? cost = null;
        var warnings = new HashSet<string>(StringComparer.Ordinal);
        var saved = new JsonObject();
        var metadata = new JsonObject { ["modelId"] = model, ["timestamp"] = timestamp };
        JsonNode rawWarnings = new JsonArray();
        using var audio = new MemoryStream();
        var native = route == SpeechRoute.AudioSpeech;
        var voicely = provider == "voicely";
        var pyai = provider == "pyai";
        var raya = provider == "raya";
        var variablePcm = provider is "shihab" or "sawtakarabi" or "plotweaver";
        var nativeAudio = variablePcm || provider is "mayaresearch" or "navana" or "voicely" or "pyai" or "raya";
        bool ValidRate(int hz) => pyai || variablePcm ? hz is >= 8000 and <= 48000 : hz is 8000 or 16000 or 24000 || raya && hz == 22050;
        bool IsPcm() => mediaType == "audio/pcm" || (mediaType == "audio/l16" && provider is "google" or "mayaresearch")
            || (mediaType == Binary && format?.ToLowerInvariant() is ("pcm" or "pcm16" or "pcm_s16le"));
        int? PcmRate() => IsPcm() ? rate ?? (provider is "openai" or "google" or "evomlabs" or "kittenml" ? 24000 : (int?)null) : null;

        void ApplyNativeFormat(JsonElement root)
        {
            if (!nativeAudio) return;
            var actual = Property(Property(root, "providerMetadata"), provider);
            if (Property(actual, "sampleRate") is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var hz)
                && ValidRate(hz)) rate = hz;
            if (Text(actual, "audioFormat") is { } output && !(raya && mediaType == "audio/wav"))
                (mediaType, format) = ((voicely || pyai || raya || variablePcm) && output == "pcm" ? "audio/pcm" : TypeFor(output), output);
        }

        void ReadAudioRate()
        {
            var rateValue = response.Headers.TryGetValues(raya ? "X-Audio-Sample-Rate" : "X-Sample-Rate", out var rates) ? rates.FirstOrDefault()
                : response.Content.Headers.ContentType?.Parameters.FirstOrDefault(parameter => parameter.Name.Equals("rate", StringComparison.OrdinalIgnoreCase))?.Value?.Trim('"');
            if (int.TryParse(rateValue, out var hz) && ValidRate(hz)) rate = hz;
        }

        void Append(byte[] bytes, bool streaming = false)
        {
            token.ThrowIfCancellationRequested();
            if (bytes.Length == 0) return;
            if (bytes.Length > SpeechRoutes.MaxAudioBytes - audio.Length) throw new ClientFailure("Speech audio is too large.");
            audio.Write(bytes);
            if (streaming) preview?.Invoke(new(bytes, mediaType, PcmRate()));
        }

        if (route == SpeechRoute.ApiSpeech)
        {
            if (contentType != "application/json") throw new ClientFailure("The gateway did not return a speech response.");
            await response.Content.LoadIntoBufferAsync((SpeechRoutes.MaxAudioBytes + 2L) / 3 * 4 + 1024 * 1024, token).ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false), cancellationToken: token).ConfigureAwait(false);
            var value = json.RootElement;
            saved = value.Deserialize<JsonObject>()!;
            if (saved["response"] is JsonObject details) MediaResponseHeaders.RetainSafe(details);
            var output = Property(value, "audio");
            format = Text(output, "format") ?? format;
            mediaType = AudioType(Text(output, "mediaType")) ?? TypeFor(format);
            timestamp = Timestamp(Property(value, "response")) ?? timestamp;
            cost = GatewayAudioCost.Read(Property(value, "providerMetadata"));
            ApplyNativeFormat(value);
            AddWarnings(value);
            Append(Decode(output, "base64"));
        }
        else if (!native || contentType == Sse)
        {
            if (contentType != Sse) throw new ClientFailure("The gateway did not return a speech event stream.");
            if (native) mediaType = TypeFor(format ?? "mp3");
            if (provider == "plotweaver") (mediaType, format, rate) = ("audio/pcm", "pcm", 24000);
            if (native && variablePcm && format == "pcm") { mediaType = "audio/pcm"; ReadAudioRate(); }
            if (native && voicely)
            {
                ReadAudioRate();
                (mediaType, format) = rate switch { 8000 => ("audio/basic", "mulaw"), 16000 or 24000 => ("audio/pcm", "pcm"), _ => ("audio/mpeg", "mp3") };
            }
            var done = false;
            await foreach (var (eventName, data) in ServerEvents.ReadAsync(await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false),
                "A speech stream event is too large.", token).ConfigureAwait(false))
            {
                if (data.Trim() == "[DONE]") break;
                if (eventName == "error") throw new ClientFailure("The gateway reported a speech streaming error.");
                using var json = JsonDocument.Parse(data);
                var item = json.RootElement;
                switch (Text(item, "type") ?? eventName)
                {
                    case "error" when native: throw new ClientFailure("The gateway reported a speech streaming error.");
                    case "error": warnings.Add("The speech provider reported a streaming error."); break;
                    case "stream-start" when !native:
                        rawWarnings = Property(item, "warnings").ValueKind == JsonValueKind.Array
                            ? Property(item, "warnings").Deserialize<JsonNode>()! : rawWarnings;
                        AddWarnings(item);
                        break;
                    case "response-metadata" when !native:
                        timestamp = Timestamp(item) ?? timestamp;
                        cost = GatewayAudioCost.Read(Property(item, "providerMetadata")) ?? cost;
                        foreach (var field in item.EnumerateObject())
                            if (field.Name == "providerMetadata") saved[field.Name] = field.Value.Deserialize<JsonNode>();
                            else if (field.Name != "type") metadata[field.Name] = field.Value.Deserialize<JsonNode>();
                        break;
                    case "finish" when !native:
                    case "speech.audio.done" when native:
                        cost = GatewayAudioCost.Read(Property(item, "providerMetadata")) ?? cost;
                        ApplyNativeFormat(item);
                        foreach (var field in item.EnumerateObject())
                            if (field.Name != "type") saved[field.Name] = field.Value.Deserialize<JsonNode>();
                        done = true;
                        break;
                    case "audio" when !native:
                    case "speech.audio.delta" when native:
                        if (!native)
                        {
                            var audioFormat = Property(item, "audioFormat");
                            var next = Text(audioFormat, "type") ?? format;
                            var nextType = (voicely || pyai || variablePcm) && next == "pcm" ? "audio/pcm" : TypeFor(next);
                            var nextRate = Property(audioFormat, "rate") is { ValueKind: JsonValueKind.Number } n && n.TryGetInt32(out var hz) && hz is >= 8000 and <= 192000 ? hz : (int?)null;
                            if (audio.Length > 0 && (nextType != mediaType || nextRate is not null && rate is not null && nextRate != rate
                                || nextType == Binary && !string.Equals(next, format, StringComparison.OrdinalIgnoreCase)))
                                throw new ClientFailure("The speech stream changed audio formats.");
                            (mediaType, format, rate) = (nextType, next, nextRate ?? rate);
                        }
                        if (raya) ApplyNativeFormat(item);
                        Append(Decode(item, "audio"), streaming: true);
                        break;
                }
                if (done) break;
            }
            token.ThrowIfCancellationRequested();
            if (!done) throw new ClientFailure("The speech stream ended before it completed.");
        }
        else
        {
            mediaType = AudioType(contentType) ?? throw new ClientFailure("The gateway did not return speech audio.");
            if (mediaType == Binary) mediaType = TypeFor(format);
            if (nativeAudio) ReadAudioRate();
            if (raya && mediaType != "audio/wav" && response.Headers.TryGetValues("X-Audio-Format", out var encodings))
            {
                format = encodings.FirstOrDefault() switch { "pcm_s16le" => "pcm", "pcm_f32le" => "float32",
                    "pcm_mulaw" => "g711_ulaw", "pcm_alaw" => "g711_alaw", "mp3" => "mp3", _ => format };
                mediaType = format == "pcm" ? "audio/pcm" : TypeFor(format);
            }
            if (voicely) format = mediaType switch { "audio/pcm" => "pcm", "audio/basic" => "mulaw", "audio/mpeg" => "mp3", _ => format };
            if (pyai && mediaType == "audio/pcm") { format = "pcm"; rate ??= requestedRate ?? 24000; }
            if (provider == "plotweaver" && mediaType == "audio/pcm") { format = "pcm"; rate = 24000; }
            if (pyai && mediaType == "audio/basic") { format = format == "g711_alaw" ? format : "g711_ulaw"; rate = 8000; }
            if (response.Content.Headers.ContentLength > SpeechRoutes.MaxAudioBytes) throw new ClientFailure("Speech audio is too large.");
            await using var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            var buffer = new byte[16384];
            while (await source.ReadAsync(buffer, token).ConfigureAwait(false) is > 0 and var length)
                Append(buffer.AsSpan(0, length).ToArray(), streaming: true);
        }

        token.ThrowIfCancellationRequested();
        if (audio.Length == 0) throw new ClientFailure("The gateway did not return speech audio.");
        var bytes = audio.ToArray();
        if (provider is "sawtakarabi" or "soynade" && mediaType == "audio/wav" && route != SpeechRoute.ApiSpeech)
        {
            if (bytes.Length <= 44 || bytes.Length % 2 != 0 || !bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8)
                || !bytes.AsSpan(8, 4).SequenceEqual("WAVE"u8) || !bytes.AsSpan(36, 4).SequenceEqual("data"u8))
                throw new ClientFailure("Incomplete WAV audio.");
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), bytes.Length - 8);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(40), bytes.Length - 44);
        }
        var (originalType, originalFormat) = (mediaType, format);
        var offset = 0;
        if (bytes.Length >= 12 && bytes.AsSpan().StartsWith("RIFF"u8) && bytes.AsSpan(8, 4).SequenceEqual("WAVE"u8))
            (mediaType, format) = ("audio/wav", "wav");
        else if (nativeAudio && rate is { } codecRate && (mediaType == "audio/basic" || mediaType == "audio/pcm-f32le" && bytes.Length % 4 == 0))
        {
            bytes = PcmWave(bytes, codecRate, mediaType == "audio/basic" ? format == "g711_alaw" ? 6 : 7 : 3);
            (mediaType, format) = ("audio/wav", "wav");
            if (route == SpeechRoute.ApiSpeech || voicely || pyai) offset = 58;
        }
        else if (PcmRate() is { } sampleRate && bytes.Length % 2 == 0)
        {
            (bytes, mediaType, format) = (PcmWave(bytes, sampleRate), "audio/wav", "wav");
            if (route == SpeechRoute.ApiSpeech || voicely || pyai || variablePcm) offset = 44;
        }
        else if (mediaType == Binary || native && contentType == Sse && format is null)
        {
            if (bytes.AsSpan().StartsWith("ID3"u8)) (mediaType, format) = ("audio/mpeg", "mp3");
            else if (bytes.AsSpan().StartsWith("OggS"u8)) (mediaType, format) = ("audio/ogg", "ogg");
            else if (bytes.AsSpan().StartsWith("fLaC"u8)) (mediaType, format) = ("audio/flac", "flac");
            else if (bytes.AsSpan().StartsWith("PK\u0003\u0004"u8)) (mediaType, format) = ("application/zip", "zip");
        }
        if (route != SpeechRoute.ApiSpeech)
        {
            MediaResponseHeaders.RetainSafe(metadata);
            saved["response"] ??= metadata;
            saved["warnings"] ??= rawWarnings;
            if ((voicely || pyai || variablePcm) && offset != 0)
            {
                saved["providerMetadata"] ??= new JsonObject { [provider] = new JsonObject { ["audioFormat"] = originalFormat, ["sampleRate"] = rate } };
                saved["audio"] = new JsonObject { ["mediaType"] = originalType, ["format"] = originalFormat };
            }
            else saved["audio"] = new JsonObject { ["mediaType"] = mediaType, ["format"] = format };
        }
        return new(bytes, mediaType, format, timestamp, warnings.ToArray())
        {
            GatewayCost = cost, OriginalAudioOffset = offset,
            SpeechResponse = JsonSerializer.SerializeToElement(saved)
        };

        void AddWarnings(JsonElement item)
        {
            if (Property(item, "warnings") is not { ValueKind: JsonValueKind.Array } values) return;
            foreach (var warning in values.EnumerateArray())
            {
                if (warnings.Count >= 32) break;
                var message = String(warning) ?? Text(warning, "message") ?? string.Join(": ",
                    new[] { Text(warning, "type"), Text(warning, "feature"), Text(warning, "details") }.OfType<string>());
                if (message.Length > 0) warnings.Add(message[..Math.Min(message.Length, 512)]);
            }
        }
    }

    private static byte[] Decode(JsonElement parent, string key) => Property(parent, key) is { ValueKind: JsonValueKind.String } base64
        && base64.TryGetBytesFromBase64(out var bytes) ? bytes : throw new ClientFailure("The gateway returned invalid speech audio.");

    internal static (string MediaType, byte[] Bytes) RestoreAudio(JsonElement result, string model, string? fallbackFormat)
    {
        var audio = Property(result, "audio");
        var format = Text(audio, "format") ?? fallbackFormat;
        var type = AudioType(Text(audio, "mediaType")) ?? TypeFor(format);
        var bytes = Decode(audio, "base64");
        if (bytes.Length is 0 or > SpeechRoutes.MaxAudioBytes + 59) throw new ClientFailure("Invalid saved speech audio size.");
        if (bytes.Length >= 12 && bytes.AsSpan().StartsWith("RIFF"u8) && bytes.AsSpan(8, 4).SequenceEqual("WAVE"u8)) return ("audio/wav", bytes);
        var provider = ChatDecisions.QualifiedProvider(model);
        if (provider is "plotweaver" or "mayaresearch" or "navana" or "voicely" or "pyai" or "shihab" or "sawtakarabi")
        {
            var native = Property(Property(result, "providerMetadata"), provider);
            var (codec, width) = Text(native, "audioFormat") switch
                { "pcm" => (1, 2), "mulaw" or "g711_ulaw" => (7, 1), "g711_alaw" => (6, 1), "float32" => (3, 4), _ => (0, 0) };
            if (codec > 0 && bytes.Length % width == 0 && Property(native, "sampleRate") is { ValueKind: JsonValueKind.Number } sampleRate
                && sampleRate.TryGetInt32(out var hz) && (provider is "pyai" or "shihab" or "sawtakarabi" ? hz is >= 8000 and <= 48000 : hz is 8000 or 16000 or 24000))
                return ("audio/wav", PcmWave(bytes, hz, codec));
        }
        var pcm = type == "audio/pcm" || type == "audio/l16" && provider == "google" || type == Binary && format is "pcm" or "pcm16" or "pcm_s16le";
        return pcm && provider is "openai" or "google" or "kittenml" && bytes.Length % 2 == 0 ? ("audio/wav", PcmWave(bytes, 24000)) : (type, bytes);
    }

    internal static byte[] PcmWave(byte[] pcm, int rate, int codec = 1)
    {
        var width = codec is 6 or 7 ? 1 : codec == 3 ? 4 : 2;
        var pad = pcm.Length & 1;
        var overhead = codec == 1 ? 44 : 58;
        using var result = new MemoryStream(pcm.Length + overhead + pad);
        using var writer = new BinaryWriter(result);
        writer.Write("RIFF"u8); writer.Write(pcm.Length + overhead + pad - 8); writer.Write("WAVEfmt "u8);
        writer.Write(codec == 1 ? 16 : 18); writer.Write((short)codec); writer.Write((short)1);
        writer.Write(rate); writer.Write(rate * width); writer.Write((short)width); writer.Write((short)(width * 8));
        if (codec != 1) { writer.Write((short)0); writer.Write("fact"u8); writer.Write(4); writer.Write(pcm.Length / width); }
        writer.Write("data"u8); writer.Write(pcm.Length); writer.Write(pcm);
        if (pad != 0) writer.Write((byte)0);
        return result.ToArray();
    }

}

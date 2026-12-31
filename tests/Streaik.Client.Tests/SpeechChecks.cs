using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Client;

internal static class SpeechChecks
{
    private static readonly CatalogItem Model = new("elevenlabs/tts/voice", "Voice", null, ["elevenlabs"], "speech");

    public static async Task RunAsync(CancellationToken token)
    {
        CheckGoogleSpeech();
        await CheckGatewaySpeechProvidersAsync(token);
        var tabbly = new CatalogItem("tabbly/tabbly-tts-1/My clone", "My clone", null, ["tabbly"], "speech") { Tags = ["voice"] };
        Check(SpeechRoute.Automatic.Resolve(tabbly) == SpeechRoute.ApiSpeech && !tabbly.SupportsRealtimeSpeech(), "Tabbly discovery works with the generic HTTP defaults");
        var tabblySettings = new SpeechSettings { Route = SpeechRoute.AudioSpeech,
            Providers = new() { ["tabbly"] = new() { ["language"] = "hi", ["normalize"] = false, ["seed"] = 0 } } };
        var tabblyBody = StreaikApi.SpeechBody(tabbly.Id, "tabbly", "[whispers] Hi", tabblySettings);
        Check(tabblyBody["model"]?.GetValue<string>() == tabbly.Id && tabblyBody["input"]?.GetValue<string>() == "[whispers] Hi"
            && tabblyBody["language"]?.GetValue<string>() == "hi" && tabblyBody["normalize"]?.GetValue<bool>() == false
            && tabblyBody["seed"]?.GetValue<int>() == 0 && !tabblyBody.ContainsKey("stream_format"), "Tabbly native request keeps voice identity, language and sampling controls");
        using (var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("RIFFtest"u8.ToArray()) })
        {
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
            var clip = await SpeechWire.ReadAsync(response, SpeechRoute.AudioSpeech, "tabbly", null, null, token);
            Check(clip.MediaType == "audio/wav" && clip.Bytes.AsSpan().SequenceEqual("RIFFtest"u8), "Tabbly WAV uses the existing client playback path");
        }
        var whissle = new CatalogItem("whissle/tts/fixture", "Whissle voice", null, ["whissle"], "speech") { Tags = ["voice"] };
        var httpRoute = SpeechRoute.Automatic.Resolve(whissle);
        Check(httpRoute == SpeechRoute.ApiSpeech && !whissle.SupportsRealtimeSpeech(), "Whissle voice slugs use buffered HTTP speech");
        Check(StreaikApi.SpeechBody(whissle.Id, "whissle", "Hi", new() { Route = httpRoute })["model"]?.GetValue<string>() == whissle.Id,
            "Whissle voice slug is sent to the Gateway intact");
        using (var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("ID3fixture"u8.ToArray()) })
        {
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/mpeg");
            var clip = await SpeechWire.ReadAsync(response, SpeechRoute.AudioSpeech, "whissle", null, null, token);
            Check(clip.MediaType == "audio/mpeg" && clip.Bytes.AsSpan().SequenceEqual("ID3fixture"u8), "Whissle HTTP playback preserves MP3 bytes");
        }
        using (var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[] { 1, 2, 3, 4 }) })
        {
            response.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("audio/L16; rate=16000; channels=1");
            var previewChunks = new List<SpeechChunk>();
            var clip = await SpeechWire.ReadAsync(response, SpeechRoute.AudioSpeech, "mayaresearch", null, previewChunks.Add, token);
            Check(clip.MediaType == "audio/wav" && previewChunks.Single().PcmRate == 16000
                && BinaryPrimitives.ReadInt32LittleEndian(clip.Bytes.AsSpan(24)) == 16000
                && clip.Bytes[44..].SequenceEqual(new byte[] { 1, 2, 3, 4 }), "Maya uses its reported sample rate without transcoding");
        }
        var settings = new SpeechSettings
        {
            Vercel = new(Voice: " Web voice ", Speed: 1.25, OutputFormat: "wav", Language: "nl"),
            Native = new(Voice: "native voice", Instructions: "Read calmly.", Speed: .3, OutputFormat: "mp3", Language: "omit", StreamFormat: "sse"),
            Providers = new() { ["elevenlabs"] = new() { ["style"] = .5, ["use_speaker_boost"] = false, ["model"] = "wrong" },
                ["google"] = new() { ["temperature"] = 1 }, ["deepgram"] = new() { ["sample_rate"] = 24000 } }
        };
        var endpoint = "api/speech";
        var replyType = "application/json";
        const string batchUsage = """{"provider_count":7,"details":[false,null]}""";
        const string streamUsage = """{"outputTokens":7,"raw":{"provider_units":21}}""";
        var replyBody = $$"""{"audio":{"base64":"AQID","mediaType":"audio/wav","format":"wav"},"response":{"timestamp":"2026-12-01T00:00:00Z"},"providerMetadata":{"gateway":{"cost":0} },"usage":{{batchUsage}},"warnings":[{"type":"unsupported","feature":"language"},"warn","warn"]}""";
        long? declaredLength = null;
        JsonElement sent = default;
        ApiAccess? authorization = null;
        var accepts = "";
        using var http = new HttpClient(new Handler(async (request, ct) =>
        {
            Check(request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/gateway/" + endpoint
                && request.Headers.CacheControl?.NoStore == true, "correct base URL, route and method");
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            sent = json.RootElement.Clone();
            accepts = request.Headers.Accept.ToString();
            var content = new ByteArrayContent(Encoding.UTF8.GetBytes(replyBody)) { Headers = { ContentType = new MediaTypeHeaderValue(replyType) } };
            if (declaredLength is { } size) content.Headers.ContentLength = size;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }));
        var api = new StreaikApi(http, new("https://gateway.example.test/gateway/"), (_, access, _) =>
        { authorization = access; return ValueTask.CompletedTask; });
        var preview = new List<SpeechChunk>();
        var batch = await api.GenerateSpeechAsync(Model, " Hello. ", settings, token, preview.Add);
        Check(authorization is { Operation: ApiOperation.Speech, Provider: "elevenlabs" } && authorization.Item == Model, "Gateway authorization uses the selected provider");
        Check(accepts == "application/json" && sent.GetProperty("model").ValueEquals(Model.Id) && sent.GetProperty("text").ValueEquals("Hello.")
            && sent.GetProperty("outputFormat").ValueEquals("wav") && sent.GetProperty("voice").ValueEquals("Web voice")
            && sent.GetProperty("language").ValueEquals("nl") && !sent.TryGetProperty("input", out _), "buffered Vercel body");
        var providers = sent.GetProperty("providerOptions");
        var eleven = providers.GetProperty("elevenlabs").GetProperty("voice_settings");
        Check(providers.EnumerateObject().Count() == 1 && eleven.GetProperty("style").GetDouble() == .5
            && !eleven.GetProperty("use_speaker_boost").GetBoolean() && !eleven.TryGetProperty("model", out _), "only selected provider, correct nesting and explicit false");
        Check(preview.Count == 0 && batch.Bytes.SequenceEqual(new byte[] { 1, 2, 3 }) && batch.MediaType == "audio/wav"
            && batch.Timestamp == DateTimeOffset.Parse("2026-12-01T00:00:00Z") && batch.Warnings.Count == 2 && batch.GatewayCost == 0,
            "buffered metadata preserves a reported zero cost, warnings and decoded audio");
        replyBody = replyBody.Replace("\"cost\":0", "\"cost\":-1", StringComparison.Ordinal);
        Check((await api.GenerateSpeechAsync(Model, "Invalid cost", settings, token)).GatewayCost is null, "invalid costs are not prices");

        var pyai = Model with { Id = "pyai/pyai-speak/stock_fixture" };
        var speak = await api.GenerateSpeechAsync(pyai, "Hello", new SpeechSettings
        {
            Route = SpeechRoute.ApiSpeech, Providers = new() { ["pyai"] = new() { ["emotion"] = "happy" } }
        }, token);
        Check(authorization is { Operation: ApiOperation.Speech, Provider: "pyai" } && authorization.Item == pyai
            && sent.GetProperty("model").ValueEquals(pyai.Id) && sent.GetProperty("providerOptions").GetProperty("pyai").GetProperty("emotion").ValueEquals("happy")
            && speak.Bytes.SequenceEqual(new byte[] { 1, 2, 3 }), "PyAI voice catalog model uses the existing HTTP speech flow");
        using var pyaiPcm = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([1, 0, 3, 0]) { Headers = { ContentType = new MediaTypeHeaderValue("audio/pcm") } }
        };
        var pyaiWave = await SpeechWire.ReadAsync(pyaiPcm, SpeechRoute.AudioSpeech, "pyai", "pcm", null, token, pyai.Id, 22050);
        Check(pyaiWave.MediaType == "audio/wav" && pyaiWave.OriginalAudioOffset == 44
            && BinaryPrimitives.ReadInt32LittleEndian(pyaiWave.Bytes.AsSpan(24)) == 22050
            && pyaiWave.Bytes.AsSpan(44).SequenceEqual(new byte[] { 1, 0, 3, 0 }), "PyAI PCM playback preserves the native samples and sample rate");

        endpoint = "api/speech/stream";
        replyType = "text/event-stream";
        replyBody = ": heartbeat\r\n\r\ndata: {\"type\":\"stream-start\",\"warnings\":[\"notice\"]}\r\n\r\n"
            + "event: audio\r\ndata: {\"audio\":\"AQ==\",\r\ndata: \"audioFormat\":{\"type\":\"pcm16\",\"rate\":16000}}\r\n\r\n"
            + "data: {\"type\":\"audio\",\"audio\":\"AgME\",\"audioFormat\":{\"type\":\"pcm16\"}}\r\n\r\n"
            + $$"""data: {"type":"finish","providerMetadata":{"gateway":{"cost":0.00125} },"usage":{{streamUsage}}}""" + "\r\n\r\n";
        var streamedSettings = settings with { Route = SpeechRoute.ApiStream };
        var pcm = await api.GenerateSpeechAsync(Model, "Stream", streamedSettings, token, preview.Add);
        Check(accepts == "text/event-stream" && sent.GetProperty("text")[0].GetProperty("type").ValueEquals("text")
            && sent.GetProperty("text")[0].GetProperty("text").ValueEquals("Stream") && sent.GetProperty("outputFormat").GetProperty("type").ValueEquals("wav"), "Vercel streaming request shape");
        Check(preview.Count == 2 && preview.All(chunk => chunk.PcmRate == 16000) && pcm.MediaType == "audio/wav" && pcm.Warnings.SequenceEqual(["notice"]) && pcm.GatewayCost == 0.00125m
            && BinaryPrimitives.ReadInt32LittleEndian(pcm.Bytes.AsSpan(24)) == 16000 && pcm.Bytes[44..].SequenceEqual(new byte[] { 1, 2, 3, 4 }), "SSE assembly and playable PCM container");
        PreviewChecks(pcm.Bytes);
        using (var stop = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            try
            {
                await api.GenerateSpeechAsync(Model, "Stop", streamedSettings, stop.Token, _ => stop.Cancel());
                throw new InvalidOperationException("Speech: a canceled stream returned a clip.");
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
        replyBody = replyBody[..replyBody.IndexOf("data: {\"type\":\"finish\"", StringComparison.Ordinal)];
        await Fails(() => api.GenerateSpeechAsync(Model, "Incomplete", streamedSettings, token), "truncated Vercel stream must not return a partial clip");

        endpoint = "v1/audio/speech";
        replyBody = "data: {\"type\":\"speech.audio.delta\",\"audio\":\"AQID\"}\n\nevent: speech.audio.done\ndata: {}\n\n";
        var native = settings with { Route = SpeechRoute.AudioSpeech };
        var sse = await api.GenerateSpeechAsync(Model, "Native", native, token);
        Check(sent.GetProperty("input").ValueEquals("Native") && sent.GetProperty("response_format").ValueEquals("mp3")
            && sent.GetProperty("stream_format").ValueEquals("sse") && sent.GetProperty("voice").ValueEquals("native voice")
            && sent.GetProperty("voice_settings").GetProperty("style").GetDouble() == .5 && !sent.TryGetProperty("language", out _)
            && !sent.TryGetProperty("providerOptions", out _) && !sent.TryGetProperty("text", out _), "native request fields and top-level provider extensions");
        Check(accepts.Contains("text/event-stream", StringComparison.Ordinal) && sse.Bytes.SequenceEqual(new byte[] { 1, 2, 3 }) && sse.GatewayCost is null,
            "native SSE response does not imply a price");
        replyBody = "event: error\ndata: {}\n\n";
        await Fails(() => api.GenerateSpeechAsync(Model, "Error", native, token), "native SSE error is not an audio clip");
        replyType = "audio/mpeg";
        replyBody = "fixture";
        var bytes = await api.GenerateSpeechAsync(Model, "Binary", native with { Native = native.Native with { StreamFormat = "audio" } }, token);
        Check(sent.GetProperty("stream_format").ValueEquals("audio") && !accepts.Contains("text/event-stream", StringComparison.Ordinal)
            && bytes.MediaType == "audio/mpeg" && bytes.Bytes.SequenceEqual("fixture"u8.ToArray()), "native binary response");
        declaredLength = SpeechRoutes.MaxAudioBytes + 1;
        await Fails(() => api.GenerateSpeechAsync(Model, "Too large", native, token), "reject oversized binary audio before reading");
        declaredLength = null;
        replyType = "text/html";
        await Fails(() => api.GenerateSpeechAsync(Model, "Unexpected", native, token), "reject non-audio content");

        var folder = Path.Combine(Path.GetTempPath(), "streaik-speech-checks-" + Guid.NewGuid().ToString("N"));
        try
        {
            var local = new LocalState(folder);
            local.SaveSpeechSettings("a", native);
            var stored = local.ReadSpeechSettings("a");
            Check(stored.Route == SpeechRoute.AudioSpeech && stored.Native.StreamFormat == "sse" && stored.Vercel.Language == "nl"
                && local.ReadSpeechSettings("b").Route == SpeechRoute.Automatic, "profile settings, independent forms and default route");
            var path = Directory.GetFiles(folder, "*.json", SearchOption.AllDirectories).Single();
            var legacy = JsonNode.Parse(await File.ReadAllTextAsync(path, token))!.AsObject();
            legacy.Remove("routePreferenceVersion");
            await File.WriteAllTextAsync(path, legacy.ToJsonString(), token);
            Check(local.ReadSpeechSettings("a").Route == SpeechRoute.AudioSpeech, "legacy nondefault route survives migration");
            legacy["route"] = "ApiSpeech";
            await File.WriteAllTextAsync(path, legacy.ToJsonString(), token);
            var migrated = local.ReadSpeechSettings("a");
            Check(migrated.Route == SpeechRoute.Automatic && migrated.Native.StreamFormat == "sse", "legacy batch becomes automatic without discarding settings");
            local.SaveSpeechSettings("a", migrated with { Route = SpeechRoute.ApiSpeech });
            Check(local.ReadSpeechSettings("a").Route == SpeechRoute.ApiSpeech, "new explicit batch override survives reload");
            var library = local.SpeechLibrary("a");
            var clip = SpeechClip.Create(" Hello \n world ", Model.Id, pcm);
            await library.SaveAsync(clip, pcm.Bytes, token);
            var reopened = (await library.ListAsync(token)).Single();
            Check(clip.Title == "Hello world" && clip.TextPreview == "Hello \n world" && clip.GatewayCost == 0.00125m
                && clip.Extension == ".wav" && reopened with { SpeechResponse = null } == clip with { SpeechResponse = null }
                && reopened.SpeechResponse is { } saved && !saved.GetProperty("audio").TryGetProperty("base64", out _)
                && saved.GetProperty("usage").GetRawText() == streamUsage
                && reopened.CompleteResult(pcm.Bytes)["audio"]!["base64"]!.GetValue<string>() == Convert.ToBase64String(pcm.Bytes)
                && (await File.ReadAllBytesAsync(library.AudioPath(clip), token)).SequenceEqual(pcm.Bytes)
                && (await local.SpeechLibrary("b").ListAsync(token)).Count == 0, "clip metadata/bytes and history isolation");
            library.Remove(clip.Id);
            Check((await library.ListAsync(token)).Count == 0, "remove clip and metadata");

            var retained = SpeechClip.Create("Batch", Model.Id, batch) with { GatewayCost = null };
            await library.SaveAsync(retained, batch.Bytes, token);
            var reopenedBatch = (await library.ListAsync(token)).Single();
            Check(reopenedBatch.DisplayGatewayCost == 0 && reopenedBatch.GatewayCost is null
                && reopenedBatch.SpeechResponse?.GetProperty("usage").GetRawText() == batchUsage,
                "batch usage and retained zero cost survive reload without inventing a stored cost");
            library.Remove(retained.Id);

            var oldClip = new SpeechClip(Guid.NewGuid(), "Legacy snippet", Model.Id, pcm.Timestamp, pcm.MediaType, pcm.Format);
            var prefix = new string('漢', 2047);
            var longClip = SpeechClip.Create(prefix + "🙂 additional speech", Model.Id, pcm);
            await library.SaveAsync(oldClip, pcm.Bytes, token);
            await library.SaveAsync(longClip, pcm.Bytes, token);
            var clips = await library.ListAsync(token);
            var reopenedLegacy = clips.Single(item => item.Id == oldClip.Id);
            Check(reopenedLegacy is { DisplayText: "Legacy snippet", DisplayGatewayCost: null }
                && reopenedLegacy.SpeechResponse is { } legacyResult && !legacyResult.TryGetProperty("usage", out _)
                && clips.Single(item => item.Id == longClip.Id).DisplayText == prefix + "🙂 additional speech"
                && longClip.TextPreview == prefix + "…", "full searchable text and Unicode-safe legacy previews survive reload");
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
    }

    private static async Task CheckGatewaySpeechProvidersAsync(CancellationToken token)
    {
        using var plot = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3, 4]) };
        plot.Content.Headers.ContentType = new("audio/pcm");
        var plotClip = await SpeechWire.ReadAsync(plot, SpeechRoute.AudioSpeech, "plotweaver", null, null, token);
        Check(plotClip.MediaType == "audio/wav" && plotClip.Bytes.Length == 48 && BinaryPrimitives.ReadInt32LittleEndian(plotClip.Bytes.AsSpan(24)) == 24000,
            "PlotWeaver streaming audio is signed 16-bit mono at 24 kHz");
        using var sawtak = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
            "data: {\"type\":\"audio\",\"audio\":\"AQIDBA==\",\"audioFormat\":{\"type\":\"pcm\",\"rate\":44100}}\n\n"
            + "data: {\"type\":\"finish\"}\n\n", Encoding.UTF8, "text/event-stream") };
        var saved = await SpeechWire.ReadAsync(sawtak, SpeechRoute.ApiStream, "sawtakarabi", "pcm", null, token);
        Check(saved.MediaType == "audio/wav" && saved.GatewayCost == null && BinaryPrimitives.ReadInt32LittleEndian(saved.Bytes.AsSpan(24)) == 44100,
            "Sawtak preserves native PCM rate, no guessed cost");
        var unfinished = saved.Bytes.ToArray();
        unfinished.AsSpan(4, 4).Fill(255); unfinished.AsSpan(40, 4).Fill(255);
        using var wav = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(unfinished) };
        wav.Content.Headers.ContentType = new("audio/wav");
        var finalized = await SpeechWire.ReadAsync(wav, SpeechRoute.AudioSpeech, "sawtakarabi", "wav", null, token);
        Check(finalized.Bytes.SequenceEqual(saved.Bytes), "Sawtak finalizes both WAV length fields");
        using var soynade = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(unfinished) };
        soynade.Content.Headers.ContentType = new("audio/wav");
        var oolel = await SpeechWire.ReadAsync(soynade, SpeechRoute.AudioSpeech, "soynade", "wav", null, token);
        Check(oolel.Bytes.SequenceEqual(saved.Bytes) && oolel.GatewayCost is null, "Soynade finalizes streamed WAV without estimating a cost");
        var raya = new CatalogItem("raya/bakbak-tts/m1/mr/voice_001", "Bakbak", null, ["raya"], "speech") { Tags = ["voice"] };
        Check(SpeechRoute.Automatic.Resolve(raya) == SpeechRoute.ApiStream && !raya.SupportsRealtimeSpeech(), "Raya defaults to HTTP streaming");
        var rayaBody = StreaikApi.SpeechBody(raya.Id, "raya", "नमस्कार", new SpeechSettings { Route = SpeechRoute.ApiStream });
        Check((string?)rayaBody["outputFormat"]?["type"] == "pcm", "Raya requests PCM for progressive playback");
        using var rayaResponse = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
            "data: {\"type\":\"audio\",\"audio\":\"AQIDBA==\",\"audioFormat\":{\"type\":\"pcm\",\"rate\":22050}}\n\n"
            + "data: {\"type\":\"finish\"}\n\n", Encoding.UTF8, "text/event-stream") };
        var rayaPreview = new List<SpeechChunk>();
        var rayaClip = await SpeechWire.ReadAsync(rayaResponse, SpeechRoute.ApiStream, "raya", "pcm", rayaPreview.Add, token, raya.Id);
        Check(rayaPreview.Single().PcmRate == 22050 && rayaClip.MediaType == "audio/wav" && rayaClip.GatewayCost is null
            && BinaryPrimitives.ReadInt32LittleEndian(rayaClip.Bytes.AsSpan(24)) == 22050
            && rayaClip.Bytes.AsSpan(44).SequenceEqual(new byte[] { 1, 2, 3, 4 }), "Raya PCM reaches the preview and final WAV without a synthetic cost");
        var open = new CatalogItem("openspeech/inworld-realtime-tts-2/preset", "Ashley", null, ["openspeech"], "speech") { Tags = ["voice"] };
        var voicely = new CatalogItem("voicely/voicely-tts-narration-v1/vly_f02", "Female 02", null, ["voicely"], "speech") { Tags = ["voice"] };
        foreach (var model in new[] { open, voicely })
            Check(SpeechRoute.Automatic.Resolve(model) == SpeechRoute.ApiSpeech && !model.SupportsRealtimeSpeech(), "Both speech catalogs use HTTP only");

        var settings = new SpeechSettings { Route = SpeechRoute.AudioSpeech,
            Providers = new() { ["voicely"] = new() { ["language_code"] = "vly-lang:swedish", ["output_format"] = "ulaw_8000", ["webhook"] = false } } };
        var body = StreaikApi.SpeechBody(voicely.Id, "voicely", "Hello", settings);
        Check((string?)body["model"] == voicely.Id && (string?)body["language_code"] == "vly-lang:swedish"
            && (string?)body["output_format"] == "ulaw_8000" && (bool?)body["webhook"] == false, "Voicely sends native options unchanged");

        using var pcm = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3, 4]) };
        pcm.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("audio/pcm; rate=16000");
        var preview = new List<SpeechChunk>();
        var clip = await SpeechWire.ReadAsync(pcm, SpeechRoute.AudioSpeech, "voicely", null, preview.Add, token, voicely.Id);
        Check(clip.MediaType == "audio/wav" && preview.Single().PcmRate == 16000 && clip.OriginalAudioOffset == 44
            && BinaryPrimitives.ReadInt32LittleEndian(clip.Bytes.AsSpan(24)) == 16000
            && clip.Bytes.AsSpan(44).SequenceEqual(new byte[] { 1, 2, 3, 4 }), "Voicely PCM uses the upstream sample rate and keeps raw bytes");

        const string frames = "data: {\"type\":\"audio\",\"audio\":\"AQID\",\"audioFormat\":{\"type\":\"mulaw\",\"rate\":8000}}\n\n"
            + "data: {\"type\":\"finish\",\"providerMetadata\":{\"voicely\":{\"audioFormat\":\"mulaw\",\"sampleRate\":8000}}}\n\n";
        using var stream = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(frames, Encoding.UTF8, "text/event-stream") };
        var mulaw = await SpeechWire.ReadAsync(stream, SpeechRoute.ApiStream, "voicely", null, null, token, voicely.Id);
        Check(mulaw.MediaType == "audio/wav" && mulaw.OriginalAudioOffset == 58
            && BinaryPrimitives.ReadUInt16LittleEndian(mulaw.Bytes.AsSpan(20)) == 7
            && BinaryPrimitives.ReadInt32LittleEndian(mulaw.Bytes.AsSpan(54)) == 3, "Voicely µ-law uses a WAV wrapper with the original sample count");
    }

    private static void CheckGoogleSpeech()
    {
        const string id = "google/gemini-3.8-flash-tts";
        const string text = """
            [{"type":"user_input","content":[{"type":"text","text":" First ","annotations":[{"type":"speech_metadata","speaker":"Joe","style":"calm"}]},
             {"type":"text","text":"Second","annotations":[{"type":"speech_metadata","speaker":"Jane"}]}]}]
            """;
        var transcript = GoogleSpeechTranscript.Parse(text);
        Check(transcript is not null && transcript.Speakers.SequenceEqual(["Joe", "Jane"]) && transcript.FirstTurn == " First "
            && GoogleSpeechTranscript.Parse("[1,2,3]") is null, "identify native transcript without changing turn text");
        var settings = new SpeechSettings { GoogleSpeakers = [new(" Joe ", "Puck"), new("Jane", "Kore")],
            Providers = new() { ["google"] = new() { ["generation_config"] = new JsonObject { ["temperature"] = 1, ["future"] = new JsonArray(false, 0, null) } } },
            Native = new(Instructions: "Read with energy.") }.Normalized();
        var batch = StreaikApi.SpeechBody(id, "google", text, settings);
        var stream = StreaikApi.SpeechBody(id, "google", text, settings with { Route = SpeechRoute.ApiStream });
        var native = StreaikApi.SpeechBody(id, "google", text, settings with { Route = SpeechRoute.AudioSpeech });
        Check((string?)batch["text"] == text && (string?)stream["text"]?[0]?["text"] == text && (string?)native["input"] == text, "transcript uses the protocol text envelope");
        Check((string?)native["generation_config"]?["speech_config"]?["speakers"]?[0]?["speaker"] == "Joe" &&
            (string?)batch["providerOptions"]?["google"]?["generation_config"]?["speech_config"]?["speakers"]?[1]?["voice"] == "Kore"
            && !native.ContainsKey("instructions"), "speaker names and voices serialize in Google's provider-native shape");
        Check(JsonNode.DeepEquals(native["generation_config"]?["future"], settings.Providers["google"]["generation_config"]?["future"]),
            "native dialogue preserves unrelated generation options");
        var plainOptions = StreaikApi.SpeechBody(id, "google", "Plain speech", settings)["providerOptions"]?["google"]?["generation_config"];
        Check(plainOptions?["speech_config"] is null && (int?)plainOptions?["temperature"] == 1, "speaker settings do not affect plain speech");
        var customized = settings with { GoogleSpeech = new(" voice_custom ", " nl-NL ") };
        foreach (var route in new[] { SpeechRoute.ApiSpeech, SpeechRoute.ApiStream, SpeechRoute.AudioSpeech })
        {
            var plain = StreaikApi.SpeechBody(id, "google", "Plain speech", customized with { Route = route });
            var payload = route == SpeechRoute.AudioSpeech ? plain : plain["providerOptions"]?["google"];
            var speech = payload?["generation_config"]?["speech_config"]?[0];
            Check((string?)speech?["voice"] == "voice_custom" && (string?)speech?["language"] == "nl-NL",
                $"{route} passes through the single speaker's native voice ID and language");
            var dialogue = StreaikApi.SpeechBody(id, "google", text, customized with { Route = route });
            var transcriptPayload = route == SpeechRoute.AudioSpeech ? dialogue : dialogue["providerOptions"]?["google"];
            Check((string?)transcriptPayload?["generation_config"]?["speech_config"]?["speakers"]?[0]?["voice"] == "Puck",
                $"{route} applies speaker assignments independently of the single voice");
        }
        try
        {
            StreaikApi.SpeechBody(id, "google", text, settings with { GoogleSpeakers = [new("Other", "Puck"), new("Jane", "Kore")] });
            throw new InvalidOperationException("Speech: mismatched speaker names were accepted.");
        }
        catch (ClientFailure) { }
    }

    private static void PreviewChecks(byte[] wave)
    {
        var samples = new List<(SpeechPreviewFormat Format, byte[] Bytes, int Frames)>();
        var preview = new SpeechPreviewDecoder((format, bytes, frames) => samples.Add((format, bytes, frames)));
        foreach (var b in wave) Check(preview.Append(new([b], "audio/wav", null)), "incremental WAV decode");
        Check(samples.Sum(sample => sample.Frames) == 2 && samples.All(sample => sample.Format == new SpeechPreviewFormat(16000, 1))
            && samples.SelectMany(sample => sample.Bytes).SequenceEqual(new byte[] { 1, 2, 3, 4 }), "WAV preview sends only aligned samples");
        samples.Clear();
        var frame = new byte[417]; // MPEG-1 layer III, 128 kbps, 44.1 kHz, stereo.
        new byte[] { 0xff, 0xfb, 0x90, 0x00 }.CopyTo(frame, 0);
        preview = new((format, bytes, frames) => samples.Add((format, bytes, frames)));
        Check(preview.Append(new(frame[..100], "audio/mpeg", null)) && samples.Count == 0
            && preview.Append(new(frame[100..], "audio/mpeg", null)) && samples is [{ Frames: 1152 }]
            && samples[0].Format == new SpeechPreviewFormat(44100, 2, 128000), "MP3 preview requires a complete timed frame");
    }

    private static async Task Fails(Func<Task> action, string message)
    {
        try { await action(); }
        catch (ClientFailure) { return; }
        throw new InvalidOperationException("Speech: " + message);
    }

    private static void Check(bool pass, string message) { if (!pass) throw new InvalidOperationException("Speech: " + message); }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
}

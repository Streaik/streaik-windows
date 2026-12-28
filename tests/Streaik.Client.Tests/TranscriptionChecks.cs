using System.Net;
using System.Text;
using System.Text.Json;
using Streaik.Client;

internal static class TranscriptionChecks
{
    private static readonly CatalogItem Whisper = Model("openai/whisper-1");
    private static readonly CatalogItem Gpt = Model("openai/gpt-4o-mini-transcribe");
    private static readonly CatalogItem Diarized = Model("openai/gpt-4o-transcribe-diarize");
    private static readonly CatalogItem Deepgram = Model("deepgram/nova-3") with { Tags = ["realtime"] };
    private static readonly byte[] Audio = [1, 2, 3];

    public static async Task RunAsync(CancellationToken token)
    {
        var native = new TranscriptionSettings { Route = TranscriptionRoute.AudioTranscriptions, Model = Whisper.Id,
            TimestampGranularities = ["word", "ignored", "segment", "word"],
            OpenAI = new() { Language = " nl ", Prompt = " Names ", Temperature = .35, Timestamps = ["word", "segment", "word", "ignored"] } };
        var batch = native with { Route = TranscriptionRoute.ApiTranscriptions };
        var stream = native with { Route = TranscriptionRoute.ApiStream };
        foreach (var route in Enum.GetValues<TranscriptionRoute>())
            Check(new[] { Whisper, Diarized, Gpt, Deepgram, Model("sonexlabs/valmiki") }.All(model => route.SupportsFile(model))
                && !route.SupportsFile(Deepgram with { Type = "audio" }), "file eligibility follows model type, not tags or route");

        ApiAccess? auth = null;
        var endpoint = native.Route.Path();
        var status = HttpStatusCode.OK;
        var responseType = "application/json";
        var responseBody = """
            {"text":"Hello.","language":"nl","duration":1.75,"segments":[{"text":"Hello.","start":0,"end":1.75,"speaker":"a"}],"words":[{"word":"Hello.","start":0,"end":1.75}]}
            """;
        var fields = new List<(string Name, string Value)>();
        var accept = "";
        var sent = default(JsonElement);
        var calls = 0;
        using var http = new HttpClient(new Handler(async (request, ct) =>
        {
            calls++;
            Check(request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/gateway/" + endpoint && request.Headers.CacheControl?.NoStore == true, "request target and no-store");
            accept = request.Headers.Accept.ToString();
            fields.Clear();
            if (request.Content is MultipartFormDataContent multipart)
            {
                foreach (var field in multipart)
                {
                    var header = field.Headers.ContentDisposition!;
                    if (header.Name == "file")
                    {
                        Check(header.FileName?.Trim('"') == "interview.WAV" && field.Headers.ContentType?.MediaType == "audio/wav"
                            && (await field.ReadAsByteArrayAsync(ct)).SequenceEqual(Audio), "native file metadata and bytes");
                    }
                    else fields.Add((header.Name!.Trim('"'), await field.ReadAsStringAsync(ct)));
                }
            }
            else
            {
                using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                sent = document.RootElement.Clone();
            }
            return new HttpResponseMessage(status) { Content = new StringContent(responseBody, Encoding.UTF8, responseType) };
        }));
        var api = new StreaikApi(http, new("https://gateway.example.test/gateway/"), (_, access, _) => { auth = access; return ValueTask.CompletedTask; });
        var transcript = await api.TranscribeAsync(Whisper, "interview.WAV", Audio, native, token);
        Check(auth is { Operation: ApiOperation.Transcription, Provider: "openai" } && auth.Item == Whisper, "selected provider authentication");
        Check(accept == "application/json" && fields.SequenceEqual(new (string, string)[] { ("model", Whisper.Id), ("language", "nl"), ("prompt", "Names"),
            ("temperature", "0.35"), ("response_format", "verbose_json"), ("timestamp_granularities[]", "word"), ("timestamp_granularities[]", "segment") }), "native multipart names, values and repeated timestamps");
        Check(transcript is { Text: "Hello.", Language: "nl", DurationInSeconds: 1.75, Segments: [{ Speaker: "a", StartSecond: 0, EndSecond: 1.75 }] }
            && transcript.Words?.GetArrayLength() == 1, "native verbose JSON");

        foreach (var (format, type, expectedAccept, reply) in new (string, string, string, string)[]
        {
            ("text", "text/plain", "text/plain", "Hello."),
            ("srt", "application/octet-stream", "text/plain", "1\r\n00:00:00,500 --> 00:00:01,750\r\nHello.\r\n\r\n"),
            ("vtt", "text/vtt", "text/vtt", "WEBVTT\n\n00:00.500 --> 00:01.750 align:start\nHello.\n\n")
        })
        {
            responseType = type;
            responseBody = reply;
            var result = await api.TranscribeAsync(Whisper, "interview.WAV", Audio, native with { OpenAI = native.OpenAI with { ResponseFormat = format } }, token);
            Check(accept == expectedAccept && fields.Contains(("response_format", format)) && fields.All(field => field.Name != "timestamp_granularities[]"), "requested native text/subtitle formats");
            Check(result.Text == "Hello." && (format == "text" ? result.Segments.Length == 0
                : result.Segments is [{ StartSecond: .5, EndSecond: 1.75 }] && result.SubtitleFormat == format && result.SubtitleText == reply), "native text/subtitle response and lossless export");
        }

        endpoint = batch.Route.Path();
        responseType = "application/json";
        responseBody = """{"text":"Done","durationInSeconds":3,"segments":[{"text":"Done","startSecond":1,"endSecond":3,"speaker":"unsupported"}],"providerMetadata":{"openai":{"segments":[{"text":"Done","start":1,"end":3,"speaker":"A"}]}}}""";
        transcript = await api.TranscribeAsync(Whisper, "interview.WAV", Audio, batch, token);
        var options = sent.GetProperty("providerOptions").GetProperty("openai");
        Check(accept == "application/json" && sent.GetProperty("audio").ValueEquals("AQID") && sent.GetProperty("mediaType").ValueEquals("audio/wav")
            && !sent.TryGetProperty("inputAudioFormat", out _) && !sent.TryGetProperty("language", out _)
            && sent.GetProperty("timestampGranularities").EnumerateArray().Select(value => value.GetString()).SequenceEqual(["word", "segment"])
            && options.GetProperty("language").ValueEquals("nl") && options.GetProperty("timestamp_granularities[]").ValueEquals("word")
            && !options.TryGetProperty("response_format", out _), "Vercel batch shape and single timestamp value");
        Check(transcript is { Text: "Done", DurationInSeconds: 3, Segments: [{ Speaker: "A", StartSecond: 1, EndSecond: 3 }] }, "Vercel diarization metadata");
        await api.TranscribeAsync(Diarized, "interview.WAV", Audio, batch, token);
        options = sent.GetProperty("providerOptions").GetProperty("openai");
        Check(options.GetProperty("chunking_strategy").ValueEquals("auto") && !options.TryGetProperty("prompt", out _) && !options.TryGetProperty("temperature", out _), "diarized model only receives supported fields");
        await api.TranscribeAsync(Deepgram, "interview.WAV", Audio, batch, token);
        Check(auth?.Provider == "deepgram" && !sent.TryGetProperty("providerOptions", out _), "OpenAI options do not leak to other providers");
        responseBody = """{"text":"Valmiki transcript","durationInSeconds":2.5,"segments":[],"providerMetadata":{"sonexlabs":{"request_id":"fixture","seconds_billed":0}}}""";
        var valmiki = Model("sonexlabs/valmiki");
        var sonex = await api.TranscribeAsync(valmiki, "interview.WAV", Audio, batch, token);
        Check(auth is { Operation: ApiOperation.Transcription, Provider: "sonexlabs" } && auth.Item == valmiki
            && sent.GetProperty("model").ValueEquals(valmiki.Id) && !sent.TryGetProperty("providerOptions", out _)
            && sonex is { Text: "Valmiki transcript", DurationInSeconds: 2.5 }, "catalog-driven SonexLabs transcription over the common gateway route");

        var hear = Model("pyai/pyai-hear");
        responseBody = """{"text":"PyAI transcript","durationInSeconds":2.5,"segments":[],"providerMetadata":{"pyai":{"words":[{"word":"PyAI"}]}}}""";
        var pyai = await api.TranscribeAsync(hear, "interview.WAV", Audio, batch, token);
        Check(auth is { Operation: ApiOperation.Transcription, Provider: "pyai" } && auth.Item == hear
            && sent.GetProperty("model").ValueEquals(hear.Id) && !sent.TryGetProperty("providerOptions", out _)
            && pyai.Text == "PyAI transcript" && pyai.ProviderMetadata?.GetProperty("pyai").GetProperty("words")[0].GetProperty("word").ValueEquals("PyAI") == true,
            "PyAI Hear batch preserves the existing transcript contract and provider metadata");

        var whissle = Model("whissle/stt");
        responseBody = """{"text":"Hi","providerMetadata":{"whissle":{"duration_seconds":2,"diarized":true,"warnings":["test"],"segments":[{"text":"Hi","start":0,"end":2,"speaker":0}]}}}""";
        var whissleBatch = await api.TranscribeAsync(whissle, "interview.WAV", Audio, batch, token);
        Check(auth is { Operation: ApiOperation.Transcription, Provider: "whissle" } && auth.Item == whissle
            && whissleBatch is { DurationInSeconds: 2, Segments: [{ Speaker: "0" }] }
            && whissleBatch.ProviderMetadata?.GetProperty("whissle").GetProperty("warnings")[0].ValueEquals("test") == true, "Whissle batch preserves diarization and metadata");
        endpoint = native.Route.Path();
        responseBody = """{"text":"Hi","duration_seconds":2,"diarized":false,"segments":[{"text":"Hi","start":0,"end":2,"speaker":0}]}""";
        var whissleNative = await api.TranscribeAsync(whissle, "interview.WAV", Audio, native, token);
        Check(whissleNative is { DurationInSeconds: 2, Segments: [{ Speaker: null }] }, "Whissle native keeps timing without presenting failed diarization as a speaker");

        var cohere = Model("cohere/cohere-transcribe-2.0-nano");
        var cohereSettings = native with { ByProvider = new()
        {
            ["cohere"] = System.Text.Json.Nodes.JsonNode.Parse("""
                {"language":"auto","temperature":0,"response_format":"verbose_json","timestamp_granularities":["word"],"transcript_mode":"clean"}
                """)!.AsObject()
        } };
        responseBody = """{"text":"Hi","language":"auto","duration":1.25,"segments":[],"words":[{"word":"Hi","start":0,"end":0.25}]}""";
        var cohereNative = await api.TranscribeAsync(cohere, "interview.WAV", Audio, cohereSettings, token);
        Check(fields.Contains(("language", "auto")) && fields.Contains(("temperature", "0")) && fields.Contains(("response_format", "verbose_json"))
            && fields.Contains(("timestamp_granularities", "word")) && fields.Contains(("transcript_mode", "clean"))
            && cohereNative.Words?[0].GetProperty("word").ValueEquals("Hi") == true, "Cohere native form fields and word timings");
        await api.TranscribeAsync(Model("cohere/cohere-transcribe-03-2026"), "interview.WAV", Audio, native, token);
        Check(fields.All(field => field.Name != "response_format"), "Cohere legacy file transcription does not request verbose JSON by default");
        endpoint = batch.Route.Path();
        responseBody = """{"text":"Hi","durationInSeconds":1.25,"segments":[],"words":[{"text":"Hi","startSecond":0,"endSecond":0.25}]}""";
        var cohereBatch = await api.TranscribeAsync(cohere, "interview.WAV", Audio, cohereSettings with { Route = batch.Route }, token);
        var cohereOptions = sent.GetProperty("providerOptions").GetProperty("cohere");
        Check(cohereOptions.GetProperty("response_format").ValueEquals("verbose_json") && cohereOptions.GetProperty("transcript_mode").ValueEquals("clean")
            && cohereOptions.GetProperty("timestamp_granularities")[0].ValueEquals("word") && sent.GetProperty("timestampGranularities")[0].ValueEquals("word")
            && cohereBatch.Words?[0].GetProperty("endSecond").GetDouble() == 0.25, "Cohere Vercel batch passes the native settings and the shared timestamp preference");

        endpoint = stream.Route.Path();
        responseType = "text/event-stream";
        responseBody = ": heartbeat\r\n\r\ndata: {\"type\":\"transcript-delta\",\r\ndata: \"delta\":\"One\"}\r\n\r\n"
            + "data: {\"type\":\"transcript-delta\",\"delta\":\" two\"}\n\nevent: finish\ndata: "
            + """{"text":"One two.","words":[{"text":"One","startSecond":0,"endSecond":0.5}],"usage":{"type":"duration","counter":{"reported_seconds":0,"extra":[true,null]}},"providerMetadata":{"gateway":{"cost":0}}}""" + "\n\n";
        var previews = new List<string>();
        transcript = await api.TranscribeAsync(Gpt, "interview.WAV", Audio, stream, token, new InlineProgress(previews.Add));
        Check(accept == "text/event-stream" && sent.GetProperty("inputAudioFormat").GetProperty("type").ValueEquals("audio/wav") && !sent.TryGetProperty("mediaType", out _)
            && !sent.TryGetProperty("timestampGranularities", out _)
            && !sent.GetProperty("providerOptions").GetProperty("openai").TryGetProperty("timestamp_granularities[]", out _), "Vercel file SSE request");
        Check(previews.SequenceEqual(["One", "One two"]) && transcript.Text == "One two.", "Vercel SSE preview and authoritative final");
        Check(transcript.Words?[0].GetProperty("text").ValueEquals("One") == true
            && transcript.Usage?.GetProperty("counter").GetProperty("extra")[1].ValueKind == JsonValueKind.Null && transcript.GatewayCost == 0,
            "Final event keeps words, nested provider usage, and an explicit zero cost");
        using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            try
            {
                await api.TranscribeAsync(Gpt, "interview.WAV", Audio, stream, cancel.Token, new InlineProgress(_ => cancel.Cancel()));
                throw new InvalidOperationException("Transcription: canceled stream returned a result.");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        }
        responseBody = "data: {\"type\":\"transcript-delta\",\"delta\":\"partial only\"}\n\ndata: [DONE]\n\n";
        await Fails(() => api.TranscribeAsync(Gpt, "interview.WAV", Audio, stream, token), "stream without terminal result");
        responseBody = "event: error\ndata: {}\n\n";
        await Fails(() => api.TranscribeAsync(Gpt, "interview.WAV", Audio, stream, token), "stream error frame");
        endpoint = native.Route.Path();
        responseBody = "data: {\"type\":\"transcript.text.delta\",\"delta\":\"native\"}\n\ndata: {\"type\":\"transcript.text.done\",\"text\":\"native\"}\n\n";
        Check((await api.TranscribeAsync(Gpt, "interview.WAV", Audio, native, token)).Text == "native", "OpenAI-compatible SSE result");
        endpoint = stream.Route.Path();
        status = HttpStatusCode.BadRequest;
        responseType = "application/json";
        responseBody = """{"error":{"message":"This model does not accept uploaded audio."}}""";
        try
        {
            await api.TranscribeAsync(Whisper, "interview.WAV", Audio, stream, token);
            throw new InvalidOperationException("Transcription: an unsupported upload returned a result.");
        }
        catch (ClientFailure error)
        { Check(error.StatusCode == status && sent.GetProperty("model").ValueEquals(Whisper.Id), "gateway rejection for an uploaded file instead of a client tag gate"); }
        var previous = calls;
        await Fails(() => api.TranscribeAsync(Whisper with { Type = "audio" }, "interview.WAV", Audio, stream, token), "non-transcription type");
        await Fails(() => api.TranscribeAsync(Gpt, "interview.txt", Audio, stream, token), "invalid extension");
        await Fails(() => api.TranscribeAsync(Gpt, "interview.WAV", new byte[stream.Route.UploadLimit() + 1], stream, token), "upload limit");
        Check(calls == previous, "validation occurs before any request");

        var folder = Path.Combine(Path.GetTempPath(), "streaik-transcription-checks-" + Guid.NewGuid().ToString("N"));
        try
        {
            var state = new LocalState(folder);
            state.SaveTranscriptionSettings("first", native);
            var loaded = state.ReadTranscriptionSettings("first");
            Check(loaded.Route == native.Route && loaded.Model == Whisper.Id && loaded.OpenAI.Language == "nl"
                && loaded.OpenAI.Timestamps.SequenceEqual(["word", "segment"]) && loaded.TimestampGranularities.SequenceEqual(["word", "segment"])
                && state.ReadTranscriptionSettings("second") is { Model: null, TimestampGranularities.Length: 0 }, "profile-scoped preferences");
            var id = Guid.NewGuid();
            var library = state.TranscriptionLibrary("first");
            await library.SaveAsync(new(id, Gpt.Id, "interview.WAV", DateTimeOffset.UtcNow, transcript), token);
            Check((await state.TranscriptionLibrary("first").ListAsync(token)).Single() is { Transcript.Text: "One two." } item && item.Id == id
                && JsonElement.DeepEquals(item.Transcript.Usage!.Value, transcript.Usage!.Value)
                && JsonElement.DeepEquals(item.Transcript.Words!.Value, transcript.Words!.Value)
                && (await state.TranscriptionLibrary("second").ListAsync(token)).Count == 0, "transcript-only profile library");
            library.Delete(id);
            Check((await library.ListAsync(token)).Count == 0, "delete persisted transcript");
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
    }

    private static CatalogItem Model(string id) => new(id, id, null, [id.Split('/')[0]], "transcription");
    private static void Check(bool condition, string what) { if (!condition) throw new InvalidOperationException($"Transcription: {what}."); }
    private static async Task Fails(Func<Task> call, string what)
    {
        try { await call(); }
        catch (ClientFailure) { return; }
        throw new InvalidOperationException($"Transcription: should reject {what}.");
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request, token);
    }

    private sealed class InlineProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }
}

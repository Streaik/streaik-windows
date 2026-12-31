using System.Net;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Streaik.Client;

internal static class RealtimeTranscriptionChecks
{
    private static readonly CatalogItem OpenAI = Model("openai/gpt-live-transcribe");
    private static readonly CatalogItem Whisper = Model("openai/gpt-realtime-whisper-2026-10-01");
    private static readonly CatalogItem Google = Model("google/gemini-3.5-transcribe-live");
    private static readonly CatalogItem GoogleLive1 = Model("google/gemini-transcribe-live-1") with
        { Pricing = JsonSerializer.SerializeToElement(new { input = "0.0000025", output = "0.000015" }) };
    private static readonly CatalogItem Mistral = Model("mistral/voxtral-mini-transcribe-realtime-3-0");
    private const string GoogleUrl = "wss://generativelanguage.googleapis.com/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContentConstrained";
    private const string MistralUrl = "wss://api.mistral.ai/v1/audio/transcriptions/realtime?model=voxtral-mini-transcribe-realtime-3-0";
    private const string MistralReady = """{"type":"session.updated","session":{"audio_format":{"encoding":"pcm_s16le","sample_rate":16000},"target_streaming_delay_ms":480}}""";

    public static async Task RunAsync(CancellationToken token, bool validateForms = false)
    {
        if (!validateForms) await AddisAsync(token);
        Check(new[] { OpenAI, Whisper, Google, GoogleLive1, Mistral, Model("mistral/voxtral-mini-transcribe-realtime-2602"),
            Model("mistral/voxtral-mini-transcribe-realtime-3") }.All(model => model.SupportsRealtime()), "known tagged model families");
        Check(Enum.GetValues<TranscriptionRoute>().All(route => route.SupportsFile(GoogleLive1))
            && TranscriptionRoute.ApiTranscriptions.SupportsFile(Model("google/gemini-transcribe-1") with { Tags = [] }), "Google file and microphone model eligibility");
        var fileOnly = Model("openai/gpt-transcribe");
        Check(!fileOnly.SupportsRealtime() && Enum.GetValues<TranscriptionRoute>().All(route => route.SupportsFile(fileOnly)), "GPT Transcribe stays file-only");
        var kitten = Model("kittenml/kitten-asr-pro-enhanced");
        Check(!kitten.SupportsRealtime() && !RealtimeTranscriptionModels.SupportsChatTurns(kitten)
            && Enum.GetValues<TranscriptionRoute>().All(route => route.SupportsFile(kitten)), "KittenML is HTTP-only on Windows");
        Check(!Model("openai/gpt-live-transcribe-latest").SupportsRealtime() && !Model("openai/gpt-realtime-2-transcribe").SupportsRealtime()
            && !Model("google/gemini-3.1-flash-live-preview").SupportsRealtime() && !Model("deepgram/nova-1").SupportsRealtime()
            && !(OpenAI with { Tags = [] }).SupportsRealtime() && !(OpenAI with { Type = "audio" }).SupportsRealtime(), "realtime gates on type, tag and supported protocol");

        await CredentialsAsync(token, validateForms);
        await VatisAsync(token);
        await MeetWaveAsync();
        await VoiceLabAndDuudlagaAsync(token);
        await MeetWaveReconnectAsync(token);
        var native = JsonNode.Parse("""{"inputAudioTranscription":{"languageCodes":["nl-NL"],"mode":"SMART","sourceText":"Sample","future":[0,false,null]}}""")!.AsObject();
        var settings = new TranscriptionSettings { LiveOptions = new() { [Google.Id] = native } };
        var configured = new RealtimeTranscriptionRequest(Google, "google", null, native: settings.LiveDraft(Google));
        Check(JsonNode.DeepEquals(native["inputAudioTranscription"], configured.GoogleSetup()["inputAudioTranscription"]), "Google native form must preserve edited options in the socket setup");
        Check(JsonNode.DeepEquals(native["inputAudioTranscription"], configured.Body()["sessionConfig"]?["providerOptions"]?["google"]?["bidiGenerateContentSetup"]?["inputAudioTranscription"]),
            "Google credential request and socket setup use the same native draft");
        await OpenAIAsync(token);
        await MorphAsync(manual: true, token);
        await MorphAsync(manual: false, token);
        await MorphStopWithoutCommitAsync(token);
        await GoogleAsync(Google, false, token);
        await GoogleAsync(GoogleLive1, true, token);
        await GoogleAsync(GoogleLive1, false, token);
        await MistralAsync(token);
        await VoiceMakerAsync(token);
        await NativePcmAsync(token);
        await TicketedBinaryAsync(token);
        await AbandonAsync(token);
        await StreamingSttChecks.RunAsync(token);
    }

    private static async Task CredentialsAsync(CancellationToken token, bool validateForms)
    {
        ApiAccess? auth = null;
        string? path = null;
        var reply = "";
        var body = default(JsonElement);
        using var http = new HttpClient(new Handler(async (request, ct) =>
        {
            Check(request.Method == HttpMethod.Post && request.Headers.CacheControl?.NoStore == true
                && request.Headers.Accept.ToString() == "application/json", "credential request headers");
            path = request.RequestUri?.AbsolutePath;
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            body = doc.RootElement.Clone();
            return new(HttpStatusCode.OK) { Content = new StringContent(reply, Encoding.UTF8, "application/json") };
        }));
        var api = new StreaikApi(http, new("https://gateway.example.test/base/"), (_, access, _) => { auth = access; return ValueTask.CompletedTask; });
        var expiry = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 120;
        reply = $$"""{"value":"ek_fixture","expires_at":{{expiry}}}""";
        var target = await Fetch(OpenAI, " nl ");
        var session = body.GetProperty("session");
        var input = session.GetProperty("audio").GetProperty("input");
        var transcription = input.GetProperty("transcription");
        Check(path == "/base/v1/realtime/client_secrets" && session.GetProperty("type").ValueEquals("transcription")
            && transcription.GetProperty("model").ValueEquals(OpenAI.Id) && transcription.GetProperty("languages")[0].ValueEquals("nl")
            && input.GetProperty("turn_detection").ValueKind == JsonValueKind.Null && input.GetProperty("format").GetProperty("rate").GetInt32() == 24000,
            "OpenAI secret binds transcription and PCM24k");
        Check(target.Uri.AbsoluteUri == "wss://api.openai.com/v1/realtime?intent=transcription"
            && target.Subprotocols.SequenceEqual(["realtime", "openai-insecure-api-key.ek_fixture"]), "OpenAI socket authentication");
        if (validateForms)
            ProviderFormSchemas.AssertOutput("openai", "transcription", OpenAI.Id,
                new { audio = new { input = new { transcription = new { languages = transcription.GetProperty("languages") } } } },
                route: "websocket", tags: OpenAI.Tags);
        await Fetch(Whisper, "nl");
        Check(body.GetProperty("session").GetProperty("audio").GetProperty("input").GetProperty("transcription").GetProperty("language").ValueEquals("nl"),
            "Whisper language is scalar");

        const string morphSecret = "ek_0123456789abcdef0123456789abcdef";
        foreach (var id in new[] { "morph-transcribe-live", "morph-transcribe" })
        {
            var morph = Model("morph/" + id);
            var draft = JsonNode.Parse(id.EndsWith("-live", StringComparison.Ordinal)
                ? """{"audio":{"input":{"format":{"rate":16000},"transcription":{"language":"nl-NL","chunk_ms":320},"turn_detection":{"type":"server_vad","threshold":0.7}}}}"""
                : """{"audio":{"input":{"format":{"rate":16000},"transcription":{"language":null,"style":"clean","keyterms":["Morph"]},"turn_detection":null}}}""")!.AsObject();
            var morphConfig = new RealtimeTranscriptionRequest(morph, "morph", "en", native: draft);
            reply = $$"""{"value":"{{morphSecret}}","expires_at":{{expiry}},"url":"wss://untrusted.invalid/"}""";
            target = await api.RequestRealtimeTargetAsync(morph, morphConfig, token);
            Check(path == "/base/v1/realtime/client_secrets" && auth?.Provider == "morph" && auth.Item == morph
                && morph.SupportsRealtime() && !Model("morph/morph-transcribe/translate").SupportsRealtime(), "Morph uses the same broker with model-scoped authentication");
            Check(target.Uri.AbsoluteUri == "wss://api.morphllm.com/v1/realtime?intent=transcription&model=" + id
                && target.Subprotocols.SequenceEqual(["realtime", "openai-insecure-api-key." + morphSecret]) && target.Bearer is null,
                "Morph ignores supplied destinations and only sends its ephemeral credential");
            var wire = body.GetProperty("session").GetProperty("audio").GetProperty("input");
            var actual = JsonNode.Parse(wire.GetRawText())!.AsObject();
            var actualOptions = actual["transcription"]!.AsObject();
            Check(actualOptions["model"]?.GetValue<string>() == morph.Id && actual["format"]?["rate"]?.GetValue<int>() == 16000, "Morph keeps the requested PCM rate");
            actualOptions.Remove("model");
            actual["format"]!.AsObject().Remove("type");
            Check(JsonNode.DeepEquals(actual, draft["audio"]!["input"]), "Morph retains the complete native settings");
            if (validateForms) ProviderFormSchemas.AssertOutput("morph", "transcription", morph.Id, draft, route: "websocket", tags: morph.Tags);
            reply = $$"""{"value":"{{morphSecret}}","expires_at":1}""";
            await Fails(() => api.RequestRealtimeTargetAsync(morph, morphConfig, token), "expired Morph secret");
        }

        reply = $$"""{"url":"{{GoogleUrl}}","token":"auth_tokens/test+value=","expiresAt":{{expiry}}}""";
        target = await Fetch(Google, "nl-NL");
        var config = Options("google");
        var setup = config.GetProperty("bidiGenerateContentSetup");
        Check(path == "/base/api/realtime/token/" + Google.Id && config.GetProperty("uses").GetInt32() == 1
            && setup.GetProperty("model").ValueEquals("models/gemini-3.5-transcribe-live")
            && setup.GetProperty("generationConfig").GetProperty("responseModalities")[0].ValueEquals("TEXT")
            && setup.GetProperty("inputAudioTranscription").GetProperty("mode").ValueEquals("VERBATIM")
            && setup.GetProperty("inputAudioTranscription").GetProperty("languageCodes")[0].ValueEquals("nl-NL"), "Google single use setup");
        Check(target.Uri.Query == "?access_token=auth_tokens%2Ftest%2Bvalue%3D" && target.Subprotocols.Length == 0, "Google access token is encoded");
        reply = $$"""{"url":"{{GoogleUrl}}?unexpected=true","token":"private","expiresAt":{{expiry}}}""";
        await Fails(() => Fetch(Google, null), "Google validates the exact destination");

        reply = $$"""{"url":"{{MistralUrl}}","token":"rt_fixture","expiresAt":{{expiry}}}""";
        target = await Fetch(Mistral, null);
        Check(path == "/base/api/realtime/token/" + Mistral.Id && Options("mistral").GetProperty("ttl_seconds").GetInt32() == 60
            && target.Uri.AbsoluteUri == MistralUrl && target.Subprotocols.SequenceEqual(["realtime", "rt_fixture"]), "Mistral model-specific socket and token");
        reply = reply.Replace("realtime-3-0", "realtime-2602", StringComparison.Ordinal);
        await Fails(() => Fetch(Mistral, null), "Mistral rejects another model's socket");
        reply = $$"""{"url":"{{MistralUrl}}","token":"rt_fixture","expiresAt":1}""";
        await Fails(() => Fetch(Mistral, null), "expired token");
        reply = $$"""{"url":"{{MistralUrl}}","token":"rt_invalid,token","expiresAt":{{expiry}}}""";
        await Fails(() => Fetch(Mistral, null), "invalid subprotocol token");

        JsonElement Options(string provider) => body.GetProperty("sessionConfig").GetProperty("providerOptions").GetProperty(provider);

        async Task<RealtimeSocketTarget> Fetch(CatalogItem model, string? language)
        {
            var request = Request(model, language);
            var result = await api.RequestRealtimeTargetAsync(model, request, token);
            Check(auth is { Operation: ApiOperation.Transcription } && auth.Provider == request.Provider && auth.Item == model,
                "credential request uses selected gateway provider authentication");
            return result;
        }
    }

    private static async Task OpenAIAsync(CancellationToken token)
    {
        using var stop = new CancellationTokenSource();
        using var socket = new ScriptedSocket();
        var source = new AudioSource([1, 2]);
        var previews = new List<RealtimeTranscriptionUpdate>();
        var audio = new List<byte[]>();
        socket.OnSend = packet =>
        {
            switch (packet.GetProperty("type").GetString())
            {
                case "input_audio_buffer.append":
                    audio.Add(Convert.FromBase64String(packet.GetProperty("audio").GetString()!));
                    if (audio.Count == 1) socket.Push("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"x","delta":"Draft"}""");
                    break;
                case "input_audio_buffer.commit":
                    Check(source.Disposed, "capture is released before waiting for OpenAI's final");
                    // Completion may arrive before the commit acknowledgement.
                    socket.Push("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"x","transcript":"Final."}""");
                    socket.Push("""{"type":"input_audio_buffer.committed","item_id":"x"}""");
                    break;
            }
        };
        var result = await Session(socket, OpenAI).RunAsync(source, stop.Token, token, token, new InlineProgress(update =>
        {
            previews.Add(update);
            if (update.Partial == "Draft") stop.Cancel();
        }));
        Check(source.SampleRate == 24000 && source.Stopped && audio is [var original, var padding]
            && original.SequenceEqual(new byte[] { 1, 2 }) && padding.Length == 4798 && padding.All(b => b == 0), "OpenAI pads short PCM16 buffers to 100 ms");
        Check(previews[0] is { Partial: "Draft", Confirmed.Text: "" } && result.Text == "Final." && previews[^1].Partial == "",
            "OpenAI shows interim text but returns only the committed transcript");
    }

    private static async Task MorphAsync(bool manual, CancellationToken token)
    {
        using var stop = new CancellationTokenSource();
        using var socket = new ScriptedSocket();
        var source = new AudioSource([1, 2]);
        var frames = new List<string>();
        var model = Model(manual ? "morph/morph-transcribe" : "morph/morph-transcribe-live");
        var native = JsonNode.Parse(manual ? """{"audio":{"input":{"format":{"rate":16000}}}}"""
            : """{"audio":{"input":{"turn_detection":{"type":"server_vad"}}}}""")!.AsObject();
        var session = new RealtimeTranscriptionSession(socket, new(model, "morph", null, native: native));
        socket.OnSend = packet =>
        {
            var type = packet.GetProperty("type").GetString()!;
            frames.Add(type);
            if (type == "input_audio_buffer.append")
            {
                Check(packet.GetProperty("audio").ValueEquals("AQI="), "Morph sends unpadded PCM");
                if (!manual)
                {
                    socket.Push("""{"type":"input_audio_buffer.committed","item_id":"failed"}""");
                    socket.Push("""{"type":"conversation.item.input_audio_transcription.failed","item_id":"failed","error":{"code":"rate_limit_exceeded"}}""");
                    socket.Push("""{"type":"input_audio_buffer.committed","item_id":"first"}""");
                    socket.Push("""{"type":"input_audio_buffer.committed","item_id":"second","previous_item_id":"first"}""");
                    socket.Push("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"second","transcript":"two","usage":{"type":"duration","seconds":1}}""");
                    socket.Push("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"first","transcript":"one","usage":{"type":"duration","seconds":2}}""");
                }
                stop.Cancel();
            }
            else if (type == "input_audio_buffer.commit")
            {
                Check(source.Disposed, "Morph flushes and disposes capture before committing");
                socket.Push("""{"type":"input_audio_buffer.committed","item_id":"dictation"}""");
                socket.Push("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"dictation","transcript":"one two","usage":{"type":"tokens","input_tokens":12}}""");
            }
        };
        var result = await session.RunAsync(source, stop.Token, token, token);
        Check(frames.SequenceEqual(manual ? ["input_audio_buffer.append", "input_audio_buffer.commit"] : ["input_audio_buffer.append"]), "Morph only commits nonempty audio in manual mode");
        Check(source.SampleRate == (manual ? 16000 : 24000) && result.Text == "one two"
            && result.ProviderMetadata is { } metadata && !metadata.TryGetProperty("gateway", out _)
            && metadata.GetProperty("morph").GetProperty("turns")[0].GetProperty("usage").GetProperty("type").ValueEquals(manual ? "tokens" : "duration"),
            "Morph returns commit-ordered text and native usage without a gateway charge");
    }

    private static async Task MorphStopWithoutCommitAsync(CancellationToken token)
    {
        var model = Model("morph/morph-transcribe");
        using var stop = new CancellationTokenSource();
        using var emptySocket = new ScriptedSocket { OnSend = _ => throw new InvalidOperationException("Empty Morph session sent a frame.") };
        var result = await Session(emptySocket, model).RunAsync(new AudioSource(), stop.Token, token, token, onListening: stop.Cancel);
        Check(result.Text == "" && result.ProviderMetadata is null, "Stopping before audio yields no Morph turn or usage");

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var cancelSocket = new ScriptedSocket { OnSend = frame =>
        {
            Check(frame.GetProperty("type").ValueEquals("input_audio_buffer.append"), "Abandoning Morph dictation does not commit");
            cancel.Cancel();
        } };
        try { await Session(cancelSocket, model).RunAsync(new AudioSource([1, 2]), CancellationToken.None, cancel.Token, token); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { return; }
        throw new InvalidOperationException("Morph canceled dictation returned a result.");
    }

    private static async Task GoogleAsync(CatalogItem model, bool metered, CancellationToken token)
    {
        using var stop = new CancellationTokenSource();
        using var socket = new ScriptedSocket();
        var source = new AudioSource([1, 2]);
        var previews = new List<RealtimeTranscriptionUpdate>();
        socket.OnSend = packet =>
        {
            if (packet.TryGetProperty("setup", out var setup))
            {
                Check(source.SampleRate == 0 && setup.GetProperty("model").ValueEquals("models/" + model.Id["google/".Length..]), "Google waits for setup before capturing");
                socket.Push("""{"setupComplete":{}}""", WebSocketMessageType.Binary, fragment: true);
            }
            else
            {
                var realtime = packet.GetProperty("realtimeInput");
                if (realtime.TryGetProperty("audio", out var audio))
                {
                    Check(audio.GetProperty("mimeType").ValueEquals("audio/pcm;rate=16000") && audio.GetProperty("data").ValueEquals("AQI="), "Google realtime PCM envelope");
                    socket.Push("""{"serverContent":{"inputTranscription":{"text":"One."},"outputTranscription":{"text":"Ignore"},"interimInputTranscription":{"text":"Draft"}}}""");
                }
                else
                {
                    Check(realtime.GetProperty("audioStreamEnd").GetBoolean() && source.Disposed, "Google streams end after releasing capture");
                    socket.Push("""{"serverContent":{"inputTranscription":{"text":"Two."}}}""", WebSocketMessageType.Binary, fragment: true);
                    if (metered)
                    {
                        socket.Push("""{"usageMetadata":{"promptTokenCount":50}}""");
                        socket.Push("""{"serverContent":{"turnComplete":true},"usageMetadata":{"promptTokenCount":100,"responseTokenCount":10,"totalTokenCount":110}}""");
                    }
                    socket.CloseFromServer();
                }
            }
        };
        var result = await Session(socket, model).RunAsync(source, stop.Token, token, token, new InlineProgress(update =>
        {
            previews.Add(update);
            if (update.Partial == "Draft") stop.Cancel();
        }));
        Check(source.SampleRate == 16000 && result.Text == "One. Two." && previews[0] is { Confirmed.Text: "One.", Partial: "Draft" }
            && previews[^1].Partial.Length == 0, "Google parses fragmented binary JSON and excludes interim and output transcripts");
        if (metered)
        {
            var options = JsonSerializerOptions.Web;
            var saved = JsonSerializer.Serialize(new CompletedTranscription(Guid.NewGuid(), model.Id, "Microphone", DateTimeOffset.UtcNow, result), options);
            using var document = JsonDocument.Parse(saved);
            var gateway = document.RootElement.GetProperty("transcript").GetProperty("providerMetadata").GetProperty("gateway");
            Check(gateway.EnumerateObject().Count() == 1 && gateway.GetProperty("cost").GetDecimal() == 0.0004m
                && JsonSerializer.Deserialize<CompletedTranscription>(saved, options)!.Transcript.GatewayCost == 0.0004m,
                "only numeric gateway cost survives serialization of complete native microphone usage");
        }
        else Check(result.ProviderMetadata is null, "unmetered sessions have no cost");
    }

    private static async Task MistralAsync(CancellationToken token)
    {
        using var stop = new CancellationTokenSource();
        using var socket = new ScriptedSocket();
        var source = new AudioSource([1, 2]);
        socket.Push("""{"type":"session.created"}""");
        socket.OnSend = packet =>
        {
            switch (packet.GetProperty("type").GetString())
            {
                case "session.update":
                    var session = packet.GetProperty("session");
                    Check(source.SampleRate == 0 && session.GetProperty("target_streaming_delay_ms").GetInt32() == 480
                        && session.GetProperty("audio_format").GetProperty("encoding").ValueEquals("pcm_s16le"), "Mistral negotiates audio before starting capture");
                    socket.Push(MistralReady);
                    break;
                case "input_audio.append":
                    Check(packet.GetProperty("audio").ValueEquals("AQI="), "Mistral base64 PCM audio");
                    socket.Push("""{"type":"transcription.text.delta","text":"Draft"}""");
                    break;
                case "input_audio.end":
                    Check(source.Disposed, "Mistral end after releasing capture");
                    socket.Push("""{"type":"transcription.done","text":"Final."}""");
                    break;
            }
        };
        var result = await Session(socket, Mistral).RunAsync(source, stop.Token, token, token,
            new InlineProgress(update => { if (update.Partial == "Draft") stop.Cancel(); }));
        Check(source.SampleRate == 16000 && result.Text == "Final.", "Mistral returns authoritative final");

        using var invalid = new ScriptedSocket();
        invalid.Push("""{"type":"session.created"}""");
        invalid.Push(MistralReady.Replace("16000", "24000", StringComparison.Ordinal));
        var unused = new AudioSource();
        await Fails(() => Session(invalid, Mistral).RunAsync(unused, default, token, token), "reject unacknowledged PCM settings");
        Check(unused.SampleRate == 0, "invalid provider setup never opens the microphone");
    }

    private static async Task VoiceMakerAsync(CancellationToken token)
    {
        var model = Model("voicemaker/transcribe");
        var request = Request(model, "yo");
        Check(model.SupportsRealtime() && TranscriptionRoute.ApiTranscriptions.SupportsFile(model), "VoiceMaker supports both upload and microphone capture");
        var now = DateTimeOffset.UtcNow;
        using var lease = JsonDocument.Parse(JsonSerializer.Serialize(new { url = "wss://api.myvoicemaker.ai/dev/v1/transcribe/stream", token = "vmst_fixture", expiresAt = now.AddSeconds(60).ToUnixTimeSeconds() }));
        var target = request.ReadTarget(lease.RootElement, now);
        Check(request.Path == "api/realtime/token/voicemaker/transcribe" && target.Uri.Query == "?language=yo&sample_rate=16000"
            && target.Subprotocols.SequenceEqual(["vmk.v1", "vmk.key.vmst_fixture"]), "VoiceMaker ASR authenticates with the ephemeral subprotocol only");
        using var stop = new CancellationTokenSource();
        using var socket = new ScriptedSocket();
        var capture = new AudioSource([1, 0, 2, 0]);
        socket.Push("""{"type":"session.begin","language":"yo","sample_rate":16000,"encoding":"linear16"}""");
        socket.OnBinarySend = frame =>
        {
            Check(frame.Span.SequenceEqual(new byte[] { 1, 0, 2, 0 }), "VoiceMaker sends binary PCM");
            socket.Push("""{"type":"transcript","text":"draft","is_final":false}""");
        };
        socket.OnSend = packet =>
        {
            Check(capture.Disposed && packet.GetProperty("type").ValueEquals("CloseStream"), "VoiceMaker drains capture before closing");
            socket.Push("""{"type":"transcript","text":"Bawo.","is_final":true,"start":0.1,"end":0.5}""");
            socket.Push("""{"type":"session.end","reason":"client_close"}""");
        };
        var result = await new RealtimeTranscriptionSession(socket, request).RunAsync(capture, stop.Token, token, token,
            new InlineProgress(update => { if (update.Partial == "draft") stop.Cancel(); }));
        Check(capture.SampleRate == 16000 && result.Text == "Bawo." && result.Language == "yo" && result.Segments.Single().EndSecond == 0.5,
            "VoiceMaker keeps the final transcript and timestamps");
    }

    private static async Task AbandonAsync(CancellationToken token)
    {
        using var abandon = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var socket = new ScriptedSocket();
        var capture = new AudioSource([1, 2]);
        socket.OnSend = packet =>
        {
            Check(packet.GetProperty("type").ValueEquals("input_audio_buffer.append"), "cancel must not commit the transcription");
            abandon.Cancel();
        };
        try
        {
            await Session(socket, OpenAI).RunAsync(capture, default, abandon.Token, token);
            throw new InvalidOperationException("Realtime transcription: abandoned session returned a transcript.");
        }
        catch (OperationCanceledException) when (abandon.IsCancellationRequested) { }
        Check(capture.Stopped && capture.Disposed, "abandon releases the microphone");

        using var empty = new ScriptedSocket { OnSend = _ => throw new InvalidOperationException("No audio was captured; do not send a commit.") };
        using var stop = new CancellationTokenSource();
        var noAudio = new AudioSource();
        var result = await Session(empty, OpenAI).RunAsync(noAudio, stop.Token, token, token, onListening: stop.Cancel);
        Check(result.Text.Length == 0 && noAudio.Disposed, "stop with no audio returns an empty transcript");

        using var disconnected = new ScriptedSocket();
        disconnected.CloseFromServer();
        var interrupted = new AudioSource();
        await Fails(() => Session(disconnected, OpenAI).RunAsync(interrupted, default, token, token), "premature disconnect is not a success");
        Check(interrupted.Disposed, "disconnect releases the microphone");
    }

    private static async Task NativePcmAsync(CancellationToken token)
    {
        var linden = Model("speechmatics/linden-1");
        var pulse = Model("smallestai/pulse-2");
        var cartesia = Model("cartesia/transcription/realtime/manual/ink-whisper");
        var auto = Model("cartesia/transcription/realtime/auto/ink-2");
        Check(new[] { linden, pulse, cartesia, auto }.All(model => model.SupportsRealtime())
            && !Model("smallestai/pulse-pro").SupportsRealtime() && !Model("cartesia/transcription/realtime/auto/ink-whisper").SupportsRealtime()
            && RealtimeTranscriptionModels.SupportsChatTurns(auto) && !RealtimeTranscriptionModels.SupportsChatTurns(cartesia),
            "native model type, tag and Cartesia auto turn gating");
        var now = DateTimeOffset.UtcNow;
        var expiry = now.ToUnixTimeSeconds() + 60;
        var speechmatics = new RealtimeTranscriptionRequest(linden, "speechmatics", "nl", "eu");
        var lease = JsonSerializer.SerializeToElement(new { url = "wss://eu.rt.speechmatics.com/v2/agent", token = "fixture.jwt", expiresAt = expiry });
        Check(speechmatics.ReadTarget(lease, now).Uri.AbsoluteUri == "wss://eu.rt.speechmatics.com/v2/agent?jwt=fixture.jwt"
            && speechmatics.Body()["sessionConfig"]?["providerOptions"]?["speechmatics"]?["region"]?.ToString() == "eu", "Speechmatics regional credential");
        await Fails(() => Task.FromResult(speechmatics.ReadTarget(lease, now.AddMinutes(2))), "expired Speechmatics credential");
        await Fails(() => Task.FromResult(new RealtimeTranscriptionRequest(pulse, "smallestai", "nl").Body()), "Pulse 2 rejects non-English before minting");
        Check(Request(cartesia).Path.EndsWith(cartesia.Id, StringComparison.Ordinal), "Cartesia uses literal model path segments");

        using var stop = new CancellationTokenSource();
        using var socket = new ScriptedSocket();
        var source = new AudioSource([1, 2]);
        var preview = new List<RealtimeTranscriptionUpdate>();
        socket.OnSend = frame =>
        {
            if (frame.GetProperty("message").ValueEquals("StartRecognition"))
            {
                Check(source.SampleRate == 0 && frame.GetProperty("turn_config").GetProperty("turn_detection_mode").ValueEquals("vad"), "Linden config precedes recording");
                socket.Push("""{"message":"RecognitionStarted"}""", fragment: true);
            }
            else
            {
                Check(source.Disposed && frame.GetProperty("last_seq_no").GetInt32() == 1, "Speechmatics drains PCM before exact EOS sequence");
                const string final = """{"message":"AddSegment","segment":{"transcript":"Final."},"metadata":{"start_time":0,"end_time":1.25}}""";
                socket.Push(final); socket.Push(final);
                socket.Push("""{"message":"EndOfTranscript"}""");
            }
        };
        socket.OnBinarySend = bytes =>
        {
            Check(bytes.Span.SequenceEqual(new byte[] { 1, 2 }), "Speechmatics sends unwrapped PCM16");
            socket.Push("""{"message":"AudioAdded","seq_no":1}""");
            socket.Push("""{"message":"AddPartialSegment","segment":{"transcript":"Draft"},"metadata":{"start_time":0,"end_time":0.4}}""");
        };
        var result = await new RealtimeTranscriptionSession(socket, speechmatics).RunAsync(source, stop.Token, token, token,
            new InlineProgress(value => { preview.Add(value); if (value.Partial == "Draft") stop.Cancel(); }));
        Check(source.SampleRate == 16000 && result.Text == "Final." && result.Segments is [{ EndSecond: 1.25 }]
            && preview[^1].Partial == "", "Speechmatics separates drafts, deduplicates finals and keeps timing");

        using var waves = new ScriptedSocket();
        using var wavesStop = new CancellationTokenSource();
        var waveAudio = new AudioSource([3, 4]);
        waves.OnBinarySend = _ => waves.Push("""{"type":"transcription","transcript":"Draft"}""");
        waves.OnSend = frame =>
        {
            Check(frame.GetProperty("type").ValueEquals("close_stream") && waveAudio.Disposed, "Pulse drains capture before native close");
            waves.Push("""{"type":"transcription","transcript":"Done","is_final":true,"is_last":true,"words":[{"start":0.1,"end":0.9}]}""");
        };
        var wave = await Session(waves, pulse).RunAsync(waveAudio, wavesStop.Token, token, token,
            new InlineProgress(value => { if (value.Partial == "Draft") wavesStop.Cancel(); }));
        Check(wave.Text == "Done" && wave.Segments is [{ StartSecond: 0.1, EndSecond: 0.9 }], "Pulse keeps provider word timing without drafts");

        using var ink = new ScriptedSocket();
        using var inkStop = new CancellationTokenSource();
        var inkAudio = new AudioSource([5, 6]);
        ink.Push("""{"type":"connected"}""");
        ink.OnBinarySend = _ => ink.Push("""{"type":"transcript","text":"Draft"}""");
        var writes = new List<string>();
        ink.OnTextSend = frame =>
        {
            writes.Add(frame);
            if (frame != "finalize") return;
            ink.Push("""{"type":"transcript","text":" Exact","is_final":true}""");
            ink.Push("""{"type":"transcript","text":", punctuation.","is_final":true}""");
            ink.Push("""{"type":"flush_done"}""");
        };
        var written = await Session(ink, cartesia).RunAsync(inkAudio, inkStop.Token, token, token,
            new InlineProgress(value => { if (value.Partial == "Draft") inkStop.Cancel(); }));
        Check(written.Text == " Exact, punctuation." && writes.SequenceEqual(["finalize", "close"]), "Cartesia uses native text controls and retains exact final deltas");
    }

    private static async Task TicketedBinaryAsync(CancellationToken token)
    {
        var catalog = Model("fixture/vendor/transcriber");
        var request = new RealtimeTranscriptionRequest(catalog, "fixture", null, native: new() { ["encoding"] = "mulaw" });
        Check(catalog.SupportsRealtime() && !(catalog with { Tags = [] }).SupportsRealtime()
            && request.Body()["sessionConfig"]?["providerOptions"]?["fixture"]?["encoding"]?.GetValue<string>() == "mulaw", "ticketed socket from catalog tag");
        var now = DateTimeOffset.UtcNow;
        JsonElement Ticket(string url, DateTimeOffset expires) => JsonSerializer.SerializeToElement(new
        { token = "ticket.fixture", url, expiresAt = expires.ToUnixTimeSeconds() });
        var target = request.ReadTarget(Ticket("wss://fixture.example/v1/audio/realtime", now.AddSeconds(55)), now);
        Check(target.Uri.Query == "?ticket=ticket.fixture" && target.Bearer is null && target.Subprotocols.Length == 0, "ticket is the only socket credential");
        await Fails(() => Task.FromResult(request.ReadTarget(Ticket("wss://fixture.example/v1/audio/realtime", now.AddSeconds(-1)), now)), "expired ticket");
        await Fails(() => Task.FromResult(request.ReadTarget(Ticket("ws://fixture.example/v1/audio/realtime", now.AddSeconds(55)), now)), "unencrypted socket");

        using var socket = new ScriptedSocket();
        using var stop = new CancellationTokenSource();
        var audio = new AudioSource(new byte[1600]);
        var writes = new List<string>();
        var partials = new List<string>();
        socket.Push("""{"type":"session.created","sample_rate":8000,"channels":1,"encoding":"mulaw","session_id":"as_fixture"}""", fragment: true);
        socket.OnBinarySend = frame =>
        {
            Check(frame.Length == 800 && frame.Span[0] == 255, "100 ms of μ-law at the negotiated rate");
            socket.Push("""{"type":"transcript.delta","item_id":"i1","text":"one"}""");
            socket.Push("""{"type":"transcript.delta","item_id":"i1","text":"one two"}""");
        };
        socket.OnTextSend = frame =>
        {
            writes.Add(frame);
            if (!frame.Contains("session.close", StringComparison.Ordinal)) return;
            socket.Push("""{"type":"transcript.completed","item_id":"i1","text":"One two.","start":0.1,"end":0.9}""");
            socket.Push("""{"type":"usage","audio_seconds":0.9,"credits":0.0125}""");
            socket.CloseFromServer();
        };
        var final = await TicketedBinaryTranscription.RunAsync(socket, audio, stop.Token, token, token,
            new InlineProgress(update => { partials.Add(update.Partial); if (update.Partial == "one two") stop.Cancel(); }), () => { });
        Check(partials.Take(2).SequenceEqual(["one", "one two"]) && audio.SampleRate == 8000, "interim text replaces by item");
        Check(writes.SequenceEqual(["{\"type\":\"input_audio.commit\"}", "{\"type\":\"session.close\"}"]) && final.Text == "One two."
            && final.Segments is [{ StartSecond: 0.1, EndSecond: 0.9 }] && final.TranscriptionResponse?.GetProperty("usage").GetProperty("credits").GetDecimal() == 0.0125m,
            "commit then close preserves final text, timestamps and native credits");
    }

    private static async Task AddisAsync(CancellationToken token)
    {
        var model = Model("addisai/stt/en");
        Check(model.SupportsRealtime() && !Model("addisai/stt/es").SupportsRealtime(), "AddisAI realtime model coverage");
        var request = new RealtimeTranscriptionRequest(model, "addisai", null, native: new() { ["request_id"] = "recover-me", ["speakers"] = true });
        Check(request.Body()["sessionConfig"]?["providerOptions"]?["addisai"]?["request_id"]?.GetValue<string>() == "recover-me", "AddisAI keeps the request ID for replay");
        using var wire = new ScriptedSocket();
        var audio = new AudioSource();
        wire.OnSend = input =>
        {
            Check(input.GetProperty("type").GetString() == "session.authenticate" && input.GetProperty("token").GetString() == "one-use-fixture", "AddisAI authenticates in the first frame");
            wire.Push("""{"type":"transcript.completed","data":{"text":"Recovered","language":"en","usage":{"settled":true},"segments":[{"text":"Recovered","start":0.1,"end":0.5,"speaker":1}]}}""", fragment: true);
        };
        var result = await new RealtimeTranscriptionSession(wire, request, "one-use-fixture").RunAsync(audio, token, token, token);
        Check(audio.SampleRate == 0 && result.Text == "Recovered" && result.Segments is [{ Speaker: "1" }], "AddisAI replay bypasses capture and keeps speaker labels");
    }

    private static async Task VoiceLabAndDuudlagaAsync(CancellationToken token)
    {
        var duudlaga = Model("duudlaga/duudlaga-stt-1");
        var voiceLab = Model("voicelab/stt");
        Check(RealtimeTranscriptionModels.SupportsChatTurns(duudlaga) && RealtimeTranscriptionModels.SupportsChatTurns(voiceLab), "Custom realtime supports native socket STT");
        Check(!Model("voicelab/sado-v2-live").SupportsRealtime(), "No Sado on Windows");
        var now = DateTimeOffset.UtcNow;
        var lease = JsonSerializer.SerializeToElement(new { url = "wss://api.voicelab.uz/v1/stt/stream", token = "a+b", expiresAt = now.ToUnixTimeSeconds() + 60 });
        Check(VoiceLabSocket.Target(lease, "stt/stream", now).Query == "?ticket=a%2Bb", "Ticket escaping");
        try { VoiceLabSocket.Target(lease, "tts/stream", now); throw new InvalidOperationException("Accepted wrong service"); } catch (ClientFailure) { }
        Check(LisonChat.Start(null)["builtin_agent_id"]!.ToString() == "voicelab-support", "Lison builtin selection");
        try { LisonChat.Start(new() { ["agent_id"] = "agent" }); throw new InvalidOperationException("Missing version"); } catch (ClientFailure) { }
        using var socket = new ScriptedSocket();
        var messages = new List<string>();
        var session = new UtteranceSession(socket, new(duudlaga, "duudlaga", null), default, null, new TurnSink(messages.Add), null);
        foreach (var seq in new[] { 1, 2 })
            foreach (var type in new[] { "interim", "final", "utterance_end", "utterance_end" })
                session.ReceiveDuudlaga(JsonSerializer.SerializeToElement(new { seq, type, text = "yes" }));
        Check(messages.SequenceEqual(["yes", "yes"]), "One Duudlaga turn per sequence");
        messages.Clear();
        var controls = new List<string>();
        using var stop = new CancellationTokenSource();
        socket.OnBinarySend = frame => Check(frame.Length is > 0 and <= 1280 && frame.Length % 2 == 0, "VoiceLab PCM16 frame");
        socket.Push("""{"event":"ready","sample_rate":16000,"channels":1,"audio_format":"pcm_s16le"}""");
        socket.OnSend = frame =>
        {
            var type = frame.GetProperty("type").GetString()!;
            controls.Add(type);
            if (type == "start") Check(frame.GetProperty("word_timestamps").GetBoolean() && !frame.TryGetProperty("model", out _), "Native start options");
            if (type == "commit") socket.Push("""{"event":"final","text":"hi","language":"en","duration_ms":800,"segments":[{"text":"hi","start_ms":100,"end_ms":500}]}""", fragment: true);
        };
        var starts = 0;
        byte[] clip = [.. Enumerable.Repeat((byte)30, 6400), .. new byte[19200]];
        var mic = new AudioSource([.. clip, .. clip]);
        var result = await new UtteranceSession(socket, new(voiceLab, "voicelab", null), stop.Token, null,
            new TurnSink(text => { messages.Add(text); if (messages.Count == 2) stop.Cancel(); }), () => starts++)
            .RunAsync(mic, () => { }, token, token);
        Check(controls.SequenceEqual(["start", "commit", "start", "commit"]) && starts == 2 && mic.SampleRate == 16000, "VoiceLab serial commits and interruption");
        Check(result.Text == "hi hi" && result.Segments[1].StartSecond == 0.9 && mic.Disposed, "VoiceLab timing and cleanup");

        using var speechSocket = new ScriptedSocket();
        var tts = new RealtimeSpeechRequest(Model("voicelab/lison-v2/en/voice_A") with { Type = "speech" }, "Hi", new());
        Check(!tts.Input().Any(), "VoiceLab waits for ready");
        speechSocket.OnSend = input =>
        {
            Check(input.GetProperty("voice_id").ValueEquals("voice_A") && input.GetProperty("language").ValueEquals("en"), "Opaque VoiceLab voice");
            speechSocket.Push(new byte[] { 1, 2, 3, 4 }, WebSocketMessageType.Binary, 2);
            speechSocket.Push("""{"event":"done"}""");
        };
        speechSocket.Push("""{"event":"ready","format":"pcm_s16le","sample_rate":24000,"channels":1}""");
        await tts.RunAsync(speechSocket, null, token);
        using var liveSocket = new ScriptedSocket();
        await using var live = new LisonChat(liveSocket, token);
        liveSocket.Push(new byte[2400], WebSocketMessageType.Binary, 640);
        liveSocket.Push("""{"event":"interrupted"}""");
        liveSocket.Push("""{"event":"turn.done"}""");
        liveSocket.Push("""{"event":"session.ended"}""");
        await live.ReceiveTurnsAsync(new Progress<RealtimeChatUpdate>());
        Check(live.Audio.SampleRate == 24000, "Lison output rate");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var closing = new ScriptedSocket();
        var ended = 0;
        closing.OnSend = packet => { if (packet.GetProperty("type").ValueEquals("session.end")) ended++; };
        await using (var call = new LisonChat(closing, cancel.Token))
        {
            var receive = call.ReceiveTurnsAsync(new Progress<RealtimeChatUpdate>());
            cancel.Cancel();
            await receive;
        }
        Check(ended == 1, "Lison sends one session.end before cancelling a pending read");
    }

    private sealed class TurnSink(Action<string> report) : IProgress<string>
    { public void Report(string value) => report(value); }

    private static async Task MeetWaveReconnectAsync(CancellationToken token)
    {
        using var stop = new CancellationTokenSource();
        var request = new RealtimeTranscriptionRequest(Model("meetwave/realtime/fr"), "meetwave", null);
        var session = new MeetWaveSession(request, stop.Token, null, null, null);
        var capture = new AudioSource(new byte[3200]);
        var attempts = 0;
        Task<WebSocket> Connect(CancellationToken ct)
        {
            var socket = new ScriptedSocket();
            var attempt = ++attempts;
            socket.OnSend = frame =>
            {
                if (frame.GetProperty("type").ValueEquals("stop"))
                {
                    socket.Push("""{"type":"stopped","transcript_id":"tr_x","status":"processing","audio_s":0.1}""");
                    return;
                }
                Check(frame.GetProperty("language").ValueEquals("fr") && frame.GetProperty("sample_rate").GetInt32() == 16000, "MeetWave native setup");
                if (attempt == 2)
                {
                    var resume = frame.GetProperty("resume");
                    Check(resume.GetProperty("session_id").ValueEquals("s") && resume.GetProperty("from_s").GetDouble() == 0.05
                        && resume.GetProperty("last_final_end").GetDouble() == 0.04, "MeetWave acknowledged resume position");
                }
                socket.Push("""{"type":"ready","session_id":"s","transcript_id":"tr_x","live":true}""", fragment: true);
            };
            socket.OnBinarySend = bytes =>
            {
                Check(bytes.Length == (attempt == 1 ? 3200 : 1600), "MeetWave replays only unacknowledged PCM");
                if (attempt == 1)
                {
                    socket.Push("""{"type":"ack","audio_s":0.05}""");
                    socket.Push("""{"type":"final","text":"test","start":0,"end":0.04}""");
                    socket.ServerCloseStatus = (WebSocketCloseStatus)1012;
                    socket.CloseFromServer();
                }
                else stop.Cancel();
            };
            return Task.FromResult<WebSocket>(socket);
        }
        var id = await session.RunAsync(Connect, capture, () => { }, token);
        Check(id == "tr_x" && attempts == 2 && capture.Disposed && capture.Stopped, "MeetWave drains stop and releases capture");
    }

    private static async Task MeetWaveAsync()
    {
        var model = Model("meetwave/realtime/en");
        Check(RealtimeTranscriptionModels.SupportsChatTurns(model) && !RealtimeTranscriptionModels.SupportsChatTurns(Model("meetwave/realtime"))
            && !Model("meetwave/batch").SupportsRealtime() && !Model("meetwave/realtime/nl").SupportsRealtime(), "MeetWave live languages only");
        var request = new RealtimeTranscriptionRequest(model, "meetwave", null, chat: true);
        var lease = JsonSerializer.SerializeToElement(new { url = "wss://stream.meetwave.io/v1/stream", token = "mwst_fixture",
            expiresAt = DateTimeOffset.UtcNow.AddSeconds(60).ToUnixTimeSeconds() });
        var target = request.ReadTarget(lease, DateTimeOffset.UtcNow);
        Check(target.Uri.Query == "?token=mwst_fixture" && target.Bearer == null && request.Body().Count == 0, "MeetWave broker ticket only");
        using var stop = new CancellationTokenSource();
        var turns = new List<string>();
        var session = new MeetWaveSession(request, stop.Token, null, new TurnSink(turns.Add), null);
        var speech = Enumerable.Repeat((byte)64, 3200).ToArray();
        for (var i = 0; i < 200; i++) await session.AudioAsync(speech);
        session.Phrase(JsonSerializer.SerializeToElement(new { type = "final", start = 0, end = 20, text = "un" }));
        session.Phrase(JsonSerializer.SerializeToElement(new { type = "partial", start = 20, end = 20.5, text = "done", joins_previous = true }));
        for (var i = 0; i < 5; i++) await session.AudioAsync(speech);
        for (var i = 0; i < 8; i++) await session.AudioAsync(new byte[3200]);
        Check(turns.Count == 0, "Forced MeetWave boundary and partial cannot submit");
        var final = JsonSerializer.SerializeToElement(new { type = "final", start = 20, end = 20.5, text = "done", joins_previous = true });
        session.Phrase(final); session.Phrase(final);
        Check(turns.SequenceEqual(["undone"]), "MeetWave late joined final submits once after pause");
        await session.AudioAsync(speech);
        session.Phrase(JsonSerializer.SerializeToElement(new { type = "final", start = 21.3, end = 21.4, text = "yes" }));
        Check(turns.Count == 1, "MeetWave cannot reuse a pause");
        for (var i = 0; i < 8; i++) await session.AudioAsync(new byte[3200]);
        stop.Cancel();
        session.Phrase(JsonSerializer.SerializeToElement(new { type = "final", start = 22.2, end = 23, text = "tail" }));
        Check(turns.SequenceEqual(["undone", "yes"]), "MeetWave early final waits for pause and shutdown cannot submit");
    }

    private static async Task VatisAsync(CancellationToken token)
    {
        var model = Model("vatistech/vatis_ro_v9_realtime");
        Check(RealtimeTranscriptionModels.SupportsChatTurns(model) && !RealtimeTranscriptionModels.SupportsChatTurns(Model("vatistech/vatis_en_v9_realtime"))
            && !Model("superagentslabs/scribe_v2_realtime").SupportsRealtime(), "Vatis Romanian turns only; no Super Agents realtime STT");
        var request = new RealtimeTranscriptionRequest(model, "vatistech", null, chat: true, native: new()
            { ["turn_sensitivity"] = 0.75, ["diarize"] = true, ["speaker_updates"] = true, ["store"] = true, ["improve_model"] = true });
        var lease = JsonSerializer.SerializeToElement(new { url = "wss://api.eu.vatis.tech/v1/speech-to-text/realtime?model_id=vatis_ro_v9_realtime",
            token = "vatis_tk_test", expiresAt = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds() });
        var target = request.ReadTarget(lease, DateTimeOffset.UtcNow).Uri;
        Check(target.Query.Contains("commit=turn") && target.Query.Contains("turn_sensitivity=0.75") && target.Query.Contains("store=false")
            && target.Query.Contains("improve_model=false") && target.Query.Contains("encoding=pcm_s16le"), "Vatis privacy and turn config");
        using var stop = new CancellationTokenSource();
        using var socket = new ScriptedSocket();
        var audio = new AudioSource(new byte[3200]);
        var turns = new List<string>();
        var interruptions = 0;
        socket.OnBinarySend = frame =>
        {
            Check(frame.Length == 3200 && audio.SampleRate == 16000, "Vatis 100ms PCM");
            socket.Push("""{"type":"partial","segment_id":1,"text":"draft"}""");
            socket.Push("""{"type":"final","segment_id":1,"text":"A","start":0.1,"end":0.5,"end_reason":"commit","words":[{"text":"A","confidence":0.8}]}""");
            socket.Push("""{"type":"final.speakers","segment_id":1,"speaker":"speaker_0","words":[{"text":"changed","speaker":"speaker_0"}]}""");
            socket.Push("""{"type":"final","segment_id":2,"text":"","end_reason":"turn"}""");
            socket.Push("""{"type":"final","segment_id":3,"text":"B","start":0.6,"end":1,"end_reason":"turn"}""");
            socket.Push("""{"type":"final","segment_id":3,"text":"B","start":0.6,"end":1,"end_reason":"turn"}""");
            socket.Push("""{"type":"final","segment_id":4,"text":"C","start":1.2,"end":1.5,"end_reason":"pause"}""");
        };
        socket.OnSend = frame =>
        {
            Check(frame.GetProperty("type").ValueEquals("end"), "Vatis native stop");
            socket.Push("""{"type":"final","segment_id":5,"text":"tail","start":1.6,"end":2,"end_reason":"end"}""");
            socket.Push("""{"type":"session.ended","duration_s":2.1}""");
        };
        var session = new RealtimeTranscriptionSession(socket, request) { SpeechStarted = () => interruptions++ };
        var running = session.RunAsync(audio, stop.Token, token, token, utterances: new TurnSink(text => { turns.Add(text); if (text == "C") stop.Cancel(); }));
        Check(audio.SampleRate == 0, "Vatis waits for session.started");
        socket.Push("""{"type":"session.started","model_id":"vatis_ro_v9_realtime","config":{"commit":"turn"}}""");
        var result = await running;
        Check(interruptions == 1 && turns.SequenceEqual(["A B", "C"]) && result.Text == "A B C tail" && result.DurationInSeconds == 2.1,
            "Vatis separates segment finals, interruption, chat boundaries and shutdown");
        Check(result.Segments[0].Speaker == "speaker_0" && result.Segments[0].StartSecond == 0.1 && result.Words!.Value[0].GetProperty("text").ValueEquals("A")
            && result.Words.Value[0].GetProperty("speaker").ValueEquals("speaker_0"), "delayed updates change speakers only");
    }

    private static CatalogItem Model(string id) => new(id, id, null, [id.Split('/')[0]], "transcription") { Tags = ["realtime"] };
    private static RealtimeTranscriptionRequest Request(CatalogItem model, string? language = null) => new(model, model.Id.Split('/')[0], language);
    private static RealtimeTranscriptionSession Session(WebSocket socket, CatalogItem model) => new(socket, Request(model));
    private static void Check(bool valid, string label)
    { if (!valid) throw new InvalidOperationException("Realtime transcription: " + label); }

    private static async Task Fails(Func<Task> action, string label)
    {
        try { await action(); }
        catch (ClientFailure) { return; }
        throw new InvalidOperationException("Realtime transcription: expected failure for " + label);
    }

    private sealed class InlineProgress(Action<RealtimeTranscriptionUpdate> report) : IProgress<RealtimeTranscriptionUpdate>
    { public void Report(RealtimeTranscriptionUpdate value) => report(value); }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken); }

    internal sealed class AudioSource(byte[]? audio = null) : IPcmAudioSource, IPcmAudioCapture
    {
        private readonly Channel<ReadOnlyMemory<byte>> frames = Channel.CreateUnbounded<ReadOnlyMemory<byte>>();
        public int SampleRate { get; private set; }
        public bool Stopped { get; private set; }
        public bool Disposed { get; private set; }
        public ValueTask<IPcmAudioCapture> StartAsync(int sampleRate, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SampleRate = sampleRate;
            if (audio is not null) frames.Writer.TryWrite(audio);
            return ValueTask.FromResult<IPcmAudioCapture>(this);
        }
        public void Stop() { Stopped = true; frames.Writer.TryComplete(); }
        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        { await foreach (var frame in frames.Reader.ReadAllAsync(cancellationToken)) yield return frame; }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    internal sealed class ScriptedSocket : WebSocket
    {
        private readonly Channel<(ReadOnlyMemory<byte> Data, WebSocketMessageType Type, bool End)> incoming =
            Channel.CreateUnbounded<(ReadOnlyMemory<byte>, WebSocketMessageType, bool)>();
        public Action<JsonElement>? OnSend { get; set; }
        public Action<string>? OnTextSend { get; set; }
        public Action<ReadOnlyMemory<byte>>? OnBinarySend { get; set; }
        private WebSocketCloseStatus? close;
        public WebSocketCloseStatus ServerCloseStatus { get; set; } = WebSocketCloseStatus.NormalClosure;
        public override WebSocketCloseStatus? CloseStatus => close;
        public override string? CloseStatusDescription => null;
        public override string? SubProtocol => null;
        public override WebSocketState State => WebSocketState.Open;
        public void Push(string value, WebSocketMessageType type = WebSocketMessageType.Text, bool fragment = false) =>
            Push(Encoding.UTF8.GetBytes(value), type, fragment ? 5 : 0);

        public void Push(ReadOnlyMemory<byte> data, WebSocketMessageType type, int head = 0)
        {
            if (head > 0) incoming.Writer.TryWrite((data[..head], type, false));
            incoming.Writer.TryWrite((data[head..], type, true));
        }
        public void CloseFromServer() => incoming.Writer.TryWrite((ReadOnlyMemory<byte>.Empty, WebSocketMessageType.Close, true));
        public override async ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var (data, type, end) = await incoming.Reader.ReadAsync(cancellationToken);
            data.CopyTo(buffer);
            if (type == WebSocketMessageType.Close) close = ServerCloseStatus;
            return new(data.Length, type, end);
        }
        public override ValueTask SendAsync(ReadOnlyMemory<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (messageType == WebSocketMessageType.Binary && OnBinarySend is { } binary)
            {
                Check(endOfMessage, "client sends complete MessagePack frames");
                binary(buffer);
                return ValueTask.CompletedTask;
            }
            Check(messageType == WebSocketMessageType.Text && endOfMessage, "client sends complete text frames");
            if (OnTextSend is { } text) { text(Encoding.UTF8.GetString(buffer.Span)); return ValueTask.CompletedTask; }
            using var document = JsonDocument.Parse(buffer);
            OnSend?.Invoke(document.RootElement);
            return ValueTask.CompletedTask;
        }
        public override void Abort() { }
        public override void Dispose() => incoming.Writer.TryComplete();
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}

using System.Buffers.Binary;
using System.Buffers;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using MessagePack;
using Streaik.Client;
using Socket = RealtimeTranscriptionChecks.ScriptedSocket;

internal static class RealtimeSpeechChecks
{
    private static readonly CatalogItem Deepgram = new("deepgram/aura-2-asteria-en", "Deepgram", null, ["deepgram"], "speech") { Tags = ["realtime"] };
    private static readonly CatalogItem Cartesia = new("cartesia/tts/sonic-3.6/voice_1", "Cartesia", null, ["cartesia"], "speech") { Tags = ["realtime"] };
    private const string DeepgramUrl = "wss://api.deepgram.com/v1/speak?model=aura-2-asteria-en";
    private const string CartesiaUrl = "wss://api.cartesia.ai/tts/websocket?cartesia_version=2026-08-14";

    private static async Task AddisAsync(CancellationToken token)
    {
        var model = new CatalogItem("addisai/tts/wal", "Addis Voices 2", null, ["addisai"], "speech") { Tags = ["realtime"] };
        Check(model.SupportsRealtimeSpeech(), "AddisAI voice model supports direct WebSocket");
        var config = new RealtimeSpeechRequest(model, "Read this sentence.", new()
        {
            Providers = new() { ["addisai"] = new() { ["client_request_id"] = "voice-turn" } }
        });
        using var socket = new Socket();
        var sends = new List<string>();
        socket.OnSend = frame =>
        {
            var type = frame.GetProperty("type").GetString()!;
            sends.Add(type);
            if (type == "session.authenticate")
            {
                Check(frame.GetProperty("token").GetString() == "one-use-fixture", "AddisAI sends the scoped ticket only on the wire");
                socket.Push("""{"type":"session.created","audio_format":"mp3"}""");
            }
            else if (type == "speech.create")
            {
                Check(frame.GetProperty("request_id").GetString() == "voice-turn", "AddisAI sends a stable logical turn ID");
                socket.Push("""{"type":"audio.delta","request_id":"voice-turn","format":"mp3","audio":"AQID"}""", fragment: true);
                socket.Push("""{"type":"speech.completed","request_id":"voice-turn","data":{"id":"clip_1","usage":{"currency":"ETB"}}}""");
            }
        };
        var result = await config.RunAsync(socket, null, token, inputToken: "one-use-fixture");
        Check(sends.SequenceEqual(["session.authenticate", "speech.create"]) && result.Format == "mp3" && result.Bytes.SequenceEqual(new byte[] { 1, 2, 3 })
            && result.SpeechResponse?.GetProperty("providerMetadata").GetProperty("addisai").GetProperty("client_request_id").GetString() == "voice-turn",
            "AddisAI MP3 and completion metadata survive the socket");
    }

    private static async Task HasabAsync(CancellationToken token)
    {
        var model = new CatalogItem("hasabai/tts/amh/Selam", "Hasab", null, ["hasabai"], "speech") { Tags = ["voice", "realtime"] };
        var config = new RealtimeSpeechRequest(model, "Read this.", new()
        {
            Providers = new() { ["hasabai"] = new() { ["sample_rate"] = 9000 } }
        });
        var options = config.Credential["sessionConfig"]!["providerOptions"]!["hasabai"]!;
        Check(model.SupportsRealtimeSpeech() && SpeechRoute.Automatic.Resolve(model) == SpeechRoute.WebSocket
            && SpeechRoute.ApiSpeech.Resolve(model) == SpeechRoute.ApiSpeech, "Hasab supports direct speech and retains explicit HTTP speech");
        Check(config.Path == "api/realtime/token/hasabai/tts/amh/Selam" && options["text"]!.GetValue<string>() == "Read this."
            && options["speaker_name"]!.GetValue<string>() == "Selam" && options["language"]!.GetValue<string>() == "amh", "Hasab sends speech options to the broker");
        var now = DateTimeOffset.UtcNow;
        using var lease = JsonDocument.Parse(JsonSerializer.Serialize(new { url = "wss://api.hasab.ai/ws/stream", token = "one+use", expiresAt = now.AddSeconds(60).ToUnixTimeSeconds() }));
        var target = config.ReadTarget(lease.RootElement, now);
        Check(target.Uri.Host == "api.hasab.ai" && target.Uri.Query == "?ticket=one%2Buse" && target.Subprotocols.Length == 0
            && target.Bearer is null, "Hasab uses only an ephemeral query ticket");
        try { config.ReadTarget(lease.RootElement, now.AddMinutes(2)); throw new InvalidOperationException("Accepted an expired Hasab ticket."); }
        catch (ClientFailure) { }

        using var socket = new Socket();
        socket.OnSend = _ => throw new InvalidOperationException("Hasab must not receive client frames.");
        socket.Push("""{"type":"start","sample_rate":16000,"channels":1,"bit_depth":16}""", fragment: true);
        socket.Push(new byte[] { 1, 2, 3, 4 }, WebSocketMessageType.Binary, head: 1);
        socket.Push("""{"type":"end","chunks_sent":1}""");
        var preview = new List<SpeechChunk>();
        var audio = await config.RunAsync(socket, preview.Add, token);
        Check(audio.Format == "wav" && BinaryPrimitives.ReadInt32LittleEndian(audio.Bytes.AsSpan(24)) == 16000
            && preview.Single().PcmRate == 16000 && audio.Bytes.AsSpan(44).SequenceEqual(new byte[] { 1, 2, 3, 4 }),
            "Hasab uses the actual sample rate for preview and the WAV header");

        using var malformed = new Socket();
        malformed.Push(new byte[] { 1, 2 }, WebSocketMessageType.Binary);
        try { await config.RunAsync(malformed, null, token); throw new InvalidOperationException("Accepted PCM before Hasab's start event."); }
        catch (ClientFailure) { }
        using var stopped = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var idle = new Socket();
        var pending = config.RunAsync(idle, null, stopped.Token);
        stopped.Cancel();
        try { await pending; throw new InvalidOperationException("Hasab speech did not cancel."); }
        catch (OperationCanceledException) when (stopped.IsCancellationRequested) { }
    }

    private static async Task OpenAIAsync(CancellationToken token)
    {
        const string id = "openai/gpt-realtime";
        using var http = new HttpClient(new FakeHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($$"""{"data":[{"id":"{{id}}","type":"audio","tags":["realtime"]},{"id":"{{id}}","type":"speech","tags":["realtime"]}]}""")
        })));
        var api = new StreaikApi(http, new Uri("https://gateway.test/"), (_, _, _) => ValueTask.CompletedTask);
        var catalog = await api.CatalogAsync(token);
        var speech = catalog.Single(item => item.Type == "speech");
        Check(catalog.Count == 2 && !catalog.Single(item => item.Type == "audio").SupportsRealtimeSpeech()
            && SpeechRoute.Automatic.Resolve(speech) == SpeechRoute.WebSocket
            && SpeechRoute.AudioSpeech.Resolve(speech) == SpeechRoute.WebSocket, "same-ID catalog variants stay separate and saved HTTP routes do not override realtime-only speech");
        var config = new RealtimeSpeechRequest(speech, "Read this.", new() { Vercel = new(OutputFormat: "mp3") });
        Check(config.Path == "v1/realtime/client_secrets" && config.Credential["session"]?["model"]?.GetValue<string>() == id,
            "native secret request uses the unchanged model ID");
        var now = DateTimeOffset.UtcNow;
        using var lease = JsonDocument.Parse(JsonSerializer.Serialize(new { value = "ek_fixture", expires_at = now.AddMinutes(1).ToUnixTimeSeconds() }));
        var target = config.ReadTarget(lease.RootElement, now);
        Check(target.Uri.Host == "api.openai.com" && target.Uri.Query == "?model=gpt-realtime"
            && target.Subprotocols.Length == 0 && target.Bearer == "ek_fixture", "OpenAI speech uses only the ephemeral secret as bearer");

        using var byokHttp = new HttpClient(new FakeHandler((_, _) => throw new InvalidOperationException("BYOK opened the gateway")));
        var byok = new StreaikApi(byokHttp, new Uri("https://gateway.test/"), (_, _, _) => throw new InvalidOperationException("BYOK requested a lease"),
            openAIRealtimeKey: () => "sk_fixture");
        Check((await byok.RequestRealtimeSpeechTargetAsync(speech, config, token)).Bearer == "sk_fixture", "BYOK speaks directly with the user's key");
        var alias = speech with { Id = "openai/gpt-realtime-2.1-mini/cedar", Tags = ["voice", "realtime"] };
        var preset = new RealtimeSpeechRequest(alias, "Read this.", new() { Vercel = new(Voice: "ash") });
        Check(alias.SupportsRealtimeSpeech() && SpeechRoute.AudioSpeech.Resolve(alias) == SpeechRoute.WebSocket
            && preset.Credential["session"]?["model"]?.GetValue<string>() == alias.Id
            && preset.Credential["session"]?["audio"]?["output"]?["voice"]?.GetValue<string>() == "cedar"
            && (await byok.RequestRealtimeSpeechTargetAsync(alias, preset, token)).Uri.Query == "?model=gpt-realtime-2.1-mini"
            && preset.ReadTarget(lease.RootElement, now).Uri.Query == "?model=gpt-realtime-2.1-mini", "voice slugs bind both WebSocket modes to the base model and selected voice");

        using var entraHttp = new HttpClient(new FakeHandler(async (request, ct) =>
        {
            Check(request.RequestUri!.AbsolutePath == "/v1/realtime/client_secrets" && request.Headers.Authorization?.Parameter == "entra_fixture", "only Entra authenticates the lease request");
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Check(json.RootElement.GetProperty("session").GetProperty("model").ValueEquals(id), "secret is scoped to the requested model");
            return new(HttpStatusCode.OK) { Content = new StringContent(lease.RootElement.GetRawText()) };
        }));
        var entra = new StreaikApi(entraHttp, new Uri("https://gateway.test/"), (request, access, _) =>
        {
            Check(access.Operation == ApiOperation.Speech, "speech lease retains its operation");
            request.Headers.Authorization = new("Bearer", "entra_fixture");
            return ValueTask.CompletedTask;
        });
        Check((await entra.RequestRealtimeSpeechTargetAsync(speech, config, token)).Bearer == "ek_fixture", "Entra's credential is never the provider bearer");

        var protocol = new OpenAIRealtimeSpeech(id, "Read this.", "marin", 1, null);
        using var update = JsonDocument.Parse(protocol.Update().ToJsonString());
        var messages = new List<System.Text.Json.Nodes.JsonObject>();
        var pcm = new List<byte>();
        ValueTask Send(System.Text.Json.Nodes.JsonObject message) { messages.Add(message); return ValueTask.CompletedTask; }
        await protocol.OnEventAsync("session.updated", update.RootElement, Send, pcm.AddRange);
        var requestId = messages.Single()["response"]!["metadata"]!["speech_request"]!.GetValue<string>();
        using var created = JsonDocument.Parse(JsonSerializer.Serialize(new { response = new { id = "resp_1", metadata = new { speech_request = requestId } } }));
        await protocol.OnEventAsync("response.created", created.RootElement, Send, pcm.AddRange);
        using var unrelated = JsonDocument.Parse("""{"response_id":"other","delta":"AwQ="}""");
        await protocol.OnEventAsync("response.output_audio.delta", unrelated.RootElement, Send, pcm.AddRange);
        using var chunk = JsonDocument.Parse("""{"response_id":"resp_1","delta":"AQI="}""");
        await protocol.OnEventAsync("response.output_audio.delta", chunk.RootElement, Send, pcm.AddRange);
        using var done = JsonDocument.Parse("""{"response":{"id":"resp_1","status":"completed"}}""");
        Check(await protocol.OnEventAsync("response.done", done.RootElement, Send, pcm.AddRange)
            && pcm.SequenceEqual(new byte[] { 1, 2 }), "only the requested speech response supplies audio");
    }

    private static async Task ReadAloudAsync(CancellationToken token)
    {
        const string url = "wss://api.readaloudai.org/tts";
        var model = new CatalogItem("readaloudai/live/aria", "Aria", null, ["readaloudai"], "speech") { Tags = ["voice", "realtime"] };
        var studio = model with { Id = "readaloudai/studio", Tags = ["realtime"] };
        var moses = model with { Id = "moses/tts/alba", Tags = ["voice"] };
        Check(model.SupportsRealtimeSpeech() && studio.SupportsRealtimeSpeech() && !moses.SupportsRealtimeSpeech()
            && SpeechRoute.Automatic.Resolve(model) == SpeechRoute.WebSocket && SpeechRoute.ApiSpeech.Resolve(model) == SpeechRoute.ApiSpeech,
            "ReadAloud supports explicit HTTP and direct speech while Moses is HTTP only");
        var request = new RealtimeSpeechRequest(model, "Read this.", new()
        {
            Vercel = new(Voice: "other", Speed: 1.2),
            Providers = new() { ["readaloudai"] = new() { ["format"] = "pcm_8000", ["first_chunk_split"] = false } }
        });
        Check(request.Path == "api/realtime/token/readaloudai/live/aria" && request.Credential.Count == 0, "ReadAloud broker takes only the model");
        var now = DateTimeOffset.UtcNow;
        using var lease = Lease(url, "one+use", now.AddSeconds(60));
        var target = request.ReadTarget(lease.RootElement, now);
        Check(target.Uri.AbsoluteUri == url + "?token=one%2Buse" && target.Bearer is null, "ReadAloud uses just the ephemeral query token");
        foreach (var address in new[] { url + "?a=b", "wss://api.readaloudai.org.invalid/tts", "wss://api.readaloudai.org@invalid.test/tts" })
        {
            using var invalid = Lease(address, "secret", now.AddSeconds(60));
            try { request.ReadTarget(invalid.RootElement, now); throw new InvalidOperationException("Accepted an untrusted ReadAloud socket."); }
            catch (ClientFailure) { }
        }

        using var socket = new Socket();
        socket.OnSend = input => Check(input.GetProperty("type").GetString() == "synthesize"
            && input.GetProperty("voice").GetString() == "aria" && input.GetProperty("first_chunk_split").ValueKind == JsonValueKind.False,
            "ReadAloud sends native realtime settings and selects the preset voice");
        socket.Push("""{"type":"chunk_meta","format":"pcm_8000","sample_rate":8000}""", fragment: true);
        socket.Push(new byte[] { 1, 2, 3, 4 }, WebSocketMessageType.Binary, head: 1);
        socket.Push("""{"type":"done"}""");
        var preview = new List<SpeechChunk>();
        var audio = await request.RunAsync(socket, preview.Add, token);
        CheckWav(audio, 8000, [1, 2, 3, 4]);
        Check(preview.Count == 1, "ReadAloud streams completed PCM frames for playback");

        using var interrupted = new Socket();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var sent = new List<string>();
        interrupted.OnSend = input => sent.Add(input.GetProperty("type").GetString()!);
        var speaking = new RealtimeSpeechRequest(studio, "Read this.", new()).RunAsync(interrupted, null, cancellation.Token);
        cancellation.Cancel();
        try { await speaking; throw new InvalidOperationException("ReadAloud speech did not cancel."); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        Check(sent.SequenceEqual(["synthesize", "stop"]), "ReadAloud sends a native stop before closing");

        static JsonDocument Lease(string url, string token, DateTimeOffset expiry) => JsonDocument.Parse(JsonSerializer.Serialize(
            new { url, token, expiresAt = expiry.ToUnixTimeSeconds() }));
    }

    public static async Task RunAsync(CancellationToken token)
    {
        await GiggyRealtimeChecks.RunAsync(token);
        await AddisAsync(token);
        await HasabAsync(token);
        await ReadAloudAsync(token);
        await OpenAIAsync(token);
        await VoiceMakerAsync(token);
        await EvomLabsAndZeligateAsync(token);
        Check(new[] { Deepgram, Cartesia }.All(model => SpeechRoute.Automatic.Resolve(model) == SpeechRoute.WebSocket), "supported tagged speech is realtime by default");
        Check(SpeechRoute.Automatic.Resolve(Deepgram with { Tags = [] }) == SpeechRoute.ApiSpeech
            && SpeechRoute.Automatic.Resolve(Deepgram with { Id = "deepgram/aura-2-thalia-en" }) == SpeechRoute.ApiSpeech
            && SpeechRoute.Automatic.Resolve(Cartesia with { Id = "cartesia/tts/sonic-3.5/voice_1" }) == SpeechRoute.ApiSpeech
            && SpeechRoute.Automatic.Resolve(Cartesia with { Type = "audio" }) == SpeechRoute.ApiSpeech, "tag, type and provider model must match");
        Check(new[] { SpeechRoute.ApiSpeech, SpeechRoute.ApiStream, SpeechRoute.AudioSpeech }.All(route => route.Resolve(Deepgram) == route), "explicit HTTP overrides win");

        var text = new string('a', 999) + "🎧 This is spoken.";
        var deepgram = new RealtimeSpeechRequest(Deepgram, text, new SpeechSettings
        {
            Vercel = new(Speed: .9),
            Providers = new() { ["deepgram"] = new() { ["sample_rate"] = 16000, ["mip_opt_out"] = false } }
        }.Normalized());
        var cartesia = new RealtimeSpeechRequest(Cartesia, "Hallo", new SpeechSettings { Vercel = new(Language: "nl", Speed: 1.1) }.Normalized());
        await LeaseAsync(deepgram, cartesia, token);
        await FishAudioAsync(token);

        using (var socket = new Socket())
        {
            var sent = new List<JsonElement>();
            socket.OnSend = input => sent.Add(input.Clone());
            socket.Push(new byte[] { 1, 2 }, WebSocketMessageType.Binary, head: 1);
            socket.Push(new byte[] { 3, 4 }, WebSocketMessageType.Binary);
            socket.Push("""{"type":"Flushed"}""", fragment: true);
            var preview = new List<SpeechChunk>();
            var audio = await deepgram.RunAsync(socket, preview.Add, token);
            Check(sent.Count == 3 && sent[0].GetProperty("type").ValueEquals("Speak") && sent[1].GetProperty("text").GetString()!.StartsWith("🎧")
                && sent[0].GetProperty("text").GetString() + sent[1].GetProperty("text").GetString() == text && sent[2].GetProperty("type").ValueEquals("Flush"), "Deepgram Speak/Flush preserves text and surrogate pairs");
            Check(preview.Count == 2 && preview.All(chunk => chunk is { MediaType: "audio/pcm", PcmRate: 16000 }), "binary PCM feeds the shared preview");
            CheckWav(audio, 16000, [1, 2, 3, 4]);
        }

        using (var socket = new Socket())
        {
            var sent = new List<JsonElement>();
            socket.OnSend = input =>
            {
                sent.Add(input.Clone());
                if (input.GetProperty("continue").GetBoolean()) return;
                var context = input.GetProperty("context_id").GetString();
                socket.Push("""{"type":"done","context_id":"unrelated"}""");
                socket.Push($$"""{"type":"chunk","context_id":"{{context}}","data":"BQY=","done":true}""", fragment: true);
            };
            var preview = new List<SpeechChunk>();
            var audio = await cartesia.RunAsync(socket, preview.Add, token);
            Check(sent.Count == 2 && sent[0].GetProperty("model_id").ValueEquals("sonic-3.6") && sent[0].GetProperty("language").ValueEquals("nl")
                && sent[0].GetProperty("voice").GetProperty("id").ValueEquals("voice_1") && sent[0].GetProperty("transcript").ValueEquals("Hallo")
                && sent[0].GetProperty("output_format").GetProperty("encoding").ValueEquals("pcm_s16le")
                && sent[1].GetProperty("transcript").ValueEquals("") && !sent[1].GetProperty("continue").GetBoolean(), "Cartesia sends its native context and terminates input");
            Check(preview.Single().PcmRate == 24000, "Cartesia previews only matching context");
            CheckWav(audio, 24000, [5, 6]);
        }

        using (var socket = new Socket())
        {
            socket.Push(new byte[] { 1, 2 }, WebSocketMessageType.Binary);
            socket.CloseFromServer();
            await Fails(() => deepgram.RunAsync(socket, null, token), "closed before completion");
        }
        using (var socket = new Socket())
        {
            socket.Push(new byte[] { 1 }, WebSocketMessageType.Binary);
            socket.Push("""{"type":"Flushed"}""");
            await Fails(() => deepgram.RunAsync(socket, null, token), "incomplete");
        }
        using (var socket = new Socket())
        {
            socket.Push("""{"type":"Error"}""");
            await Fails(() => deepgram.RunAsync(socket, null, token), "reported");
        }
        using (var socket = new Socket())
        using (var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            socket.Push(new byte[] { 1, 2 }, WebSocketMessageType.Binary);
            socket.Push("""{"type":"Flushed"}""");
            try
            {
                await deepgram.RunAsync(socket, _ => cancellation.Cancel(), cancellation.Token);
                throw new InvalidOperationException("Realtime speech: a canceled socket returned a clip.");
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        }
    }

    private static async Task EvomLabsAndZeligateAsync(CancellationToken token)
    {
        var evom = Deepgram with { Id = "evomlabs/loly-3.5" };
        var zeli = Deepgram with { Id = "zeligate/zeli-turbo" };
        var now = DateTimeOffset.UtcNow;
        using var evomLease = JsonDocument.Parse(JsonSerializer.Serialize(new { token = "short_fixture",
            url = "wss://studio.evomlabs.com/ws/tts/stream", expiresAt = now.AddSeconds(60).ToUnixTimeSeconds() }));
        using var zeliLease = JsonDocument.Parse(JsonSerializer.Serialize(new { token = "zsk_temp_fixture",
            url = "wss://voice.zeligate.com/v1/text-to-speech/custom-1/stream-input", expiresAt = now.AddSeconds(60).ToUnixTimeSeconds() }));
        const string text = "Olá 🎧!";
        var evomConfig = new RealtimeSpeechRequest(evom, text, new() { Vercel = new(Voice: "evom-1", Language: "pt") });
        Check(evomConfig.Credential["sessionConfig"]?["providerOptions"]?["evomlabs"]?["text_length"]?.GetValue<int>() == text.Length,
            "Evom Labs reserves precisely the characters sent to its WebSocket");
        Check(evomConfig.ReadTarget(evomLease.RootElement, now).Uri.Query == "?token=short_fixture", "Evom Labs uses only the leased stream token");
        using var evomAccountLease = JsonDocument.Parse(JsonSerializer.Serialize(new { token = "vc_ak_live_never",
            url = "wss://studio.evomlabs.com/ws/tts/stream", expiresAt = now.AddSeconds(60).ToUnixTimeSeconds() }));
        await Fails(() => Task.FromResult(evomConfig.ReadTarget(evomAccountLease.RootElement, now)), "invalid or expired");
        using (var socket = new Socket())
        {
            var input = new List<JsonElement>();
            socket.OnSend = value => input.Add(value.Clone());
            socket.Push("""{"type":"start","sample_rate":24000,"format":"pcm16","channels":1}""");
            socket.Push(new byte[] { 1, 2 }, WebSocketMessageType.Binary, head: 1);
            socket.Push("""{"type":"done"}""");
            var preview = new List<SpeechChunk>();
            var clip = await evomConfig.RunAsync(socket, preview.Add, token);
            Check(input.Single().GetProperty("text").ValueEquals(text) && input[0].GetProperty("language").ValueEquals("pt")
                && clip.Bytes.Length == 46 && preview.Single().PcmRate == 24000, "Evom Labs starts once and reads streamed binary PCM");
        }
        var zeliConfig = new RealtimeSpeechRequest(zeli, text, new() { Vercel = new(Voice: "custom-1"),
            Providers = new() { ["zeligate"] = new() { ["style"] = .3 } } });
        var target = zeliConfig.ReadTarget(zeliLease.RootElement, now);
        Check(target.InputToken == "zsk_temp_fixture" && target.Bearer is null && target.Uri.Query == "?output_format=pcm_24000",
            "Zeligate sends no credential in the URL or handshake headers");
        using (var socket = new Socket())
        {
            var input = new List<JsonElement>();
            socket.OnSend = value => input.Add(value.Clone());
            socket.Push("""{"audio":"AQ==","isFinal":null}""");
            socket.Push("""{"audio":"Ag==","isFinal":true}""");
            var clip = await zeliConfig.RunAsync(socket, null, token, inputToken: target.InputToken);
            Check(input.Count == 3 && input[0].GetProperty("authorization").ValueEquals("Bearer zsk_temp_fixture")
                && input[1].GetProperty("text").ValueEquals(text) && input[2].GetProperty("text").ValueEquals("")
                && clip.Bytes.AsSpan(44).SequenceEqual(new byte[] { 1, 2 }), "Zeligate follows BOS/text/EOS and aligns streamed PCM frames");
        }
        Check(!(evom with { Id = "evomlabs/loli-2.0", Type = "transcription" }).SupportsRealtime(), "Evom Labs is not a live microphone transcriber");
    }

    private static async Task VoiceMakerAsync(CancellationToken token)
    {
        const string id = "voicemaker/tts";
        var model = new CatalogItem(id, "VoiceMaker", null, ["voicemaker"], "speech") { Tags = ["realtime"] };
        Check(SpeechRoute.Automatic.Resolve(model) == SpeechRoute.WebSocket, "VoiceMaker uses the existing direct speech route");
        var request = new RealtimeSpeechRequest(model, "Sannu", new() { Vercel = new(Voice: "okoro", Language: "ha") });
        var now = DateTimeOffset.UtcNow;
        using var lease = JsonDocument.Parse(JsonSerializer.Serialize(new { url = "wss://api.myvoicemaker.ai/dev/v1/tts/stream", token = "vmst_fixture", expiresAt = now.AddSeconds(60).ToUnixTimeSeconds() }));
        var target = request.ReadTarget(lease.RootElement, now);
        Check(request.Path == "api/realtime/token/voicemaker/tts" && target.Uri.Query == "?voice_id=okoro&language=ha"
            && target.Subprotocols.SequenceEqual(["vmk.v1", "vmk.key.vmst_fixture"]), "VoiceMaker speech authenticates with the ephemeral subprotocol only");
        using var socket = new Socket();
        socket.Push("""{"type":"session.begin","sample_rate":24000,"encoding":"pcm_s16le"}""");
        var sent = 0;
        socket.OnSend = frame =>
        {
            if (sent++ == 0) Check(frame.GetProperty("type").ValueEquals("Text") && frame.GetProperty("text").ValueEquals("Sannu"), "VoiceMaker sends text after readiness");
            else
            {
                Check(frame.GetProperty("type").ValueEquals("CloseStream"), "VoiceMaker closes after the script");
                socket.Push("""{"type":"chunk.start","index":0}""");
                socket.Push(new byte[] { 1, 0, 2, 0 }, WebSocketMessageType.Binary, 2);
                socket.Push("""{"type":"chunk.end","index":0}""");
                socket.Push("""{"type":"session.end","reason":"client_close"}""");
            }
        };
        var count = 0;
        await request.RunAsync(socket, _ => count++, token);
        Check(sent == 2 && count == 1, "VoiceMaker speech drains a fragmented PCM message exactly once");
    }

    private static async Task FishAudioAsync(CancellationToken token)
    {
        var model = new CatalogItem("fishaudio/s3-pro", "Fish Audio S3-Pro", null, ["fishaudio"], "speech") { Tags = ["realtime"] };
        Check(model.SupportsRealtimeSpeech() && SpeechRoute.Automatic.Resolve(model) == SpeechRoute.ApiSpeech,
            "Fish Audio direct speech is available without changing the Classic-key HTTP default");
        var request = new RealtimeSpeechRequest(model, "Hello", new SpeechSettings { Vercel = new(Voice: "reference") });
        using var lease = JsonDocument.Parse($$"""{"url":"wss://api.fish.audio/v1/tts/live?model=s3-pro","token":"ek-fish-test","expiresAt":{{DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeSeconds()}}}""");
        var target = request.ReadTarget(lease.RootElement, DateTimeOffset.UtcNow);
        Check(target.Subprotocols.SequenceEqual(new[] { "bearer", "ek-fish-test" }), "Fish Audio only connects with an ephemeral token");
        using var socket = new Socket();
        var sent = new List<JsonElement>();
        socket.OnBinarySend = bytes => { using var packet = FishAudioWire.Decode(bytes); sent.Add(packet.RootElement.Clone()); };
        socket.Push(FishPcm(), WebSocketMessageType.Binary, head: 1);
        socket.Push(MessagePackSerializer.ConvertFromJson("""{"event":"finish","reason":"stop"}"""), WebSocketMessageType.Binary);
        var audio = await request.RunAsync(socket, null, token);
        Check(sent.Select(frame => frame.GetProperty("event").GetString()).SequenceEqual(new[] { "start", "text", "stop" })
            && sent[0].GetProperty("request").GetProperty("reference_id").ValueEquals("reference"), "Fish Audio sends native start, text and stop frames");
        CheckWav(audio, 24000, [1, 2]);
    }

    private static byte[] FishPcm()
    {
        using var writer = new MessagePackWriter();

        writer.WriteMapHeader(2);
        writer.WriteString("event");
        writer.WriteString("audio");
        writer.WriteString("audio");
        writer.WriteBinary(new byte[] { 1, 2 });

        return writer.ToArray();
    }

    private static async Task LeaseAsync(RealtimeSpeechRequest deepgram, RealtimeSpeechRequest cartesia, CancellationToken token)
    {
        var now = DateTimeOffset.UtcNow;
        var expires = now.ToUnixTimeSeconds() + 60;
        int requests = 0;
        using var http = new HttpClient(new Handler(async (request, ct) =>
        {
            requests++;
            var provider = requests == 1 ? "deepgram" : "cartesia";
            var path = requests == 1 ? deepgram.Path : cartesia.Path;
            Check(request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/gateway/" + path
                && request.Headers.CacheControl?.NoStore == true && request.Headers.Contains("X-Test-" + provider)
                && await request.Content!.ReadAsStringAsync(ct) == "{}", "lease uses model-specific gateway path, authorization and empty body");
            return new(HttpStatusCode.OK) { Content = new StringContent(Lease(requests == 1 ? DeepgramUrl : CartesiaUrl, "temporary", expires).GetRawText()) };
        }));
        var api = new StreaikApi(http, new("https://gateway.example.test/gateway/"), (request, access, _) =>
        {
            Check(access.Operation == ApiOperation.Speech && access.Provider == (access.Item == Deepgram ? "deepgram" : "cartesia"), "speech lease authorization context");
            request.Headers.Add("X-Test-" + access.Provider, "fixture");
            return ValueTask.CompletedTask;
        });
        var deepgramTarget = await api.RequestRealtimeSpeechTargetAsync(Deepgram, deepgram, token);
        var cartesiaTarget = await api.RequestRealtimeSpeechTargetAsync(Cartesia, cartesia, token);
        Check(deepgramTarget.Uri.AbsoluteUri == DeepgramUrl + "&encoding=linear16&sample_rate=16000&speed=0.9&mip_opt_out=false"
            && deepgramTarget.Subprotocols.SequenceEqual(["bearer", "temporary"]), "Deepgram native parameters and bearer subprotocol");
        Check(cartesiaTarget.Uri.AbsoluteUri == CartesiaUrl + "&access_token=temporary" && cartesiaTarget.Subprotocols.Length == 0, "Cartesia query lease");

        foreach (var lease in new[] { Lease("wss://other.invalid/", "temporary", expires), Lease(DeepgramUrl + "&override=true", "temporary", expires),
            Lease(DeepgramUrl, "two protocols", expires), Lease(DeepgramUrl, "a,b", expires), Lease(DeepgramUrl, "temporary", expires - 120) })
            await Fails(() => Task.FromResult(deepgram.ReadTarget(lease, now)), "invalid or expired");

        using var expired = new HttpClient(new Handler((request, _) =>
        {
            Check(request.RequestUri!.AbsolutePath.EndsWith(deepgram.Path, StringComparison.Ordinal), "automatic calls the lease endpoint, not HTTP speech");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Lease(DeepgramUrl, "temporary", expires - 120).GetRawText()) });
        }));
        var automatic = new StreaikApi(expired, new("https://gateway.example.test/"), (_, _, _) => ValueTask.CompletedTask);
        await Fails(() => automatic.GenerateSpeechAsync(Deepgram, "Hello", new(), token), "invalid or expired");
        using var timedOut = new HttpClient(new Handler((_, _) => Task.FromCanceled<HttpResponseMessage>(new CancellationToken(true))));
        var timeoutApi = new StreaikApi(timedOut, new("https://gateway.example.test/"), (_, _, _) => ValueTask.CompletedTask);
        await Fails(() => timeoutApi.GenerateSpeechAsync(Deepgram, "Hello", new(), token), "timed out");
        await Fails(() => automatic.GenerateSpeechAsync(Deepgram, "Hello", new() { Vercel = new(OutputFormat: "mp3") }, token), "output format");
    }

    private static JsonElement Lease(string url, string token, long expiresAt) => JsonSerializer.SerializeToElement(new { url, token, expiresAt });

    private static void CheckWav(SpeechAudio audio, int rate, byte[] pcm) =>
        Check(audio is { MediaType: "audio/wav", Format: "wav" } && audio.Bytes.AsSpan().StartsWith("RIFF"u8)
            && BinaryPrimitives.ReadInt32LittleEndian(audio.Bytes.AsSpan(24)) == rate && audio.Bytes[44..].SequenceEqual(pcm), "complete PCM is saved as WAV");

    private static void Check(bool success, string message)
    { if (!success) throw new InvalidOperationException("Realtime speech: " + message); }

    private static async Task Fails(Func<Task> action, string message)
    {
        try { await action(); }
        catch (ClientFailure error) when (error.Message.Contains(message, StringComparison.OrdinalIgnoreCase)) { return; }
        throw new InvalidOperationException("Realtime speech: expected failure: " + message);
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken); }
}

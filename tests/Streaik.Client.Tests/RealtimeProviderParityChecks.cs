using System.Text.Json;
using Streaik.Client;
using static RealtimeTranscriptionChecks;

internal static class RealtimeProviderParityChecks
{
    internal static async Task RunAsync(CancellationToken token)
    {
        await Reson8Async(token);
        await AquaVoiceAsync(token);
        await PhonicAsync(token);
        await NovaAsync(token);
        await ShihabAsync(token);
        await DeepLAsync(token);
        await MistralAsync(token);
        await PalabraPreviewAsync(token);
        await OpperAsync(token);
    }

    private static async Task AquaVoiceAsync(CancellationToken token)
    {
        const string url = "wss://api.aquavoice.com/v1/dictations/ws";
        var model = Catalog("aquavoice/dictation", "transcription");
        Check(model.SupportsRealtime() && !Catalog("aquavoice/avalon-2", "transcription").SupportsRealtime());
        var request = new RealtimeTranscriptionRequest(model, "aquavoice", "nl", native: new() { ["context"] = new System.Text.Json.Nodes.JsonObject { ["app"] = "Test" } });
        var now = DateTimeOffset.UtcNow;
        var lease = JsonSerializer.SerializeToElement(new { url, token = "aqcs_short", expiresAt = now.AddSeconds(55).ToUnixTimeSeconds() });
        var target = request.ReadTarget(lease, now);
        Check(target.Uri.Query.Contains("input_format=pcm_16000") && !target.Uri.Query.Contains("aqcs_") && target.Subprotocols.SequenceEqual(["aqua", "aqcs_short"]));
        Reject(() => request.ReadTarget(lease, now.AddMinutes(1)));
        using var socket = new ScriptedSocket();
        using var stop = new CancellationTokenSource();
        var context = false;
        socket.Push("""{"type":"dictation.started","request_id":"r"}""");
        socket.OnBinarySend = _ => { Check(context); stop.Cancel(); };
        socket.OnSend = frame =>
        {
            if (frame.GetProperty("type").ValueEquals("input.context")) { context = true; return; }
            Check(frame.GetProperty("type").ValueEquals("input.close"));
            socket.Push("""{"type":"dictation.partial","text":"draft"}""");
            socket.Push("""{"type":"dictation.done","text":"Hi.","audio_duration_ms":3200,"request_id":"r"}""", fragment: true);
        };
        var result = await new RealtimeTranscriptionSession(socket, request).RunAsync(new AudioSource(new byte[8]), stop.Token, token, token);
        Check(result.Text == "Hi." && result.DurationInSeconds == 3.2 && result.Usage?.GetProperty("audio_duration_ms").GetInt32() == 3200);
        Check(result.GatewayCost == 10m * .49m / 3600m);
    }

    private static async Task Reson8Async(CancellationToken token)
    {
        const string url = "wss://api.reson8.dev/v1/speech-to-text/realtime";
        var model = Catalog("reson8/rumble-2", "transcription");
        Check(model.SupportsRealtime() && RealtimeTranscriptionModels.SupportsChatTurns(model));
        Check(!Catalog("returnzero/whisper", "transcription").SupportsRealtime());
        Check(!Catalog("reson8/rumble-2-flash", "transcription").SupportsRealtime());
        var request = new RealtimeTranscriptionRequest(model, "reson8", "nl", native: new() { ["diarize"] = true, ["max_speakers"] = 3 });
        var now = DateTimeOffset.UtcNow;
        var target = request.ReadTarget(Lease(url), now);
        Check(target.Uri.Query.Contains("diarize=true") && !target.Uri.Query.Contains("fixture") && target.Subprotocols.SequenceEqual(["bearer", "fixture"]));
        Reject(() => request.ReadTarget(Lease(url + "?token=bad"), now));
        using var socket = new ScriptedSocket();
        using var stop = new CancellationTokenSource();
        socket.OnBinarySend = _ => stop.Cancel();
        socket.OnSend = frame =>
        {
            Check(frame.GetProperty("type").ValueEquals("flush_request") && frame.GetProperty("id").ValueEquals("stop"));
            socket.Push("""{"type":"flush_confirmation","id":"unrelated"}""");
            socket.Push("""{"type":"transcript","is_final":false,"text":"draft"}""");
            socket.Push("""{"type":"transcript","is_final":true,"text":"Hello","speaker_id":0,"start_ms":120,"duration_ms":880}""");
            socket.Push("""{"type":"flush_confirmation","id":"stop"}""");
        };
        var result = await new RealtimeTranscriptionSession(socket, request).RunAsync(new AudioSource(new byte[8]), stop.Token, token, token);
        Check(result.Text == "Hello" && result.Segments.Single().Speaker == "0" && result.Usage is null && result.GatewayCost is null);
        var turns = new RealtimeTranscriptionRequest(model, "reson8", null, chat: true, native: new() { ["diarize"] = true });
        var turnUrl = turns.ReadTarget(Lease(url), now).Uri;
        Check(turnUrl.AbsolutePath.EndsWith("/turns") && !turnUrl.Query.Contains("diarize") && !turnUrl.Query.Contains("interim"));
        var transcript = new Reson8Transcript(true);
        var committed = new List<string>();
        var sink = new ProgressSink<string>(committed.Add);
        foreach (var frame in new[] { """{"type":"turn_start"}""", """{"type":"turn_end_candidate","text":"draft"}""",
            """{"type":"turn_end_candidate","text":"final"}""", """{"type":"turn_end"}""", """{"type":"turn_end"}""" })
            transcript.Receive(Json(frame), false, null, sink, null);
        Check(committed.SequenceEqual(["final"]) && transcript.Flush.Count == 1);
    }

    private static async Task PhonicAsync(CancellationToken token)
    {
        const string model = "phonic/agents/main/help", url = "wss://api.phonic.ai/v1/sts/ws";
        Check(Catalog(model, "audio").SupportsPhonic());
        Check(PhonicChat.Recoverable(1001, "restarting") && !PhonicChat.Recoverable(1001, null) && !PhonicChat.Recoverable(4800, null));
        var target = PhonicChat.Target(Lease(url, "ph_session_temporary"), DateTimeOffset.UtcNow, "c/1");
        Check(target.Query.Contains("reconnect_conv_id=c%2F1"));
        using var initial = new ScriptedSocket { ServerCloseStatus = (System.Net.WebSockets.WebSocketCloseStatus)1012 };
        using var resumed = new ScriptedSocket();
        var sent = System.Threading.Channels.Channel.CreateUnbounded<JsonElement>();
        initial.OnSend = resumed.OnSend = frame => sent.Writer.TryWrite(frame.Clone());
        var count = 0; var approvals = 0;
        var tool = new LocalTool("lookup", "Lookup", Json("""{"type":"object","properties":{},"required":[],"additionalProperties":false}"""),
            (_, _, _) => { count++; return ValueTask.FromResult<object>(new { result = "ok" }); }) { RequiresReview = true };
        var (config, tools) = PhonicChat.Setup(model, null, "Help", [tool], ChatToolChoice.Automatic);
        await using var session = new PhonicChat(initial, (id, _) =>
        {
            Check(id == "c/1"); return Task.FromResult<System.Net.WebSockets.WebSocket>(resumed);
        }, tools, new([], null!, "test", "active"), new(), new(), (_, _) => Task.FromResult(++approvals > 1), token);
        initial.Push("""{"type":"conversation_created","conversation_id":"c/1"}""");
        initial.Push("""{"type":"ready_to_start_conversation"}""");
        await session.StartAsync(config, token);
        var first = await sent.Reader.ReadAsync(token);
        Check(first.GetProperty("agent").ValueEquals("help") && first.GetProperty("tools")[0].GetProperty("tool_schema").GetProperty("function").GetProperty("strict").GetBoolean());
        var updates = new System.Collections.Concurrent.ConcurrentQueue<RealtimeChatUpdate>();
        var receiving = session.ReceiveTurnsAsync(new ProgressSink<RealtimeChatUpdate>(updates.Enqueue));
        const string call = """{"type":"tool_call","tool_call_id":"first","tool_name":"lookup","parameters":{}}""";
        initial.Push(call);
        var denied = await sent.Reader.ReadAsync(token);
        Check(count == 0 && denied.GetProperty("output").GetProperty("error").GetString()!.Contains("declined"));
        initial.CloseFromServer();
        resumed.Push("""{"type":"conversation_reconnected"}""");
        resumed.Push(call); resumed.Push(call.Replace("first", "second"));
        var answer = await sent.Reader.ReadAsync(token);
        Check(answer.GetProperty("type").ValueEquals("tool_call_output") && answer.GetProperty("tool_call_id").ValueEquals("second")
            && !answer.GetProperty("output").TryGetProperty("error", out _));
        resumed.Push("""{"type":"input_text","language":"en","text":"Hi"}""");
        resumed.Push("""{"type":"user_finished_speaking"}""");
        resumed.Push("""{"type":"input_text","language":"en","text":" there"}""");
        resumed.Push("""{"type":"assistant_started_speaking"}""");
        resumed.Push("""{"type":"audio_chunk","audio":"/38AQA==","text":"Hello there"}""");
        resumed.Push("""{"type":"interrupted_response","text":"Hello"}""");
        resumed.Push("""{"type":"assistant_ended_conversation"}""");
        await receiving;
        Check(count == 1 && approvals == 2 && !sent.Reader.TryRead(out _));
        Check(updates.Any(u => u.Message is { } row && PortableConversations.Text(row) == "Hi there"));
        Check(updates.Any(u => u.Message is { } row && PortableConversations.Text(row) == "Hello"));
        Check(!updates.Any(u => u.Message is { } row && PortableConversations.HasRealtimeUsage(row)));
    }

    private static async Task PalabraPreviewAsync(CancellationToken token)
    {
        var model = Catalog("palabraai/tts", "speech");
        Check(SpeechRoutes.ForPreview(model) == SpeechRoute.WebSocket
            && SpeechRoutes.ForPreview(Catalog("mistral/voxtral-mini-tts-3-0", "speech")) == SpeechRoute.ApiSpeech
            && SpeechRoutes.ForPreview(Catalog("openai/gpt-realtime", "speech")) == SpeechRoute.WebSocket);
        const string text = "Hallo, zo klinkt mijn stem.";
        var config = new RealtimeSpeechRequest(model, text, new() { Route = SpeechRoute.WebSocket, Vercel = new() { Language = "nl" } });
        Check(config.Path == "api/realtime/token/palabraai/tts" && config.Credential["sessionConfig"]?["providerOptions"]?["palabraai"]?["single_use"]?.GetValue<bool>() == true);
        var target = config.ReadTarget(Lease("wss://stream.palabra.ai/tts-api/v1/text-to-speech/stream"), DateTimeOffset.UtcNow);
        Check(target.Uri.Host == "stream.palabra.ai" && target.Uri.Query == "?token=fixture");
        using var socket = new ScriptedSocket();
        var frames = 0;
        socket.OnSend = input =>
        {
            frames++;
            if (input.GetProperty("type").ValueEquals("init"))
            {
                Check(input.GetProperty("language").ValueEquals("nl") && input.GetProperty("output").GetProperty("sample_rate").GetInt32() == 24000);
                socket.Push("""{"message_type":"init_response"}""");
                return;
            }
            Check(input.GetProperty("text").ValueEquals(text) && input.GetProperty("is_eos").GetBoolean());
            socket.Push(JsonSerializer.Serialize(new { message_type = "audio_chunk", data = new {
                generation_id = input.GetProperty("generation_id").GetString(), audio = "AQIDBA==", size = 4, last_chunk = true } }));
        };
        var clip = await config.RunAsync(socket, null, token);
        Check(frames == 2 && clip.Bytes.SequenceEqual(SpeechWire.PcmWave([1, 2, 3, 4], 24000)));
    }

    private static async Task ShihabAsync(CancellationToken token)
    {
        const string url = "wss://api.shihab.co.uk/v1/listen/stream";
        var model = Catalog("shihab/shihab-asr-v1", "transcription");
        Check(model.SupportsRealtime() && RealtimeTranscriptionModels.SupportsChatTurns(model) && !(model with { Tags = [] }).SupportsRealtime());
        Check(!Catalog("sm/sm-asr-v1", "transcription").SupportsRealtime() && !Catalog("shihab/shihab-tts-v1", "transcription").SupportsRealtime());
        var config = new RealtimeTranscriptionRequest(model, "shihab", "ar-PS", chat: true);
        var now = DateTimeOffset.UtcNow;
        var lease = Lease(url, "sht_fixture");
        var target = config.ReadTarget(lease, now);
        Check(config.Path == "api/realtime/token/shihab/shihab-asr-v1" && target.Subprotocols.SequenceEqual(new[] { "token", "sht_fixture" }));
        Check(target.Uri.Query.Contains("language=ar-PS&endpointing=500&vad_events=true") && !target.Uri.Query.Contains("sht_"));
        Reject(() => config.ReadTarget(Lease(url, "shk_live_fixture"), now));
        Reject(() => config.ReadTarget(Lease(url + "?token=bad", "sht_fixture"), now));
        Reject(() => config.ReadTarget(lease, now.AddMinutes(2)));
        Reject(() => config.ReadTarget(Lease("wss://example.test/v1/listen/stream", "sht_fixture"), now));
        const string first = """{"type":"Results","is_final":true,"start":0,"duration":1,"transcript":"one"}""";
        const string last = """{"type":"Results","is_final":true,"speech_final":true,"start":1,"duration":1,"transcript":"two"}""";
        const string finished = """{"type":"Finished","request_id":"req_1","audio_seconds":2.1,"billed_seconds":3,"cost_usd":"0.0009"}""";
        var transcript = new NovaDeepLTranscript(config);
        var turns = new List<string>();
        var sink = new ProgressSink<string>(turns.Add);
        foreach (var packet in new[] { first, first, last, last, """{"type":"UtteranceEnd","last_word_end":2}""" })
            Check(!transcript.Receive(Json(packet), false, null, sink));
        Check(turns.SequenceEqual(new[] { "one two" }));
        using var socket = new ScriptedSocket();
        using var stop = new CancellationTokenSource();
        var source = new AudioSource(new byte[8]);
        var sent = new List<string>();
        socket.OnBinarySend = frame => { Check(frame.Length == 8); stop.Cancel(); };
        socket.OnSend = packet =>
        {
            sent.Add(packet.GetProperty("type").GetString()!);
            if (sent.Count != 2) return;
            socket.Push("""{"type":"Metadata","request_id":"req_1"}""");
            socket.Push(first); socket.Push(last); socket.Push(finished);
        };
        var usage = 0;
        var session = new RealtimeTranscriptionSession(socket, config) { ReportUsage = (sample, shape) =>
            { Check(shape == "shihab" && sample.GetProperty("billed_seconds").GetInt32() == 3); usage++; } };
        var result = await session.RunAsync(source, stop.Token, token, token, utterances: sink);
        Check(sent.SequenceEqual(new[] { "Finalize", "CloseStream" }) && turns.Count == 1 && usage == 1);
        Check(source.Disposed && source.SampleRate == 16000 && result.Text == "one two" && result.Segments.Length == 2
            && result.DurationInSeconds == 2.1 && result.GatewayCost == 0.0009m);

        using var failing = new ScriptedSocket();
        var interrupted = false;
        var capture = new AudioSource(new byte[8]);
        failing.OnBinarySend = _ =>
        {
            failing.Push("""{"type":"SpeechStarted","timestamp":0.1}""", fragment: true);
            failing.Push("""{"type":"Results","is_final":false,"start":0,"duration":1,"transcript":"draft"}""");
            failing.Push("""{"type":"Error","code":"insufficient_credits"}""");
        };
        var failed = new RealtimeTranscriptionSession(failing, config) { SpeechStarted = () => interrupted = true };
        try
        {
            await failed.RunAsync(capture, token, token, token, utterances: sink);
            throw new InvalidOperationException("Expected the Shihab error to end the stream.");
        }
        catch (ClientFailure) { Check(interrupted && capture.Disposed && turns.Count == 1); }
    }

    private static async Task NovaAsync(CancellationToken token)
    {
        var model = Catalog("deepgram/nova-3", "transcription");
        Check(model.SupportsRealtime() && RealtimeTranscriptionModels.SupportsChatTurns(model) && !(model with { Tags = [] }).SupportsRealtime());
        var config = new RealtimeTranscriptionRequest(model, "deepgram", "nl", chat: true);
        var target = config.ReadTarget(Lease("wss://api.deepgram.com/v1/listen?model=nova-3"), DateTimeOffset.UtcNow);
        Check(target.Uri.Query.Contains("&language=nl&endpointing=500") && target.Subprotocols.SequenceEqual(new[] { "bearer", "fixture" }));
        Reject(() => config.ReadTarget(Lease("wss://api.deepgram.com/v1/listen?model=nova-2"), DateTimeOffset.UtcNow));

        using var socket = new ScriptedSocket();
        using var stop = new CancellationTokenSource();
        var source = new AudioSource(new byte[8]);
        socket.OnBinarySend = frame => { Check(frame.Length == 8); stop.Cancel(); };
        socket.OnSend = packet =>
        {
            Check(packet.GetProperty("type").ValueEquals("CloseStream"));
            socket.Push("""{"type":"Results","is_final":true,"start":0,"duration":0.4,"channel":{"alternatives":[{"transcript":"Final.","languages":["nl"]}]}}""");
            socket.Push("""{"type":"Metadata","duration":0.5}""");
        };
        var result = await new RealtimeTranscriptionSession(socket, config).RunAsync(source, stop.Token, token, token);
        Check(source.SampleRate == 16000 && source.Disposed && result.Text == "Final." && result.Language == "nl"
            && result.Segments.Single().EndSecond == 0.4 && result.DurationInSeconds == 0.5);
        var turns = new List<string>();
        var receive = new NovaDeepLTranscript(config);
        var final = Json("""{"type":"Results","is_final":true,"speech_final":true,"start":0,"duration":0.4,"channel":{"alternatives":[{"transcript":"Once."}]}}""");
        receive.Receive(final, false, null, new ProgressSink<string>(turns.Add));
        receive.Receive(final, false, null, new ProgressSink<string>(turns.Add));
        Check(turns.SequenceEqual(new[] { "Once." }));
    }

    private static async Task DeepLAsync(CancellationToken token)
    {
        var model = Catalog("deepl/voice-realtime/translate-to/NL", "transcription");
        Check(model.SupportsRealtime() && !Catalog(model.Id, "audio").SupportsRealtime());
        var config = new RealtimeTranscriptionRequest(model, "deepl", null);
        var target = config.ReadTarget(Lease("wss://voice.deepl.com/live?route=eu"), DateTimeOffset.UtcNow);
        Check(target.Uri.Query == "?route=eu&token=fixture");
        Reject(() => config.ReadTarget(Lease("wss://voice.deepl.com.example/live"), DateTimeOffset.UtcNow));
        Reject(() => config.ReadTarget(Lease("wss://voice.deepl.com/live?%74oken=old"), DateTimeOffset.UtcNow));
        using var socket = new ScriptedSocket();
        using var stop = new CancellationTokenSource();
        var sizes = new List<int>();
        const string concluded = """{"target_transcript_update":{"language":"nl","concluded":[{"text":"Hallo.","start_time":100,"end_time":700}],"tentative":[]}}""";
        socket.OnSend = packet =>
        {
            if (packet.TryGetProperty("source_media_chunk", out var chunk))
            {
                sizes.Add(chunk.GetProperty("data").GetBytesFromBase64().Length);
                stop.Cancel();
                return;
            }
            Check(packet.TryGetProperty("end_of_source_media", out _));
            socket.Push("""{"target_transcript_update":{"language":"de","concluded":[{"text":"Wrong.","start_time":100,"end_time":700}],"tentative":[]}}""");
            socket.Push(concluded);
            socket.Push(concluded);
            socket.Push("""{"end_of_stream":{}}""");
        };
        var result = await new RealtimeTranscriptionSession(socket, config).RunAsync(new AudioSource(new byte[3204]), stop.Token, token, token);
        Check(sizes.SequenceEqual(new[] { 3200, 4 }) && result.Text == "Hallo." && result.Segments.Single().StartSecond == 0.1);
    }

    private static async Task MistralAsync(CancellationToken token)
    {
        const string id = "mistral/voxtral-mini-tts-3-0";
        var model = Catalog(id, "speech");
        Check(model.SupportsRealtimeSpeech() && SpeechRoute.Automatic.Resolve(model) == SpeechRoute.WebSocket
            && !RealtimeTranscriptionModels.SupportsChatTurns(Catalog("mistral/voxtral-mini-transcribe-realtime-3-0", "transcription")));
        var config = new RealtimeSpeechRequest(model, "Hello", new());
        const string url = "wss://api.mistral.ai/v1/audio/speech/realtime?model=voxtral-mini-tts-3-0";
        var now = DateTimeOffset.UtcNow;
        Check(config.ReadTarget(Lease(url, "rt_fixture"), now).Subprotocols.SequenceEqual(new[] { "realtime", "rt_fixture" }));
        Reject(() => config.ReadTarget(Lease(url, "rt_fixture"), now.AddMinutes(2)));
        using var socket = new ScriptedSocket();
        var audio = SpeechWire.PcmWave([1, 2, 3, 4], 22050);
        socket.Push("""{"type":"session.created"}""");
        socket.OnSend = packet =>
        {
            switch (packet.GetProperty("type").GetString())
            {
                case "session.update":
                    Check(packet.GetProperty("session").GetProperty("voice").ValueEquals("voice_447"));
                    socket.Push("""{"type":"session.updated","session":{"voice":"voice_447","streaming_mode":"responsive","response_format":"wav"}}""");
                    break;
                case "input_text.append": Check(packet.GetProperty("text").ValueEquals("Hello")); break;
                case "input_text.end":
                    foreach (var bytes in new[] { audio[..9], audio[9..45], audio[45..] })
                        socket.Push(JsonSerializer.Serialize(new { type = "speech.audio.delta", audio_data = Convert.ToBase64String(bytes) }));
                    socket.Push("""{"type":"speech.audio.done"}""");
                    break;
                default: Check(false); break;
            }
        };
        var preview = new List<SpeechChunk>();
        var result = await config.RunAsync(socket, preview.Add, token);
        Check(preview.SelectMany(chunk => chunk.Bytes).SequenceEqual(new byte[] { 1, 2, 3, 4 }) && result.Bytes.SequenceEqual(audio));
    }

    private static async Task OpperAsync(CancellationToken token)
    {
        var model = Catalog("opperai/vendor/realtime", "audio");
        Check(model.SupportsChat() && !Catalog(model.Id, "transcription").SupportsChat());
        var now = DateTimeOffset.UtcNow;
        var lease = JsonSerializer.SerializeToElement(new { value = "fixture", expires_at = now.AddSeconds(60).ToUnixTimeSeconds() });
        var target = AgentVoiceChat.ReadOpperTarget(lease, now);
        Check(target.Uri.AbsoluteUri == "wss://api.opper.ai/v3/realtime" && target.Subprotocols.Single() == "opper-ticket.fixture");
        Reject(() => AgentVoiceChat.ReadOpperTarget(lease, now.AddMinutes(2)));
        var calls = 0;
        var tool = new LocalTool("lookup", "Fixture lookup", Json("""{"type":"object"}"""), (input, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return ValueTask.FromResult<object>(new { value = input.GetProperty("value").GetInt32() });
        }) { ReturnsToolContent = true };
        using var socket = new ScriptedSocket();
        var replied = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        socket.OnSend = packet =>
        {
            switch (packet.GetProperty("type").GetString())
            {
                case "session.start":
                    socket.Push("""{"type":"session.started","audio_format":"pcm16","input_sample_rate":16000,"output_sample_rate":24000}""");
                    break;
                case "text.input": Check(packet.GetProperty("text").ValueEquals("Hello")); break;
                case "tool.result":
                    if (packet.GetProperty("tool_call_id").ValueEquals("call-1"))
                        replied.TrySetResult(packet.GetProperty("tool_result").Clone());
                    break;
                default: Check(false); break;
            }
        };
        var context = new LocalToolContext([model], new LocalState(Path.GetTempPath()), "fixture", "chat");
        await using var chat = new AgentVoiceChat(socket, model, new Dictionary<string, LocalTool> { [tool.Name] = tool }, context, new(), token);
        await chat.StartAsync(token);
        Check(chat.Audio.SampleRate == 24000 && await chat.SendPromptAsync("Hello"));
        const string invoke = """{"type":"tool.call","tool_call_id":"call-1","tool_name":"lookup","tool_arguments":{"value":2}}""";
        socket.Push(invoke);
        socket.Push(invoke);
        socket.Push("""{"type":"audio.delta","audio":"/38="}""");
        socket.Push("""{"type":"speech.started"}""");
        socket.Push("""{"type":"audio.delta","audio":"/38="}""");
        socket.Push("""{"type":"text.delta","delta":"Answer"}""");
        socket.Push("""{"type":"response.completed"}""");
        var updates = new List<RealtimeChatUpdate>();
        var receive = chat.ReceiveTurnsAsync(new ProgressSink<RealtimeChatUpdate>(update =>
        {
            updates.Add(update);
            var sample = new float[1]; chat.Audio.Render(sample); Check(sample[0] == 0);
        }));
        var result = await replied.Task.WaitAsync(token);
        Check(result.TryGetProperty("value", out var value) && value.GetInt32() == 2);
        socket.Push("""{"type":"session.ended"}""");
        await receive;
        Check(calls == 1 && updates.Count == 2 && updates[1].TurnComplete && updates[0].Message?.Id == updates[1].Message?.Id);
    }

    private static CatalogItem Catalog(string id, string type) => new(id, id, null, [id.Split('/')[0]], type) { Tags = ["realtime"] };
    private static JsonElement Json(string value) { using var doc = JsonDocument.Parse(value); return doc.RootElement.Clone(); }
    private static JsonElement Lease(string url, string token = "fixture") => JsonSerializer.SerializeToElement(new { url, token, expiresAt = DateTimeOffset.UtcNow.AddSeconds(60).ToUnixTimeSeconds() });
    private static void Check(bool success) { if (!success) throw new InvalidOperationException("Realtime provider parity assertion failed."); }
    private static void Reject(Func<RealtimeSocketTarget> read) { try { _ = read(); } catch (ClientFailure) { return; } Check(false); }
    private sealed class ProgressSink<T>(Action<T> report) : IProgress<T> { public void Report(T value) => report(value); }
}

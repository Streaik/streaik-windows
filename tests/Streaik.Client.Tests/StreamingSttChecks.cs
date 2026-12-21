using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Client;
using static RealtimeTranscriptionChecks;

internal static class StreamingSttChecks
{
    private sealed record Scenario(string Id, string Url, string Secret, string? Ready, string Partial, string Final, string? Done);
    private static readonly Scenario[] Scenarios =
    [
        new("assemblyai/universal-3-6-pro", "wss://streaming.assemblyai.com/v3/ws?sample_rate=16000&speech_model=universal-3-6-pro", "temporary",
            """{"type":"Begin","configuration":{"model":"universal-3-6-pro"}}""",
            """{"type":"Turn","turn_order":0,"end_of_turn":false,"transcript":"Draft"}""",
            """{"type":"Turn","turn_order":0,"end_of_turn":true,"turn_is_formatted":true,"transcript":"Final.","words":[{"start":200,"end":800}]}""",
            """{"type":"Termination","audio_duration_seconds":1}"""),
        new("assemblyai/universal-3-6-pro", "wss://streaming.eu.assemblyai.com/v3/ws?sample_rate=16000&speech_model=universal-3-6-pro", "temporary",
            """{"type":"Begin","configuration":{"model":"universal-3-6-pro"}}""",
            """{"type":"Turn","turn_order":0,"end_of_turn":false,"transcript":"Draft"}""",
            """{"type":"Turn","turn_order":0,"end_of_turn":true,"turn_is_formatted":true,"transcript":"Final.","words":[{"start":200,"end":800}]}""",
            """{"type":"Termination","audio_duration_seconds":1}"""),
        new("elevenlabs/scribe_v3_live", "wss://api.elevenlabs.io/v1/speech-to-text/realtime?model_id=scribe_v3_live", "single-use",
            """{"message_type":"session_started"}""", """{"message_type":"partial_transcript","text":"Draft"}""",
            """{"message_type":"committed_transcript","segment_index":0,"text":"Final."}""", null),
        new("soniox/stt-rt-v6", "wss://stt-rt.soniox.com/transcribe-websocket", "snx_temp_fixture.key", null,
            """{"tokens":[{"text":"Draft","is_final":false}]}""",
            """{"seq":1,"tokens":[{"text":"Final.","is_final":true},{"text":"<end>","is_final":true}]}""",
            """{"seq":2,"tokens":[{"text":"<fin>","is_final":true}],"finished":true,"total_audio_proc_ms":1000}"""),
        new("gladia/solaria-3", "wss://eu.api.gladia.io/v2/live?token=short%2Blived&hint=raw", "session-id", """{"type":"start_recording"}""",
            """{"type":"transcript","data":{"id":"a","is_final":false,"utterance":{"text":"Draft"}}}""",
            """{"type":"transcript","data":{"id":"a","is_final":true,"utterance":{"text":"Final.","start":0.2,"end":0.8}}}""",
            """{"type":"end_session"}""")
    ];

    internal static async Task RunAsync(CancellationToken token)
    {
        foreach (var scenario in Scenarios)
        {
            var provider = scenario.Id.Split('/')[0];
            var model = new CatalogItem(scenario.Id, scenario.Id, null, [provider], "transcription") { Tags = ["realtime"] };
            Check(model.SupportsRealtime() && RealtimeTranscriptionModels.SupportsChatTurns(model), scenario, "tagged transcription is selectable");
            Check(!(model with { Tags = [] }).SupportsRealtime() && !(model with { Type = "audio" }).SupportsRealtime(), scenario, "wrong tags/type rejected");
            var profile = new AppAgentDefinition("Voice", "", "") { Models = [new(model.Id)] };
            Check(ChatTranscriber.Choose([model], null, profile)?.Model == model, scenario, "standard chat selects the configured transcriber");
            var request = new RealtimeTranscriptionRequest(model, provider, "nl");
            var chat = new RealtimeTranscriptionRequest(model, provider, "nl", chat: true);
            ValidateCredential(scenario, request, chat);
            ValidateTurns(scenario, chat);
            await StopAsync(scenario, request, token);
            await CancelAsync(scenario, request, token);
            if (provider == "gladia")
            {
                var batch = model with { Id = "gladia/solaria-1" };
                Check(!batch.SupportsRealtime() && !RealtimeTranscriptionModels.SupportsChatTurns(batch), scenario, "Solaria 1 cannot go live even with a stale tag");
                Check(TranscriptionRoute.ApiTranscriptions.SupportsFile(model) && TranscriptionRoute.ApiTranscriptions.SupportsFile(batch),
                    scenario, "both Solaria models remain selectable for files");
                Check(ProviderDirectory.Form(model, "transcription", "websocket") is not null &&
                    ProviderDirectory.Form(model, "transcription", "/api/transcriptions") is not null, scenario, "independent live and file settings");
                var native = JsonNode.Parse("""{"profile":"precise","language_config":{"languages":["en","fr"],"code_switching":true}}""")!.AsObject();
                var configured = new RealtimeTranscriptionRequest(model, provider, "nl", native: native).Body()["sessionConfig"]!["providerOptions"]![provider]!;
                Check(configured["profile"]?.GetValue<string>() == "precise" && JsonNode.DeepEquals(configured["language_config"], native["language_config"]),
                    scenario, "native language and profile settings are forwarded verbatim");
                await DisconnectBeforeEndAsync(scenario, request, token);
            }
        }
    }

    private static void ValidateCredential(Scenario scenario, RealtimeTranscriptionRequest request, RealtimeTranscriptionRequest chat)
    {
        var now = DateTimeOffset.UtcNow;
        JsonElement Lease(string url, string value, int seconds) => JsonSerializer.SerializeToElement(new
            { url, token = value, expiresAt = now.AddSeconds(seconds).ToUnixTimeSeconds() });
        var lease = Lease(scenario.Url, scenario.Secret, 60);
        var target = request.ReadTarget(lease, now);
        var options = chat.Body()["sessionConfig"]!["providerOptions"]![request.Provider]!;
        switch (request.Provider)
        {
            case "assemblyai":
                Check(target.Uri.Query.Contains("language_codes="), scenario, "Universal 3.6 accepts language steering"); break;
            case "elevenlabs":
                Check(target.Uri.Query.Contains("commit_strategy=manual") && chat.ReadTarget(lease, now).Uri.Query.Contains("commit_strategy=vad"), scenario, "Scribe commit strategy"); break;
            case "soniox":
                Check(target.Bearer == scenario.Secret && target.Uri.Query.Length == 0 && target.Subprotocols.Length == 0, scenario, "Soniox temporary key uses handshake");
                Reject(Lease(scenario.Url, "long-lived-key", 60)); break;
            case "gladia":
                Check(target.Uri.AbsoluteUri == scenario.Url && target.Bearer is null && target.Subprotocols.Length == 0, scenario, "signed URL used unchanged");
                Check(options["messages_config"]!["receive_partial_transcripts"]!.GetValue<bool>() &&
                    options["messages_config"]!["receive_lifecycle_events"]!.GetValue<bool>() &&
                    options["finals"]?.GetValue<string>() == "end_of_turn" && options["end_of_turn"]?.GetValue<bool>() == true,
                    scenario, "Connect message settings");
                Check(request.ReadTarget(Lease(scenario.Url.Replace("eu.api", "us.api"), scenario.Secret, 60), now).Uri.Host == "us.api.gladia.io",
                    scenario, "US Connect on the same contract");
                Reject(Lease(scenario.Url + "&%74oken=duplicate", scenario.Secret, 60));
                Reject(Lease("wss://api.gladia.io/v2/live?token=legacy", scenario.Secret, 60));
                Reject(Lease("wss://eu.api.gladia.io/v2/live?token=+", scenario.Secret, 60)); break;
        }
        Reject(Lease(scenario.Url, scenario.Secret, -1));
        Reject(Lease("wss://gladia.io.example.test/v2/live?token=fixture", scenario.Secret, 60));

        void Reject(JsonElement value)
        {
            try { request.ReadTarget(value, now); }
            catch (ClientFailure) { return; }
            Check(false, scenario, "invalid credential accepted");
        }
    }

    private static void ValidateTurns(Scenario scenario, RealtimeTranscriptionRequest request)
    {
        var received = new List<string>();
        var processor = new StreamingSttTranscript(request);
        var progress = new ProgressSink<string>(received.Add);
        Feed(scenario.Partial);
        Feed("""{"message_type":"eager_end_of_turn","text":"Never submit"}""");
        Feed("""{"message_type":"turn_resumed"}""");
        Check(received.Count == 0, scenario, "no speculative chat messages");
        Feed(scenario.Final);
        Feed(scenario.Final);
        Check(received.SequenceEqual(["Final."]), scenario, "one message per confirmed turn");

        void Feed(string raw)
        {
            using var eventJson = JsonDocument.Parse(raw);
            processor.Receive(eventJson.RootElement, false, null, progress);
        }
    }

    private static async Task StopAsync(Scenario scenario, RealtimeTranscriptionRequest request, CancellationToken token)
    {
        using var stop = new CancellationTokenSource();
        using var socket = new ScriptedSocket();
        if (request.Provider != "gladia" && scenario.Ready is { } ready) socket.Push(ready);
        var frames = new List<int>();
        var updates = new List<RealtimeTranscriptionUpdate>();
        var listening = false;
        var terminators = 0;
        socket.OnBinarySend = frame => Audio(frame.Length);
        socket.OnTextSend = text =>
        {
            if (request.Provider == "soniox" && text.Length == 0) { Finish(); return; }
            using var envelope = JsonDocument.Parse(text);
            var root = envelope.RootElement;
            if (request.Provider == "soniox")
            {
                Check(!root.TryGetProperty("api_key", out _) && root.GetProperty("model").GetString() == request.NativeModel
                    && root.GetProperty("enable_endpoint_detection").GetBoolean(), scenario, "Soniox setup omits its temporary key");
            }
            else if (request.Provider == "elevenlabs")
            {
                var bytes = root.GetProperty("audio_base_64").GetBytesFromBase64();
                if (!root.GetProperty("commit").GetBoolean()) Audio(bytes.Length);
                else { Check(bytes.Length + frames.Sum() >= 11200, scenario, "short manual commit padded"); Finish(); }
            }
            else
            {
                Check(root.GetProperty("type").GetString() == (request.Provider == "gladia" ? "stop_recording" : "Terminate"), scenario, "native stop message");
                if (request.Provider == "gladia")
                {
                    socket.Push("""{"type":"stop_recording"}""");
                    socket.Push("""{"type":"post_final_transcript"}""");
                }
                Finish();
            }
        };

        var source = new AudioSource(new byte[3204]);
        var running = new RealtimeTranscriptionSession(socket, request).RunAsync(source, stop.Token, token, token,
            new ProgressSink<RealtimeTranscriptionUpdate>(updates.Add), () => listening = true);
        if (request.Provider == "gladia")
        {
            Check(!running.IsCompleted && !listening && source.SampleRate == 0, scenario, "microphone starts only after start_recording");
            socket.Push(scenario.Ready!);
        }
        var result = await running;
        Check(result.Text == "Final." && terminators == 1 && source.Stopped && source.Disposed && source.SampleRate == 16000, scenario, "Stop drains only confirmed text");
        Check(updates.Any(u => u.Partial == "Draft"), scenario, "interim text displayed");
        if (request.Provider == "assemblyai") Check(frames.SequenceEqual([3200, 640]) && result.Segments.Single().StartSecond == 0.2, scenario, "PCM tail and millisecond timing");
        if (request.Provider == "soniox") Check(result.DurationInSeconds == 1, scenario, "observed provider audio duration retained");
        if (request.Provider == "gladia") Check(result.Segments.Length == 1 && updates.Any(u => u.Partial == "Revised"),
            scenario, "draft replacement and final deduplication");

        void Audio(int bytes)
        {
            Check(listening && bytes > 0, scenario, "audio after readiness");
            frames.Add(bytes);
            if (frames.Count == 1)
            {
                socket.Push(scenario.Partial);
                if (request.Provider == "gladia") socket.Push(scenario.Partial.Replace("Draft", "Revised"));
                stop.Cancel();
            }
        }
        void Finish()
        {
            terminators++;
            if (request.Provider == "assemblyai")
                socket.Push("""{"type":"Turn","turn_order":0,"end_of_turn":true,"transcript":"unformatted"}""");
            socket.Push(scenario.Final);
            if (scenario.Done is { } terminal) { socket.Push(scenario.Final); socket.Push(terminal); }
        }
    }

    private static async Task DisconnectBeforeEndAsync(Scenario scenario, RealtimeTranscriptionRequest request, CancellationToken token)
    {
        using var stop = new CancellationTokenSource();
        using var socket = new ScriptedSocket();
        socket.Push(scenario.Ready!);
        socket.OnBinarySend = _ => stop.Cancel();
        socket.OnTextSend = _ => socket.CloseFromServer();
        var source = new AudioSource(new byte[3200]);
        try
        {
            await new RealtimeTranscriptionSession(socket, request).RunAsync(source, stop.Token, token, token);
            Check(false, scenario, "closing without end_session must not complete the transcript");
        }
        catch (ClientFailure) { }
        Check(source.Stopped && source.Disposed, scenario, "disconnect releases the microphone");
    }

    private static async Task CancelAsync(Scenario scenario, RealtimeTranscriptionRequest request, CancellationToken token)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var socket = new ScriptedSocket();
        if (scenario.Ready is { } ready) socket.Push(ready);
        var finalizing = false;
        socket.OnBinarySend = _ => socket.Push(scenario.Partial);
        socket.OnTextSend = text =>
        {
            if (request.Provider == "elevenlabs")
            {
                using var packet = JsonDocument.Parse(text);
                finalizing = packet.RootElement.GetProperty("commit").GetBoolean();
                socket.Push(scenario.Partial);
            }
            else finalizing |= request.Provider != "soniox" || text.Length == 0;
        };
        var source = new AudioSource(new byte[3200]);
        try
        {
            await new RealtimeTranscriptionSession(socket, request).RunAsync(source, cancel.Token, cancel.Token, token,
                new ProgressSink<RealtimeTranscriptionUpdate>(_ => cancel.Cancel()));
            Check(false, scenario, "Cancel must not return a transcript");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested && !token.IsCancellationRequested) { }
        Check(!finalizing && source.Disposed, scenario, "Cancel abandons without native Stop");
    }

    private static void Check(bool success, Scenario scenario, string detail)
    { if (!success) throw new InvalidOperationException($"{scenario.Id}: {detail}"); }

    private sealed class ProgressSink<T>(Action<T> report) : IProgress<T> { public void Report(T value) => report(value); }
}

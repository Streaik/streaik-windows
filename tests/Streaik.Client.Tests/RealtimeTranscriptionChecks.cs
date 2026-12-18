using System.Net;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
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
        Check(new[] { OpenAI, Whisper, Google, GoogleLive1, Mistral, Model("mistral/voxtral-mini-transcribe-realtime-2602"),
            Model("mistral/voxtral-mini-transcribe-realtime-3") }.All(model => model.SupportsRealtime()), "known tagged model families");
        Check(Enum.GetValues<TranscriptionRoute>().All(route => route.SupportsFile(GoogleLive1))
            && TranscriptionRoute.ApiTranscriptions.SupportsFile(Model("google/gemini-transcribe-1") with { Tags = [] }), "Google file and microphone model eligibility");
        var fileOnly = Model("openai/gpt-transcribe");
        Check(!fileOnly.SupportsRealtime() && Enum.GetValues<TranscriptionRoute>().All(route => route.SupportsFile(fileOnly)), "GPT Transcribe stays file-only");
        Check(!Model("openai/gpt-live-transcribe-latest").SupportsRealtime() && !Model("openai/gpt-realtime-2-transcribe").SupportsRealtime()
            && !Model("google/gemini-3.1-flash-live-preview").SupportsRealtime() && !Model("deepgram/nova-3").SupportsRealtime()
            && !(OpenAI with { Tags = [] }).SupportsRealtime() && !(OpenAI with { Type = "audio" }).SupportsRealtime(), "realtime gates on type, tag and supported protocol");

        await CredentialsAsync(token, validateForms);
        await OpenAIAsync(token);
        await GoogleAsync(Google, false, token);
        await GoogleAsync(GoogleLive1, true, token);
        await GoogleAsync(GoogleLive1, false, token);
        await MistralAsync(token);
        await VoiceMakerAsync(token);
        await AbandonAsync(token);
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

    private sealed class AudioSource(byte[]? audio = null) : IPcmAudioSource, IPcmAudioCapture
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
        public Action<ReadOnlyMemory<byte>>? OnBinarySend { get; set; }
        private WebSocketCloseStatus? close;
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
            if (type == WebSocketMessageType.Close) close = WebSocketCloseStatus.NormalClosure;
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
            Check(messageType == WebSocketMessageType.Text && endOfMessage, "client sends JSON text frames");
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

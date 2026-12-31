using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Channels;
using Streaik.Client;
using Streaik.Vercel.Models;
using static RealtimeTranscriptionChecks;

internal static class TelenowChatChecks
{
    private const string Socket = "wss://api.telenow.ai/ws/web-agent";
    private static readonly CatalogItem Model = new("telenow/agents/cce90897-5108-45bf-b849-693f0ec352b3", "Telenow", null, ["telenow"], "audio") { Tags = ["realtime"] };

    internal static async Task RunAsync(CancellationToken token)
    {
        Check(Model.SupportsChat() && Model.SupportsTelenow() && !(Model with { Tags = [] }).SupportsChat()
            && !(Model with { Type = "language" }).SupportsChat(), "only realtime Telenow audio agents are routed to voice");
        var now = DateTimeOffset.UtcNow;
        var expiresAt = now.AddSeconds(45).ToUnixTimeSeconds();
        var lease = TelenowChat.ReadCredential(JsonSerializer.SerializeToElement(new { url = Socket, token = "session-1", expiresAt }), now);
        Check(lease.Url.AbsoluteUri == Socket && lease.SessionId == "session-1" && lease.JoinBy.ToUnixTimeSeconds() == expiresAt, "separate session ID and fixed socket URL");
        await Reject(() => Task.FromResult(TelenowChat.ReadCredential(JsonSerializer.SerializeToElement(new
            { url = Socket + "?secret=session-1", token = "session-1", expiresAt }), now)), "failing URL allowlist");

        var requests = 0;
        using var http = new HttpClient(new Handler(request =>
        {
            Check(request.RequestUri!.AbsolutePath == "/base/api/realtime/token/" + Model.Id && request.Method == HttpMethod.Post
                && request.Headers.CacheControl?.NoStore == true && request.Headers.GetValues("X-Telenow-Key").Single() == "vai_live_fixture", "Gateway brokerage with scoped credentials");
            var id = $"expired-{++requests}";
            return new(System.Net.HttpStatusCode.OK) { Content = JsonContent.Create(new { url = Socket, token = id, expiresAt = 1 }) };
        }));
        var gateway = new StreaikApi(http, new Uri("https://gateway.example.test/base/"), (request, access, _) =>
        {
            Check(access.Provider == "telenow" && access.Operation == ApiOperation.Chat, "select only Telenow credentials");
            request.Headers.Add("X-Telenow-Key", "vai_live_fixture");
            return ValueTask.CompletedTask;
        });
        await Reject(() => gateway.ConnectTelenowAsync(Model, token), "expired join prevents connecting");
        Check(requests == 1, "no automatic retry");
        await Reject(() => gateway.ConnectTelenowAsync(Model, token), "fresh attempt also rejects its expired join");
        Check(requests == 2, "explicit retry requests a fresh credential");

        await OrbitaliAsync(token);
        var socket = new ScriptedSocket();
        var outgoing = Channel.CreateUnbounded<JsonElement>();
        socket.OnSend = frame => outgoing.Writer.TryWrite(frame.Clone());
        await using var session = new TelenowChat(socket, Model, token);
        var connecting = session.StartAsync(lease.SessionId, token);
        var start = await outgoing.Reader.ReadAsync(token);
        Check(start.GetProperty("event").ValueEquals("start") && start.GetProperty("sessionId").ValueEquals(lease.SessionId), "bind once with a start frame");
        var mic = new AudioSource(new byte[640]);
        await Reject(() => session.CaptureMicrophoneAsync(mic, token), "no media before connected");
        socket.Push("""{"event":"ready"}""");
        socket.Push("""{"event":"ping","t":99}""");
        var pong = await outgoing.Reader.ReadAsync(token);
        Check(pong.GetProperty("event").ValueEquals("pong") && pong.GetProperty("t").GetInt32() == 99, "echo ping without rebinding");
        socket.Push("""{"event":"connected"}""", fragment: true);
        await connecting;
        await Reject(() => session.StartAsync(lease.SessionId, token), "session object refuses duplicate start");

        using var microphone = CancellationTokenSource.CreateLinkedTokenSource(token);
        var capture = session.CaptureMicrophoneAsync(mic, microphone.Token);
        var media = await outgoing.Reader.ReadAsync(token);
        Check(media.GetProperty("event").ValueEquals("media") && media.GetProperty("data").GetBytesFromBase64().SequenceEqual(Enumerable.Repeat((byte)255, 160)),
            "8 kHz 20 ms G.711 silence from the 16 kHz microphone");
        var updates = Channel.CreateUnbounded<RealtimeChatUpdate>();
        var receiving = session.ReceiveTurnsAsync(new ProgressSink(update => updates.Writer.TryWrite(update)));
        const string agentAudio = """{"event":"media","data":"gAA=","format":"mulaw","sampleRate":8000}""";
        socket.Push(agentAudio);
        socket.Push("""{"event":"transcript","role":"assistant","text":"Hello","isFinal":true}""");
        var assistant = (await updates.Reader.ReadAsync(token)).Message;
        Check(assistant is { Role: Role.assistant } && PortableConversations.Text(assistant) == "Hello", "persist the assistant greeting");
        var samples = new float[4];
        session.Audio.Render(samples);
        Check(samples.SequenceEqual([32124 / 32768f, 32124 / 32768f, -32124 / 32768f, -32124 / 32768f]), "decode μ-law for playback");
        socket.Push(agentAudio);
        socket.Push("""{"event":"clear"}""");
        socket.Push("""{"event":"transcript","role":"user","text":"partial","isFinal":false}""");
        var preview = await updates.Reader.ReadAsync(token);
        session.Audio.Render(samples);
        Check(preview is { Caption: "partial", Message: null } && samples.All(sample => sample == 0) && !mic.Stopped, "barge-in flushes playback, not capture; caption is not persisted");
        socket.Push("""{"event":"transcript","role":"user","text":"complete","isFinal":true}""");
        var final = await updates.Reader.ReadAsync(token);
        Check(final.Message is { Role: Role.user } user && PortableConversations.Text(user) == "complete", "persist final caller transcript only");
        socket.Push("""{"event":"session_end"}""");
        await receiving;
        await microphone.CancelAsync();
        try { await capture; } catch (OperationCanceledException) when (microphone.IsCancellationRequested) { }
        Check(mic.Disposed && mic.Stopped && !outgoing.Reader.TryRead(out _), "terminate without reconnecting or rebinding");
    }

    private static async Task OrbitaliAsync(CancellationToken token)
    {
        var model = Model with { Id = Model.Id.Replace("telenow/", "orbitali/") };
        Check(model.SupportsChat() && model.SupportsOrbitali(), "Orbitali routing");
        var now = DateTimeOffset.UtcNow;
        const string url = "wss://eu.orbitali.ai/ws/agents/cce90897-5108-45bf-b849-693f0ec352b3?token=short&x=a%2Bb";
        var lease = JsonSerializer.SerializeToElement(new { url, token = "short", expiresAt = now.AddSeconds(50).ToUnixTimeSeconds() });
        Check(OrbitaliChat.ReadCredential(lease, now).Url.OriginalString == url, "unchanged signed regional URL");
        await Reject(() => Task.FromResult(OrbitaliChat.ReadCredential(lease, now.AddMinutes(1))), "expired Orbitali credential");
        using var socket = new ScriptedSocket();
        var outgoing = Channel.CreateUnbounded<JsonElement>();
        socket.OnSend = packet => outgoing.Writer.TryWrite(packet.Clone());
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        await using var live = new OrbitaliChat(socket, model, lifetime.Token);
        var mic = new AudioSource(new byte[640]);
        await Reject(() => live.CaptureMicrophoneAsync(mic, token), "Orbitali waits for session.started");
        socket.Push("""{"type":"session.started","callId":"test"}""");
        await live.StartAsync(token);
        var capture = live.CaptureMicrophoneAsync(mic, lifetime.Token);
        var input = await outgoing.Reader.ReadAsync(token);
        Check(input.GetProperty("type").ValueEquals("input_audio") && input.GetProperty("audio").GetBytesFromBase64().Length == 640, "PCM input");
        var updates = Channel.CreateUnbounded<RealtimeChatUpdate>();
        var receiving = live.ReceiveTurnsAsync(new ProgressSink(update => updates.Writer.TryWrite(update)));
        socket.Push("""{"type":"output_audio","audio":"/38=","sampleRate":24000,"encoding":"pcm16"}""");
        socket.Push("""{"type":"clear"}""");
        socket.Push("""{"type":"transcript","role":"assistant","text":"Hi"}""");
        Check((await updates.Reader.ReadAsync(token)).Message?.Role == Role.assistant, "Orbitali turn");
        var pcm = new float[1]; live.Audio.Render(pcm);
        Check(pcm[0] == 0 && live.Audio.SampleRate == 24000, "Orbitali barge-in");
        await lifetime.CancelAsync();
        try { await Task.WhenAll(capture, receiving); } catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        await live.DisposeAsync();
        Check((await outgoing.Reader.ReadAsync(token)).GetProperty("type").ValueEquals("stop"), "Orbitali stop");
    }

    private static async Task Reject(Func<Task> action, string reason)
    {
        try { await action(); }
        catch (ClientFailure) { return; }
        throw new InvalidOperationException("Telenow: expected rejection for " + reason);
    }

    private static void Check(bool success, string reason)
    { if (!success) throw new InvalidOperationException("Telenow: " + reason); }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(send(request)); }

    private sealed class ProgressSink(Action<RealtimeChatUpdate> report) : IProgress<RealtimeChatUpdate>
    { public void Report(RealtimeChatUpdate value) => report(value); }
}

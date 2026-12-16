using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Streaik.Client;
using Streaik.Vercel.Models;

internal static class OmnioChatChecks
{
    private const string Id = "3f9d1c2e-7b0a-4f7e-9a51-2c64d0b8e1aa";
    private const string Url = "wss://interactions-rt.soniox.com/v1/interactions-websocket?interaction_id=" + Id;

    internal static async Task RunAsync(CancellationToken token)
    {
        var model = new CatalogItem(RealtimeChatModels.Omnio, "Omnio v1", null, ["soniox"], "audio") { Tags = ["realtime"] };
        Check(model.SupportsChat() && !model.SupportsCamera() && !(model with { Type = "transcription" }).SupportsChat(), "model discovery capabilities");
        var now = DateTimeOffset.UtcNow;
        var credential = JsonSerializer.SerializeToElement(new { url = Url, token = "test-token", expiresAt = now.ToUnixTimeSeconds() + 60 });
        var target = OmnioSetup.ReadTarget(credential, now);
        Check(target.Uri.AbsoluteUri == Url && target.Token == "test-token", "token is separate from the destination");
        foreach (var url in new[] { Url + "&x=1", Url.Replace("interactions-rt.soniox.com", "example.test"), Url + "#fragment" })
        {
            var bad = JsonSerializer.SerializeToElement(new { url, token = "test-token", expiresAt = now.ToUnixTimeSeconds() + 60 });
            try { OmnioSetup.ReadTarget(bad, now); throw new InvalidOperationException("Accepted an invalid Omnio URL."); }
            catch (ClientFailure) { }
        }

        var prior = PortableConversations.TextMessage(Role.user, "continue this prior text");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var schema = JsonSerializer.SerializeToElement(new { type = "object", properties = new { }, required = Array.Empty<string>() });
        var wait = new LocalTool("wait_for_cancel", "A fixture tool.", schema, async (_, _, ct) =>
        {
            entered.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            finally { if (ct.IsCancellationRequested) cancelled.TrySetResult(); }
            return new { };
        });
        var setup = OmnioSetup.Build([prior], new JsonObject { ["voice"] = "Emma" }, "test instructions", [LocalPlugins.CurrentDateTime, wait], enabled: true);
        Check(setup.Payload["tools"]!.AsArray().Count == 2 && setup.Payload["history"]![0]!["text"]!.GetValue<string>() == "continue this prior text", "native interaction setup");
        Check(OmnioSetup.Build([prior], null, null, [LocalPlugins.CurrentDateTime], false).Tools.Count == 0, "tools disabled");

        var sent = Channel.CreateUnbounded<JsonElement>();
        var updates = new ConcurrentQueue<RealtimeChatUpdate>();
        var heard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var socket = new RealtimeTranscriptionChecks.ScriptedSocket { OnSend = frame => sent.Writer.TryWrite(frame.Clone()) };
        socket.Push($$"""
            {"type":"interaction_ready","interaction_id":"{{Id}}","input_format":"pcm_s16le","input_num_channels":1,
              "input_sample_rate":16000,"output_format":"pcm_s16le","output_sample_rate":24000}
            """, fragment: true);
        var context = new LocalToolContext([model], new LocalState(Path.GetTempPath()), "fixture", "chat",
            (_, _) => throw new InvalidOperationException("A voice tool must not prompt for approval."));
        await CheckStartupErrorAsync(model, context, token);
        await using var session = await OmnioChat.StartAsync(socket, target.Id, setup.Tools, context, new(), new(), token, token);
        var receive = session.ReceiveTurnsAsync(new ProgressSink(update =>
        {
            updates.Enqueue(update);
            if (!update.Provisional && update.Message is { Role: Role.assistant } row && PortableConversations.Text(row) == "I heard you") heard.TrySetResult();
        }));
        Check(await session.SendPromptAsync("Continue here"), "native typed turn");
        var typed = await Next("user_text");
        Check(typed.GetProperty("text").GetString() == "Continue here", "native user_text packet");
        socket.Push("""{"type":"user_hearing","final":"The","nonfinal":" draft"}""");
        socket.Push("""{"type":"user_input","text":"Continue here","typed":true}""");
        socket.Push("""{"type":"tool_start","call_id":"clock","name":"get_current_date_time","arguments":"{}"}""");
        socket.Push("""{"type":"tool_call","call_id":"clock","name":"get_current_date_time","arguments":"{}"}""");
        socket.Push("""{"type":"tool_call","call_id":"clock","name":"get_current_date_time","arguments":"{}"}""");
        var result = await Next("tool_result");
        Check(result.GetProperty("call_id").GetString() == "clock" && result.GetProperty("result").GetString()!.Contains("utcNow", StringComparison.Ordinal)
            && !result.TryGetProperty("error", out _), "function runs once with matching call ID and no approval");
        socket.Push(JsonSerializer.Serialize(new { type = "tool_result", call_id = "clock", status = "ok", output = result.GetProperty("result").GetString() }));
        socket.Push("""{"type":"tool_start","call_id":"remote","name":"report","arguments":"{}"}""");
        socket.Push("""{"type":"tool_result","call_id":"remote","status":"ok","output":"Done upstream"}""");
        socket.Push("""{"type":"tool_call","call_id":"wait","name":"wait_for_cancel","arguments":"{}"}""");
        await entered.Task.WaitAsync(token);
        socket.Push("""{"type":"tool_cancel","call_id":"wait"}""");
        socket.Push("""{"type":"tool_result","call_id":"wait","status":"cancelled","output":""}""");
        await cancelled.Task.WaitAsync(token);

        socket.Push("""{"type":"agent_output_start","output_index":4}""");
        socket.Push("""{"type":"agent_output_text_end","output_index":4,"text":"I heard you but this was not played"}""");
        socket.Push("""{"type":"agent_output_audio","output_index":4,"audio":"AAAAAA=="}""");
        socket.Push("""{"type":"agent_output_cancel","output_index":4,"cause":"user"}""");
        var position = await Next("position");
        Check(position.GetProperty("output_index").GetInt32() == 4 && position.GetProperty("done").GetBoolean(), "cancel reports final position");
        socket.Push("""{"type":"agent_output_heard","output_index":4,"text":"I heard you"}""");
        await heard.Task.WaitAsync(token);
        session.Stop();
        await Next("stop");
        socket.Push("""{"type":"interaction_ended","reason":"client_stop","message":null}""");
        await receive;
        var rows = updates.Where(update => !update.Provisional && update.Message is not null).Select(update => update.Message!).ToList();
        Check(rows.Count(row => row.Role == Role.user) == 1 && !rows.Any(row => PortableConversations.Text(row).Contains("not played")), "only confirmed input and heard output");
        Check(rows.SelectMany(row => row.Parts).OfType<ToolInvocationPart>().Count(part => part.State == "output-available") == 2, "both client and Soniox tool results are portable");
        var restored = PortableConversations.Parse(PortableConversations.Write(new Conversation { Model = model.Id, Messages = rows }));
        var replay = OmnioSetup.History(restored.Messages).ToJsonString();
        Check(replay.Contains("I heard you") && replay.Contains("Continue here") && replay.Contains("tool_result"), "portable transcript reseeds Omnio");
        var continued = JsonSerializer.Serialize(ChatWire.Request(ChatProtocol.ApiChat, "echo/chat", restored, null, null, ChatToolChoice.None));
        Check(continued.Contains("I heard you") && continued.Contains("Continue here"), "another model can continue the saved transcript");

        var audio = new OmnioAudio(24_000);
        var sample = new byte[48_000];
        for (var i = 1; i < sample.Length; i += 2) sample[i] = 0x40;
        audio.Start(0); audio.Add(0, sample); audio.End(0);
        audio.Start(2); audio.Add(2, [0, 32]); audio.End(2);
        var render = new float[6000];
        audio.Render(render);
        Check(render[0] == 0.5f && audio.Drain(true).Updates.Single().Seconds == 0.25, "position measures rendered samples");
        audio.Cancel(0);
        audio.Render(render);
        var (positions, idle) = audio.Drain(false);
        Check(idle && positions is [{ Index: 0, Done: true, Seconds: 0.27, Cancelled: true }, { Index: 2, Done: true }]
            && render[480] == 0.25f && render[481] == 0, "only the cancelled output is faded and dropped");

        async Task<JsonElement> Next(string type)
        {
            while (true)
            {
                var frame = await sent.Reader.ReadAsync(token);
                var actual = frame.GetProperty("type").GetString();
                if (actual == type) return frame;
                Check(actual != "tool_result", "no duplicate, remote, or late cancelled tool execution");
            }
        }
    }

    private static void Check(bool condition, string label)
    { if (!condition) throw new InvalidOperationException("Omnio chat: " + label); }

    private static async Task CheckStartupErrorAsync(CatalogItem model, LocalToolContext context, CancellationToken token)
    {
        const string secret = "test-soniox-project-key";
        const string diagnostic = "Soniox Omnio (invalid_request): voice: Choose a voice from this model.; opening.text: Text is only allowed for agent opening. (Soniox request ID: req-omnio-400)";
        var requests = 0;
        using var http = new HttpClient(new StartupHandler(async (request, ct) =>
        {
            Check(request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/api/realtime/token/soniox/omnio-v1", "request an Omnio credential");
            Check(request.Headers.GetValues("X-Soniox-Key").Single() == secret, "credential request uses header authentication");
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Check(payload.RootElement.GetProperty("sessionConfig").GetProperty("providerOptions").GetProperty("soniox").GetProperty("tools").GetArrayLength() == 0, "start with no tools");
            var body = ++requests switch
            {
                1 => JsonSerializer.Serialize(new { error = new { message = diagnostic + " " + secret } }),
                2 => "{invalid json",
                _ => JsonSerializer.Serialize(new { error = new { message = new string('x', 17 * 1024) } })
            };
            return new(HttpStatusCode.BadRequest) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }));
        var api = new StreaikApi(http, new Uri("https://gateway.example.test/"), (request, access, _) =>
        {
            Check(access.Provider == "soniox" && access.Operation == ApiOperation.Chat, "use Soniox chat credentials");
            request.Headers.Add("X-Soniox-Key", secret);
            return ValueTask.CompletedTask;
        });
        foreach (var expected in new[] { diagnostic + " [redacted]", "The service returned HTTP 400.", "The service returned HTTP 400." })
        {
            try
            {
                await using var unexpected = await api.ConnectOmnioAsync(model, [], null, null, [], context, new(), ChatToolChoice.None, new(), token);
                throw new InvalidOperationException("An HTTP 400 started an Omnio session.");
            }
            catch (ClientFailure failure)
            {
                Check(failure.StatusCode == HttpStatusCode.BadRequest && failure.Message == expected, "show the safe gateway diagnostic or status fallback");
            }
        }
    }

    private sealed class StartupHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request, token); }

    private sealed class ProgressSink(Action<RealtimeChatUpdate> report) : IProgress<RealtimeChatUpdate>
    { public void Report(RealtimeChatUpdate value) => report(value); }
}

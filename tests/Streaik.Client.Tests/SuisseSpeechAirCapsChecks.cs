using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Streaik.Client;

internal static class SuisseSpeechAirCapsChecks
{
    public static async Task RunAsync(CancellationToken token)
    {
        await CheckAirCapsAsync(token);
        const string model = "suissespeech/voice-agent-realtime", url = "wss://api.suisse-speech.ch/v1/agent/stream";
        const string ephemeral = "sat_0123456789_abcdefghijklmnopqrstu";
        var catalog = new CatalogItem(model, "SuisseSpeech", null, ["suissespeech"], "audio") { Tags = ["realtime", "agent"] };
        Check(catalog.SupportsChat() && !catalog.SupportsCamera(), "recognize only supported voice capabilities");
        var now = DateTimeOffset.UtcNow;
        var expiry = now.AddSeconds(50).ToUnixTimeSeconds();
        var target = SuisseSpeechChat.ReadTarget(JsonSerializer.SerializeToElement(new { url, token = ephemeral, expiresAt = expiry }), now);
        Check(target.Uri.AbsoluteUri == url && target.Subprotocols.SequenceEqual(["suisse.v1", "key." + ephemeral]), "use the brokered token as a subprotocol");
        Reject(() => SuisseSpeechChat.ReadTarget(JsonSerializer.SerializeToElement(new { url = url + "?a=1", token = ephemeral, expiresAt = expiry }), now));

        using var socket = new RealtimeTranscriptionChecks.ScriptedSocket();
        var outgoing = Channel.CreateUnbounded<JsonElement>();
        socket.OnSend = frame => outgoing.Writer.TryWrite(frame.Clone());
        var calls = 0;
        var tool = new LocalTool("lookup", "Lookup", Frame("""{"type":"object","properties":{"number":{"type":"integer"}},"required":["number"]}"""), (input, _, _) =>
        {
            Check(input.GetProperty("number").GetInt32() == 2, "native tool object is not double encoded");
            Interlocked.Increment(ref calls);
            return ValueTask.FromResult<object>(new { value = 3 });
        });
        var (setup, enabled) = SuisseSpeechChat.Setup(new JsonObject { ["language"] = "de-CH", ["dialect"] = "bern" }, "Help", [tool]);
        await using var session = new SuisseSpeechChat(socket, enabled, new([], null!, "test", "active"), new(), new(), token);
        var start = session.StartAsync(setup, token);
        var first = await outgoing.Reader.ReadAsync(token);
        Check(first.GetProperty("type").GetString() == "session.start" && first.GetProperty("tools")[0].GetProperty("name").GetString() == "lookup", "native setup and tool declaration");
        socket.Push("""{"type":"session.ready","input":{"encoding":"pcm16","sample_rate_hz":16000},"output":{"encoding":"pcm16","sample_rate_hz":24000,"transport":"json"},"turn_taking":{"mode":"manual"}}""");
        await start;
        var updates = new ConcurrentQueue<RealtimeChatUpdate>();
        var receiving = session.ReceiveTurnsAsync(new InlineProgress<RealtimeChatUpdate>(updates.Enqueue));
        await session.CommitAsync();
        Check((await outgoing.Reader.ReadAsync(token)).GetProperty("type").GetString() == "input.commit", "send a manual commit");
        const string call = """{"type":"tool.call","call_id":"tc_1","name":"lookup","arguments":{"number":2},"reply_id":"rp_1"}""";
        socket.Push(call); socket.Push(call);
        var result = await outgoing.Reader.ReadAsync(token);
        Check(result.GetProperty("type").GetString() == "tool.result" && result.GetProperty("call_id").GetString() == "tc_1", "return a native tool result");
        socket.Push("""{"type":"reply.started","reply_id":"rp_1"}""");
        socket.Push("""{"type":"audio.chunk","reply_id":"rp_1","seq":1,"data":"/38AQA=="}""");
        socket.Push("""{"type":"audio.clear","reply_id":"rp_1"}""");
        socket.Push("""{"type":"reply.done","reply_id":"rp_1","status":"interrupted","transcript":"Hi"}""");
        socket.Push("""{"type":"user.transcript.final","text":"Hello","language":"en"}""");
        await session.StopAsync();
        Check((await outgoing.Reader.ReadAsync(token)).GetProperty("type").GetString() == "session.end", "request the terminal usage event");
        socket.Push("""{"type":"session.complete","duration_s":2.25,"billable_seconds":2.25}""");
        await receiving;
        Check(calls == 1, "duplicate call IDs execute once");
        Check(updates.Any(item => item.Message is { } message && PortableConversations.Text(message) == "Hello"), "persist the finalized user transcript");
        var usage = updates.Select(update => update.Message).Single(row => row is not null && PortableConversations.HasRealtimeUsage(row))!;
        Check(usage.Metadata!["providerMetadata"] is JsonElement raw && raw.GetProperty("suissespeech").GetProperty("billable_seconds").GetDouble() == 2.25, "report provider billing once");
        var samples = new float[10]; session.Audio.Render(samples);
        Check(samples.All(sample => sample == 0), "interruption clears queued audio");
    }

    private static async Task CheckAirCapsAsync(CancellationToken token)
    {
        const string id = "aircapsai/aircaps-live-1", url = "wss://api.aircaps.com/v1/realtime";
        var model = new CatalogItem(id, "AirCaps", null, ["aircapsai"], "transcription") { Tags = ["realtime"] };
        Check(model.SupportsRealtime() && RealtimeTranscriptionModels.SupportsChatTurns(model), "Live-1 routes to realtime and turn detection");
        var request = new RealtimeTranscriptionRequest(model, "aircapsai", "auto", chat: true);
        var lease = JsonSerializer.SerializeToElement(new { url, token = "aircaps_rt_fixture", expiresAt = DateTimeOffset.UtcNow.AddSeconds(55).ToUnixTimeSeconds() });
        var target = request.ReadTarget(lease, DateTimeOffset.UtcNow);
        Check(target.Uri.AbsoluteUri == url + "?token=aircaps_rt_fixture", "AirCaps uses only its documented token socket");
        Check(request.AirCapsSetup()["end_of_turn"]!.GetValue<bool>(), "chat selects native end-of-turn");
        var state = new AirCapsTranscript("aircaps-live-1");
        Check(state.Ready(Frame("""{"type":"ready","model":"aircaps-live-1","sample_rate":16000,"encoding":"pcm_s16le"}""")), "validate ready format");
        var turns = new List<string>();
        var progress = new InlineProgress<string>(turns.Add);
        state.Receive(Frame("""{"type":"transcript","text_append":"Hallo 🦆","final_chars":5,"is_final":false}"""), false, null, progress);
        state.Receive(Frame("""{"type":"transcript","text_delete":1,"text_append":"Welt.","is_final":true,"word_offset":0,"words":[{"word":"Welt","start":0.3,"end":0.6}]}"""), false, null, progress);
        state.Receive(Frame("""{"type":"transcript","text_append":"","is_final":true}"""), false, null, progress);
        Check(turns.SequenceEqual(["Hallo Welt."]), "Unicode edit yields one finalized turn without duplication");
        Check(state.Receive(Frame("""{"type":"finished","audio_ms":720,"billed_ms":800}"""), true, null, progress), "finish flushes the transcript");
        var transcript = state.Snapshot();
        Check(transcript.DurationInSeconds == .72 && transcript.Words is not null && transcript.ProviderMetadata?.GetProperty("aircapsai").GetProperty("billed_ms").GetInt32() == 800,
            "keep word timings and billed duration separately");

        const string warning = "AirCaps transcript deletion could not be confirmed.";
        const string batchModel = "aircapsai/a5s-async-v1";
        using var response = new HttpResponseMessage { Content = new StringContent($$"""
            { "text": "Uploaded transcript", "segments": [], "language": "en", "durationInSeconds": 2,
              "providerMetadata": { "aircapsai": { "cleanup": { "deleted": false } } },
              "warnings": [{ "type": "other", "message": "{{warning}}" }] }
            """, Encoding.UTF8, "application/json") };
        var uploaded = await TranscriptionWire.ReadAsync(response, TranscriptionRoute.ApiTranscriptions, null, null, token, batchModel);
        var source = uploaded.TranscriptionResponse ?? throw new Exception("Missing original upload result");
        var folder = Directory.CreateTempSubdirectory("streaik-aircaps-details-");
        try
        {
            var library = new TranscriptionLibrary(folder.FullName);
            await library.SaveAsync(new(Guid.NewGuid(), id, "Live", DateTimeOffset.UtcNow, transcript), token);
            await library.SaveAsync(new(Guid.NewGuid(), batchModel, "upload.wav", DateTimeOffset.UtcNow, uploaded), token);
            await library.SaveAsync(new(Guid.NewGuid(), batchModel, "split.wav", DateTimeOffset.UtcNow,
                new Transcript("Merged transcript", [], 4) { SourceResponses = [new(0, 2, source)] }), token);
            var saved = await library.ListAsync(token);
            var live = saved.Single(entry => entry.Model == id).Transcript;
            Check(live.DurationInSeconds == .72 && live.TranscriptionResponse?.GetProperty("providerMetadata").GetProperty("aircapsai")
                .GetProperty("finished").GetProperty("billed_ms").GetInt32() == 800, "reloaded realtime result exposes native billing in Details without changing actual duration");
            var batch = saved.Single(entry => entry.SourceName == "upload.wav").Transcript.TranscriptionResponse!.Value;
            Check(!batch.GetProperty("providerMetadata").GetProperty("aircapsai").GetProperty("cleanup").GetProperty("deleted").GetBoolean()
                && batch.GetProperty("warnings")[0].GetProperty("message").GetString() == warning, "reloaded upload keeps the deletion status and warning in the response");
            var split = saved.Single(entry => entry.SourceName == "split.wav").Transcript.SourceResponses!.Single();
            Check(split.End == 2 && JsonElement.DeepEquals(split.Result, source), "reloaded split transcript keeps its original source response");
        }
        finally { folder.Delete(recursive: true); }
    }

    private static JsonElement Frame(string json) { using var document = JsonDocument.Parse(json); return document.RootElement.Clone(); }
    private static void Reject(Action action) { try { action(); } catch (ClientFailure) { return; } throw new Exception("Invalid SuisseSpeech credential was accepted."); }
    private static void Check(bool success, string description) { if (!success) throw new Exception(description); }
    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T> { public void Report(T value) => report(value); }
}

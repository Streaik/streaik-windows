using System.Buffers.Binary;
using System.Text.Json;
using Streaik.Client;

internal static class AgentVoiceChecks
{
    internal static async Task RunAsync(CancellationToken token)
    {
        var cartesia = Catalog("cartesia/agents/agent_fixture");
        var atoms = Catalog("smallestai/agent-1");
        Check(cartesia.SupportsChat() && atoms.SupportsChat() && !(atoms with { Tags = [] }).SupportsChat()
            && !Catalog("smallestai/pulse-2").SupportsChat(), "catalog type, tag and agent id");
        var now = DateTimeOffset.UtcNow;
        var expiresAt = now.AddSeconds(60).ToUnixTimeSeconds();
        const string cartesiaUrl = "wss://api.cartesia.ai/v1/agents/websocket/agent_fixture?cartesia_version=2026-08-14";
        const string atomsUrl = "wss://api.smallest.ai/atoms/v1/agent/connect?token=wct_fixture";
        var cartesiaLease = Lease(cartesiaUrl, "temporary-agent-grant");
        Check(AgentVoiceChat.ReadTarget(cartesia, cartesiaLease, now).AbsoluteUri == cartesiaUrl + "&access_token=temporary-agent-grant",
            "Cartesia joins the exact agent with the temporary grant");
        Check(AgentVoiceChat.ReadTarget(atoms, Lease(atomsUrl, "wct_fixture"), now).AbsoluteUri == atomsUrl + "&input_audio_format=pcm_16000",
            "Atoms uses its registered call token and the requested PCM format");
        Reject(() => AgentVoiceChat.ReadTarget(atoms, Lease(atomsUrl, "wct_other"), now));
        Reject(() => AgentVoiceChat.ReadTarget(cartesia, cartesiaLease, now.AddMinutes(2)));

        var super = Catalog("superagentslabs/agents/agent_a");
        const string endpoint = "wss://api.superagentslabs.co/v1/convai/conversation";
        const string signed = endpoint + "?agent_id=agent_a&signature=fixture%2Btest";
        Check(super.SupportsChat() && !Catalog("superagentslabs/voice1").SupportsChat()
            && AgentVoiceChat.ReadTarget(super, Lease(endpoint, signed), now).OriginalString == signed, "signed agent target");
        Reject(() => AgentVoiceChat.ReadTarget(super, Lease(endpoint, signed.Replace("agent_a", "agent_b")), now));
        Reject(() => AgentVoiceChat.ReadTarget(super, Lease(endpoint, signed.Replace("api.", "other.")), now));
        using var ws = new RealtimeTranscriptionChecks.ScriptedSocket();
        var sent = new List<JsonElement>();
        ws.OnSend = packet => sent.Add(packet.Clone());
        await using var sal = new AgentVoiceChat(ws, super, new Dictionary<string, LocalTool>(), null, new(), token);
        ws.Push("""{"type":"conversation_initiation_metadata","conversation_initiation_metadata_event":{"conversation_id":"fixture"}}""");
        await sal.StartAsync(token);
        Check(await sal.SendPromptAsync("Hello"), "Super Agents typed input");
        ws.Push("""{"type":"ping","ping_event":{"event_id":42}}""");
        ws.Push("""{"type":"audio","audio_event":{"audio_base_64":"/38="}}""");
        ws.Push("""{"type":"interruption"}""");
        ws.Push("""{"type":"user_transcript","user_transcription_event":{"user_transcript":"Hello"}}""");
        ws.Push("""{"type":"agent_response","agent_response_event":{"agent_response":"Hi"}}""");
        ws.Push("""{"type":"conversation_ended"}""");
        var messages = new List<RealtimeChatUpdate>();
        await sal.ReceiveTurnsAsync(new ProgressFixture<RealtimeChatUpdate>(messages.Add));
        Check(sent[0].GetProperty("conversation_config_override").GetProperty("tts").GetProperty("agent_output_audio_format").ValueEquals("pcm_16000")
            && sent[1].GetProperty("type").ValueEquals("user_message") && sent[2].GetProperty("event_id").GetInt32() == 42
            && messages.Count == 2 && messages[1].TurnComplete, "Super Agents PCM, pong, transcript and agent response");

        using var a = new RealtimeTranscriptionChecks.ScriptedSocket();
        var rows = new List<RealtimeChatUpdate>();
        a.OnSend = frame =>
        {
            Check(frame.GetProperty("type").ValueEquals("session_create") && frame.GetProperty("audio").GetProperty("input_format").ValueEquals("pcm_16000"),
                "Cartesia starts with the native session creation packet");
            a.Push("""{"type":"session_ready"}""");
        };
        await using var agent = new AgentVoiceChat(a, cartesia, new Dictionary<string, LocalTool>(), null, new(), token);
        await agent.StartAsync(token);
        Check(!agent.SupportsText, "Cartesia exposes only native supported voice inputs");
        a.Push("""{"type":"audio_output","audio":"/38="}""");
        a.Push("""{"type":"audio_output_clear"}""");
        a.Push("""{"type":"turn_output_text_delta","turn":2,"text":"Dra"}""");
        a.Push("""{"type":"turn_output_text_delta","turn":2,"text":"ft"}""");
        a.Push("""{"type":"turn_ended","turn":2,"role":"assistant","text":"Final","interrupted":true}""");
        a.Push("""{"type":"turn_ended","turn":2,"role":"assistant","text":"Duplicate"}""");
        a.CloseFromServer();
        await agent.ReceiveTurnsAsync(new ProgressFixture<RealtimeChatUpdate>(update =>
        {
            rows.Add(update);
            var sample = new float[1]; agent.Audio.Render(sample);
            Check(sample[0] == 0, "Cartesia interruption drops queued audio");
        }));
        Check(rows.Count == 3 && rows[0].Message!.Id == rows[^1].Message!.Id && rows[^1].TurnComplete && !rows[^1].Provisional
            && PortableConversations.Text(rows[^1].Message!) == "Final", "Cartesia deltas and final share a stable row without final duplication");

        using var b = new RealtimeTranscriptionChecks.ScriptedSocket();
        b.Push("""{"type":"session.created","sample_rate":24000,"input_audio_format":"pcm_16000","output_audio_format":"pcm_24000"}""");
        b.OnSend = frame =>
        {
            if (frame.GetProperty("type").ValueEquals("input_text.send"))
                Check(frame.GetProperty("text").ValueEquals("Question"), "Atoms accepts native text input");
            else
            {
                Check(frame.GetProperty("type").ValueEquals("session.close"), "Atoms sends a native stop event");
                b.Push("""{"type":"session.closed","reason":"client_close"}""");
            }
        };
        await using var call = new AgentVoiceChat(b, atoms, new Dictionary<string, LocalTool>(), null, new(), token);
        await call.StartAsync(token);
        Check(await call.SendPromptAsync("Question") && call.Audio.SampleRate == 24000, "Atoms negotiates its provider output rate");
        b.Push("""{"type":"output_audio.delta","audio":"/w=="}""");
        b.Push("""{"type":"output_audio.delta","audio":"fw=="}""");
        b.Push("""{"type":"transcript","item_id":"answer","role":"assistant","text":"Answer"}""");
        var output = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var receiving = call.ReceiveTurnsAsync(new ProgressFixture<RealtimeChatUpdate>(update =>
        {
            var sample = new float[1]; call.Audio.Render(sample);
            Check(sample[0] > .99f && update.TurnComplete, "Atoms carries a split PCM sample across provider frames");
            output.TrySetResult();
        }));
        await output.Task.WaitAsync(token);
        await call.StopAsync();
        await receiving;

        var speech = Catalog("smallestai/lightning_v3.1/ava", "speech");
        var request = new RealtimeSpeechRequest(speech, "Hello", new SpeechSettings { Vercel = new(Voice: "other", Language: "nl") });
        var frames = request.Input().ToArray();
        Check(frames[0]["voice_id"]!.ToString() == "ava" && frames[0]["language"]!.ToString() == "nl"
            && frames[^1]["continue"]!.GetValue<bool>() == false, "Waves TTS honors a model voice shortcut and explicitly closes the input context");
        using var tts = new RealtimeTranscriptionChecks.ScriptedSocket();
        tts.Push("""{"status":"chunk","request_id":"a","data":{"audio":"AQI="}}""");
        tts.Push("""{"status":"complete","request_id":"a"}""");
        tts.Push("""{"status":"chunk","request_id":"b","data":{"audio":"AwQ="}}""");
        tts.Push("""{"status":"complete","request_id":"b"}""");
        var pcm = new List<SpeechChunk>();
        var clip = await request.RunAsync(tts, pcm.Add, token, TimeSpan.FromMilliseconds(50));
        Check(pcm.Count == 2 && clip.MediaType == "audio/wav" && BinaryPrimitives.ReadInt32LittleEndian(clip.Bytes.AsSpan(24)) == 24000
            && clip.Bytes.TakeLast(4).SequenceEqual(new byte[] { 1, 2, 3, 4 }), "Waves TTS streams late segments and saves full WAV");

        await RealtimeProviderParityChecks.RunAsync(token);

        JsonElement Lease(string url, string value) => JsonSerializer.SerializeToElement(new { url, token = value, expiresAt });
    }

    private static CatalogItem Catalog(string id, string type = "audio") => new(id, id, null, [id.Split('/')[0]], type) { Tags = ["realtime"] };
    private static void Check(bool success, string label)
    { if (!success) throw new InvalidOperationException("Agent voice: " + label); }

    private static void Reject(Func<Uri> read)
    {
        try { _ = read(); }
        catch (ClientFailure error) { Check(!error.Message.Contains("fixture", StringComparison.Ordinal), "invalid leases do not leak credentials"); return; }
        throw new InvalidOperationException("Agent voice: expected an invalid credential failure.");
    }

    private sealed class ProgressFixture<T>(Action<T> report) : IProgress<T>
    { public void Report(T value) => report(value); }
}

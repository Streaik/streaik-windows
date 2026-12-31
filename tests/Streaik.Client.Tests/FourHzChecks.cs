using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Client;

internal static class FourHzChecks
{
    internal static async Task RunAsync()
    {
        foreach (var engine in new[] { "light", "thinking" })
        {
            var model = new CatalogItem("fourhz/AmphionLive-Pro/" + engine, "4Hz", null, ["fourhz"], "audio") { Tags = ["realtime"] };
            Check(model.SupportsAmphion() && !model.SupportsRealtime());
            await CheckVoice(engine);
        }
        foreach (var name in new[] { "fourhz-spectrum", "fourhz-focus" })
        {
            var model = new CatalogItem("fourhz/" + name, "4Hz", null, ["fourhz"], "transcription") { Tags = ["realtime"] };
            Check(model.SupportsRealtime() && RealtimeTranscriptionModels.SupportsChatTurns(model));
            var choices = new AppAgentDefinition("STT", "", "") { Models = [new(model.Id)] };
            Check(ChatTranscriber.Choose([model], null, choices)?.Model == model);
            var request = new RealtimeTranscriptionRequest(model, "fourhz", "en", chat: true,
                native: new JsonObject { ["fourhz_enrollment_id"] = "enr_a", ["speaker_vad"] = false, ["reject_background_speech"] = true });
            var target = request.ReadTarget(JsonSerializer.SerializeToElement(new { token = "ticket+", expiresAt = 1060,
                url = "wss://api.fourhz.ai/v1/asr/realtime?speech_model=" + name }), DateTimeOffset.FromUnixTimeSeconds(1000));
            Check(request.SampleRate == 16000 && !target.Subprotocols.Any() && target.Uri.Query.Contains("token=ticket%2B"));
            Check(target.Uri.Query.Contains("fourhz_enrollment_id=enr_a") == (name == "fourhz-focus"));
            var transcript = new StreamingSttTranscript(request);
            Check(transcript.IsReady(JsonSerializer.SerializeToElement(new { type = "Begin", model = name })));
            var turns = new Turns();
            foreach (var (value, final) in new[] { ("Hi", false), ("Hello", false), ("Hello!", true), ("Hello!", true) })
                transcript.Receive(JsonSerializer.SerializeToElement(new { type = "Turn", turn_order = 4, transcript = value, end_of_turn = final }), false, null, turns);
            Check(turns.Values.SequenceEqual(["Hello!"]));
            Check(transcript.Receive(JsonSerializer.SerializeToElement(new { type = "Termination", audio_duration_seconds = 3.5 }), true, null, turns));
            Check(transcript.Snapshot().Text == "Hello!");
            using var timeout = new CancellationTokenSource(3000);
            using var stop = new CancellationTokenSource();
            using var socket = new RealtimeTranscriptionChecks.ScriptedSocket();
            var source = new RealtimeTranscriptionChecks.AudioSource(new byte[16010]);
            var sent = new List<string>();
            socket.OnBinarySend = frame => { sent.Add(frame.Length.ToString()); stop.Cancel(); };
            socket.OnSend = packet =>
            {
                sent.Add(packet.GetProperty("type").GetString()!);
                if (sent.Last() == "Terminate") socket.Push("""{"type":"Termination","audio_duration_seconds":1}""");
            };
            var running = new RealtimeTranscriptionSession(socket, request).RunAsync(source, stop.Token, timeout.Token, timeout.Token);
            Check(sent.Count == 0 && source.SampleRate == 0);
            socket.Push("""{"type":"Begin"}""");
            await running;
            Check(source.SampleRate == 16000 && sent.SequenceEqual(["UpdateConfiguration", "16000", "16000", "Terminate"]));
        }
    }
    private static async Task CheckVoice(string engine)
    {
        using var timeout = new CancellationTokenSource(3000);
        using var socket = new RealtimeTranscriptionChecks.ScriptedSocket();
        var sent = new System.Collections.Concurrent.ConcurrentQueue<JsonElement>();
        socket.Push("""{"type":"hello"}""");
        socket.OnSend = frame =>
        {
            sent.Enqueue(frame.Clone());
            switch (frame.GetProperty("type").GetString())
            {
                case "configure": Check(frame.GetProperty("engine").GetString() == engine); socket.Push("""{"type":"configured"}"""); break;
                case "playback_started" when frame.GetProperty("id").ValueEquals("b"): socket.Push("""{"type":"interrupt"}"""); break;
                case "played" when frame.GetProperty("id").ValueEquals("b"): socket.Push("""{"type":"session_ended"}"""); break;
            }
        };
        var index = 0;
        await using var live = new AmphionChat(engine, null, "", new Dictionary<string, LocalTool>(), null!, null!, async (_, started, stop) =>
        {
            await started(500);
            if (++index == 2) await Task.Delay(Timeout.Infinite, stop);
            return 500;
        }, (_, _) => Task.FromResult(false), _ => Task.FromResult<System.Net.WebSockets.WebSocket>(socket), timeout.Token);
        await live.StartAsync();
        var microphone = new RealtimeTranscriptionChecks.AudioSource(new byte[1280]);
        socket.OnBinarySend = frame => { Check(frame.Length == 1280); microphone.Stop(); };
        await live.CaptureMicrophoneAsync(microphone, timeout.Token);
        Check(microphone.SampleRate == 16000);
        foreach (var id in new[] { "a", "b" })
        {
            socket.Push(JsonSerializer.Serialize(new { type = "audio", id, generation = 1, bytes = 12 }));
            socket.Push("RIFF0000WAVE"u8.ToArray(), System.Net.WebSockets.WebSocketMessageType.Binary);
        }
        await live.ReceiveTurnsAsync(new Progress<RealtimeChatUpdate>());
        Check(sent.Select(e => e.GetProperty("type").GetString()).SequenceEqual(["configure", "playback_started", "played", "playback_started", "played"]));
        Check(sent.Last().GetProperty("interrupted").GetBoolean());
    }
    private sealed class Turns : IProgress<string>
    {
        internal List<string> Values { get; } = [];
        public void Report(string value) => Values.Add(value);
    }
    private static void Check(bool success) { if (!success) throw new Exception("4Hz voice contract failed."); }
}

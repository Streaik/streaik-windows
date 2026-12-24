using System.Text.Json;
using Streaik.Client;
using Socket = RealtimeTranscriptionChecks.ScriptedSocket;

internal static class GiggyRealtimeChecks
{
    private const string Id = "11111111-2222-4333-8444-555555555555", Secret = "giggy_ephemeral_fixture";

    internal static async Task RunAsync(CancellationToken token)
    {
        var now = DateTimeOffset.UtcNow;
        JsonElement Lease(string url, string secret = Secret, int expiry = 60) => JsonSerializer.SerializeToElement(new
        { url, token = secret, expiresAt = now.AddSeconds(expiry).ToUnixTimeSeconds() });
        var tts = new CatalogItem(GiggyRealtime.Speech + "/" + Id, "Giggy voice", null, ["giggy"], "speech") { Tags = ["realtime", "voice"] };
        var speech = new RealtimeSpeechRequest(tts, "Read this test aloud.", new() { Route = SpeechRoute.WebSocket });
        var expected = GiggyRealtime.TtsSocket(Id);
        var target = speech.ReadTarget(Lease(expected), now);
        Check(target.Uri.AbsoluteUri == expected + "?output_format=pcm_24000" && target.Subprotocols.SequenceEqual(["giggy-auth", "giggy-token." + Secret]));
        Reject(() => speech.ReadTarget(Lease(expected + "?unexpected=true"), now));
        Reject(() => speech.ReadTarget(Lease(expected, "giggy_sk_fixture"), now));
        Reject(() => speech.ReadTarget(Lease(expected, expiry: -1), now));
        using (var socket = new Socket())
        {
            var input = new List<string?>();
            socket.OnSend = frame => { input.Add(frame.GetProperty("text").GetString()); };
            socket.Push($$"""{"audio":"AQI=","segment":0,"generation_uuid":"{{Id}}"}""", fragment: true);
            socket.Push("""{"isFinal":true}""");
            var clip = await speech.RunAsync(socket, null, token);
            Check(input.SequenceEqual(["Read this test aloud.", ""]) && clip.SpeechResponse?.GetProperty("providerMetadata").GetProperty("giggy").GetProperty("segments").GetInt32() == 1);
        }
        using (var socket = new Socket())
        {
            socket.CloseFromServer();
            await RejectAsync(() => speech.RunAsync(socket, null, token));
        }

        var stt = new CatalogItem(GiggyRealtime.Stt, "Giggy STT", null, ["giggy"], "transcription") { Tags = ["realtime"] };
        var request = new RealtimeTranscriptionRequest(stt, "giggy", "nl");
        var microphone = request.ReadTarget(Lease(GiggyRealtime.SttSocket), now);
        Check(microphone.Subprotocols.SequenceEqual(target.Subprotocols) && microphone.Uri.Query.Length == 0);
        Reject(() => request.ReadTarget(Lease(expected), now));
        using (var socket = new Socket())
        using (var stop = new CancellationTokenSource())
        {
            var frames = 0;
            var source = new RealtimeTranscriptionChecks.AudioSource(new byte[640]);
            socket.OnBinarySend = bytes => { Check(bytes.Length == 640); frames++; stop.Cancel(); };
            socket.OnSend = frame =>
            {
                if (frame.GetProperty("type").ValueEquals("start"))
                {
                    Check(frame.GetProperty("sampleRateHz").GetInt32() == 16000 && frame.GetProperty("language").ValueEquals("nl"));
                    socket.Push($$"""{"type":"generation_created","generation_uuid":"{{Id}}"}""");
                    socket.Push($$"""{"type":"ready","generation_uuid":"{{Id}}","attempt":1,"sampleRateHz":16000}""");
                }
                else
                {
                    Check(frame.GetProperty("type").ValueEquals("stop") && frames == 1);
                    socket.Push($$"""{"type":"input_complete","generation_uuid":"{{Id}}","sequence":1}""");
                    socket.Push($$"""{"type":"transcription","generation_uuid":"{{Id}}","attempt":1,"sequence":1,"replace":true,"is_final":true,"alternatives":[{"transcript":""}]}""");
                    socket.Push($$"""{"type":"generation_updated","generation_uuid":"{{Id}}","status":"completed"}""");
                }
            };
            var result = await new RealtimeTranscriptionSession(socket, request).RunAsync(source, stop.Token, token, token);
            Check(result.Text == "" && result.DurationInSeconds == 0.02 && source.SampleRate == 16000 && source.Stopped);
        }
    }

    private static void Check(bool success)
    { if (!success) throw new InvalidOperationException("Giggy direct transport fixture failed."); }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (ClientFailure) { return; }
        throw new InvalidOperationException("Giggy accepted an invalid credential.");
    }

    private static async Task RejectAsync(Func<Task> action)
    {
        try { await action(); }
        catch (ClientFailure) { return; }
        throw new InvalidOperationException("Giggy accepted an incomplete socket response.");
    }
}

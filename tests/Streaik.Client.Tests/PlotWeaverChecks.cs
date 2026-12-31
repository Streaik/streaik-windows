using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Client;

internal static class PlotWeaverChecks
{
    private static void Check(bool condition)
    {
        if (!condition) throw new InvalidOperationException("PlotWeaver session assertion failed.");
    }

    public static async Task RunAsync(CancellationToken ct)
    {
        const string url = "wss://api.plotweaver.app/v1/transcriptions/stream";
        var model = new CatalogItem("plotweaver/storm-asr-2.0", "STORM", null, ["plotweaver"], "transcription") { Tags = ["realtime"] };
        Check(model.SupportsRealtime() && RealtimeTranscriptionModels.SupportsChatTurns(model));
        Check(!RealtimeTranscriptionModels.SupportsRealtime(model with { Id = "plotweaver/storm-asr-3.0" }));
        var request = new RealtimeTranscriptionRequest(model, "plotweaver", "yo", native: new JsonObject
            { ["keyterms"] = new JsonArray("Streaik"), ["format"] = "smart", ["endpoint_ms"] = 450, ["api_key"] = "not-sent" });
        var now = DateTimeOffset.UtcNow;
        JsonElement Ticket(string address = url, string token = "pw_tmp_abc.def", int ttl = 60) =>
            JsonSerializer.SerializeToElement(new { url = address, token, expiresAt = now.AddSeconds(ttl).ToUnixTimeSeconds() });
        var target = request.ReadTarget(Ticket(), now);
        Check(target.Uri.AbsoluteUri.StartsWith(url + "?api_key=pw_tmp_abc.def&", StringComparison.Ordinal));
        Check(target.Uri.Query.Contains("endpoint_ms=450") && target.Uri.Query.Contains("sample_rate=16000") && !target.Uri.Query.Contains("not-sent"));
        foreach (var bad in new[] { Ticket(url + "?redirect"), Ticket(token: "pw_prod_secret"), Ticket(ttl: -1), Ticket(ttl: 900) })
        {
            try { request.ReadTarget(bad, now); throw new InvalidOperationException("Accepted unsafe token."); } catch (ClientFailure) { }
        }
        using var socket = new RealtimeTranscriptionChecks.ScriptedSocket();
        using var stop = new CancellationTokenSource();
        var source = new RealtimeTranscriptionChecks.AudioSource(new byte[1280]);
        var configured = false;
        socket.OnSend = frame =>
        {
            if (frame.GetProperty("event").ValueEquals("configure"))
            {
                Check(frame.GetProperty("keyterms")[0].ValueEquals("Streaik") && !frame.TryGetProperty("api_key", out _));
                configured = true;
                return;
            }
            Check(frame.GetProperty("event").ValueEquals("end"));
            socket.Push("""{"event":"final","utterance_id":1,"text":"Hello","start_s":0,"end_s":1,"language":"yo","languages":["yo","en"]}""");
            socket.Push("""{"event":"final","utterance_id":1,"text":"duplicate"}""");
            socket.Push("""{"event":"closed","audio_seconds":3.2}""");
        };
        socket.OnBinarySend = frame =>
        {
            Check(configured && frame.Length == 1280);
            socket.Push("""{"event":"speech_started","utterance_id":1}""");
            socket.Push("""{"event":"partial","utterance_id":1,"text":"Hel"}""");
            stop.Cancel();
        };
        var result = await new RealtimeTranscriptionSession(socket, request).RunAsync(source, stop.Token, ct, ct);
        Check(source.Disposed && source.SampleRate == 16000 && result.Text == "Hello" && result.Segments.Length == 1);
        Check(result.Usage!.Value.GetProperty("audio_seconds").GetDecimal() == 3.2m);
        Check(result.ProviderMetadata!.Value.GetProperty("gateway").GetProperty("cost").GetDecimal() == 0.00016m);
        Check(!JsonSerializer.Serialize(result).Contains("pw_tmp_"));
    }
}

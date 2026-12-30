using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Streaik.Client;
using static RealtimeTranscriptionChecks;

internal static class Db60ChatChecks
{
    internal static async Task RunAsync(CancellationToken token)
    {
        const string id = "9c2e1d7a-0b3f-4e6a-8f1d-5a7b9c0e2d44";
        var model = new CatalogItem("db60/agents/" + id, "Desk", null, ["db60"], "audio") { Tags = ["realtime", "agent"] };
        Check(model.SupportsChat() && model.SupportsDb60() && !(model with { Type = "speech" }).SupportsDb60()
            && !(model with { Id = "db60/native-stt" }).SupportsDb60());
        var now = DateTimeOffset.UtcNow;
        var endpoint = "wss://api.60db.ai/ws/agents/stream/" + id;
        JsonElement Ticket(string url, string value, int seconds) => JsonSerializer.SerializeToElement(new
            { url, token = value, expiresAt = now.ToUnixTimeSeconds() + seconds });
        Check(Db60Chat.Credential(Ticket(endpoint, "temporary", 55), now).Url.AbsoluteUri == endpoint + "?token=temporary");
        foreach (var invalid in new[] { Ticket(endpoint, "expired", 0), Ticket(endpoint, "sk_secret", 55),
            Ticket(endpoint.Replace("api.60db.ai", "attacker.example"), "opaque", 50), Ticket(endpoint, "a&b", 50) })
        {
            try { Db60Chat.Credential(invalid, now); throw new InvalidOperationException("Accepted unsafe 60dB credential"); }
            catch (ClientFailure) { }
        }

        var socket = new ScriptedSocket();
        var events = Channel.CreateUnbounded<JsonElement>();
        var binary = Channel.CreateUnbounded<byte[]>();
        socket.OnSend = frame => events.Writer.TryWrite(frame.Clone());
        socket.OnBinarySend = frame => binary.Writer.TryWrite(frame.ToArray());
        await using var session = new Db60Chat(socket, token);
        var setup = session.StartAsync(token);
        var start = await events.Reader.ReadAsync(token);
        Check(start.GetProperty("event").ValueEquals("start") && start.GetProperty("format").ValueEquals("pcm16") && !setup.IsCompleted);
        socket.Push("""{"event":"started"}""", fragment: true);
        await setup;
        var receive = session.ReceiveTurnsAsync(new Progress<RealtimeChatUpdate>());
        Check((await binary.Reader.ReadAsync(token)).SequenceEqual(new byte[320]));
        using var toggle = CancellationTokenSource.CreateLinkedTokenSource(token);
        var mic = new AudioSource(Enumerable.Repeat((byte)1, 640).ToArray());
        var capture = session.CaptureMicrophoneAsync(mic, toggle.Token);
        byte[] sent;
        do { sent = await binary.Reader.ReadAsync(token); } while (sent.All(b => b == 0));
        Check(sent.Length == 320 && sent.All(b => b == 1));
        await toggle.CancelAsync();
        try { await capture; } catch (OperationCanceledException) when (toggle.IsCancellationRequested) { }
        Check(mic.Stopped && (await binary.Reader.ReadAsync(token)).All(b => b == 0));
        socket.Push(sent, WebSocketMessageType.Binary, 20);
        socket.Push("""{"event":"transfer"}""");
        Check((await events.Reader.ReadAsync(token)).GetProperty("outcome").ValueEquals("failed"));
        var samples = new float[4];
        session.Audio.Render(samples);
        Check(samples.All(s => s == 257 / 32768f));
        socket.Push("""{"event":"clear"}""");
        socket.Push("""{"event":"transfer"}""");
        await events.Reader.ReadAsync(token);
        session.Audio.Render(samples);
        Check(samples.All(s => s == 0));
        socket.Push("""{"event":"ended"}""");
        await receive;

        using var local = CancellationTokenSource.CreateLinkedTokenSource(token);
        var other = new ScriptedSocket { OnSend = frame => events.Writer.TryWrite(frame.Clone()), OnBinarySend = _ => { } };
        await using var hangingUp = new Db60Chat(other, local.Token);
        other.Push("""{"event":"started"}""");
        await hangingUp.StartAsync(token);
        await events.Reader.ReadAsync(token);
        var active = hangingUp.ReceiveTurnsAsync(new Progress<RealtimeChatUpdate>());
        await local.CancelAsync();
        try { await active; } catch (OperationCanceledException) when (local.IsCancellationRequested) { }
        Check((await events.Reader.ReadAsync(token)).GetProperty("event").ValueEquals("stop"));
    }

    private static void Check(bool success)
    {
        if (!success) throw new InvalidOperationException("60dB socket fixture failed.");
    }
}

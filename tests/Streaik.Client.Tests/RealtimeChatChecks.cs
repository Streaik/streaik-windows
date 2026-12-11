using System.Net.WebSockets;
using System.Text.Json;
using Streaik.Client;

internal static class RealtimeChatChecks
{
    internal static async Task RunAsync(CancellationToken token)
    {
        var model = new CatalogItem(RealtimeChatModels.Robotics, "Robotics", null, ["google"], "language") { Tags = ["realtime", "video"] };
        Check(model.SupportsCamera() && (model with { Tags = ["realtime"] }).SupportsChat()
            && !(model with { Tags = ["realtime"] }).SupportsCamera() && !(model with { Type = "transcription" }).SupportsChat(), "catalog capabilities");
        var sent = new List<JsonElement>();
        var socket = new RealtimeTranscriptionChecks.ScriptedSocket { OnSend = value => sent.Add(value.Clone()) };
        var replies = new List<RealtimeChatUpdate>();
        var next = new SemaphoreSlim(0);
        await using var session = new GeminiLiveChat(socket, token, video: true);
        socket.Push("""{"setupComplete":{}}""");
        await session.StartAsync(new { setup = new { model = model.Id } }, token);
        var receive = session.ReceiveTurnsAsync(new InlineProgress(update =>
        {
            replies.Add(update);
            if (update.TurnComplete) next.Release();
        }));

        Check(sent.Count == 1, "no camera or microphone data is sent during setup");
        var jpeg = new byte[] { 0xff, 0xd8, 0xff, 0xd9 };
        await session.SendJpegAsync(jpeg, token);
        await session.SendJpegAsync(jpeg, token);
        Check(sent.Count == 2 && sent[1].GetProperty("realtimeInput").GetProperty("video").GetProperty("mimeType").GetString() == "image/jpeg", "one JPEG per second");
        for (var turn = 0; turn < 2; turn++)
        {
            Check(await session.SendPromptAsync($"Prompt {turn}") && !await session.SendPromptAsync("Wait"), "one typed turn in flight");
            socket.Push("""{"serverContent":{"modelTurn":{"parts":[{"text":"Live "},{"text":"hidden","thought":true},{"text":"reply"}]}}}""",
                WebSocketMessageType.Binary, fragment: true);
            socket.Push(turn == 0 ? """{"serverContent":{"interrupted":true}}""" : """{"serverContent":{"turnComplete":true}}""");
            await next.WaitAsync(token);
        }
        await session.SendPcmAsync(new byte[] { 0, 1 }, token);
        await session.EndAudioAsync();
        Check(sent[^2].GetProperty("realtimeInput").GetProperty("audio").GetProperty("mimeType").GetString() == "audio/pcm;rate=16000"
            && sent[^1].GetProperty("realtimeInput").GetProperty("audioStreamEnd").GetBoolean(), "audio is separate from camera and ends independently");
        socket.Push("""{"goAway":{}}""");
        await receive;
        Check(string.Concat(replies.Select(update => update.Text)) == "Live replyLive reply", "two streamed text turns on one socket");
        using var invalid = JsonDocument.Parse("""{"url":"wss://example.com/","token":"auth_tokens/short-lived","expiresAt":4102444800}""");
        try { GeminiLiveChat.ReadTarget(invalid.RootElement, DateTimeOffset.UtcNow); }
        catch (ClientFailure) { return; }
        throw new InvalidOperationException("Realtime chat: must reject untrusted credential destinations.");
    }

    private static void Check(bool condition, string label)
    { if (!condition) throw new InvalidOperationException("Realtime chat: " + label); }

    private sealed class InlineProgress(Action<RealtimeChatUpdate> report) : IProgress<RealtimeChatUpdate>
    { public void Report(RealtimeChatUpdate value) => report(value); }
}

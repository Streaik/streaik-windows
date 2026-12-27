using System.Text.Json;
using Streaik.Client;
using static RealtimeTranscriptionChecks;

internal static class SpeechallTranscriptionChecks
{
    internal static async Task RunAsync(CancellationToken token)
    {
        var model = new CatalogItem("speechall/vendor.live", "Speechall", null, ["speechall"], "transcription") { Tags = ["realtime"] };
        Require(model.SupportsRealtime() && !(model with { Tags = [] }).SupportsRealtime(), "discovery requires the realtime tag");
        Require(!RealtimeTranscriptionModels.SupportsChatTurns(model) &&
            ChatTranscriber.Choose([model], null, new AppAgentDefinition("Voice", "", "") { Models = [new(model.Id)] }) is null,
            "saved Speechall selection cannot become a voice-chat transcriber");
        var config = new RealtimeTranscriptionRequest(model, "speechall", "nl");
        Require(config.Body()["sessionConfig"]?["providerOptions"]?["speechall"]?["language"]?.GetValue<string>() == "nl", "native language");
        const string url = "wss://api.speechall.com/v1/transcribe?model=vendor.live&language=nl&output_format=json";
        using var lease = JsonDocument.Parse($$"""{"url":"{{url}}","token":"ephemeral","expiresAt":1060}""");
        var target = config.ReadTarget(lease.RootElement, DateTimeOffset.FromUnixTimeSeconds(1000));
        Require(target.Uri.AbsoluteUri == url && target.Bearer is null && target.Subprotocols.SequenceEqual(["speechall.streaming.v1", "sa-stream.ephemeral"]), "direct socket and credential subprotocols");
        using var injected = JsonDocument.Parse($$"""{"url":"{{url}}&api_key=bad","token":"ephemeral","expiresAt":1060}""");
        try { config.ReadTarget(injected.RootElement, DateTimeOffset.FromUnixTimeSeconds(1000)); throw new InvalidOperationException("Unsafe Speechall URL accepted"); }
        catch (ClientFailure) { }

        using var stop = new CancellationTokenSource();
        var pcm = new byte[] { 0, 0x80, 0xff, 0x7f };
        var source = new AudioSource(pcm);
        using var socket = new ScriptedSocket();
        var heard = new List<string>();
        socket.OnTextSend = _ => throw new InvalidOperationException("Speechall client must not send text events.");
        socket.OnBinarySend = bytes =>
        {
            Require(bytes.Span.SequenceEqual(pcm), "unaltered headerless PCM");
            socket.Push("""{"text":"first"}""", fragment: true);
            socket.Push("""{"type":"status"}""");
            socket.Push("replacement");
        };
        var final = await SpeechallTranscription.RunAsync(socket, source, stop.Token, token, token, new Inline(update =>
        {
            Require(update.Confirmed.Text.Length == 0, "snapshots are never confirmed text");
            heard.Add(update.Partial);
            if (update.Partial == "replacement") stop.Cancel();
        }), () => { });
        Require(final == "replacement" && heard.SequenceEqual(["first", "replacement"]), "explicit stop returns only the latest snapshot");
        Require(source.SampleRate == 16000 && source.Stopped && source.Disposed, "capture is cleaned up");

        var dropped = new AudioSource();
        using var closed = new ScriptedSocket();
        closed.CloseFromServer();
        try
        {
            await SpeechallTranscription.RunAsync(closed, dropped, CancellationToken.None, token, token, null, () => { });
            throw new InvalidOperationException("Speechall accepted an unsolicited close as a successful stop.");
        }
        catch (ClientFailure) { }
        Require(dropped.Stopped && dropped.Disposed, "remote close releases capture");
    }

    private sealed class Inline(Action<RealtimeTranscriptionUpdate> report) : IProgress<RealtimeTranscriptionUpdate>
    {
        public void Report(RealtimeTranscriptionUpdate value) => report(value);
    }

    private static void Require(bool condition, string message)
    { if (!condition) throw new InvalidOperationException("Speechall: " + message); }
}

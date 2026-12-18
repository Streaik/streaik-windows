using System.Text.Json;
using Streaik.Client;

internal static class BreadTranscriptionChecks
{
    internal static void Run()
    {
        var model = new CatalogItem("breadtts/bread-stt-1", "BreadTTS", null, ["breadtts"], "transcription") { Tags = ["realtime"] };
        var request = new RealtimeTranscriptionRequest(model, "breadtts", "prefer_en");
        var now = DateTimeOffset.FromUnixTimeSeconds(1000);
        using var lease = JsonDocument.Parse("""{"url":"wss://api.breadtts.com/v1/audio/transcriptions/stream","token":"rt_fixture","expiresAt":1060}""");
        var target = request.ReadTarget(lease.RootElement, now);
        Require(target.Subprotocols.SequenceEqual(["bread-stt", "rt_fixture"]) && target.Uri.Query.Contains("language=prefer_en"), "socket target");
        Require(RealtimeTranscriptionModels.SupportsChatTurns(model) && TranscriptionRoute.AudioTranscriptions.SupportsFile(model)
            && TranscriptionRoute.ApiStream.SupportsFile(model), "realtime and offered file routes are independent");
        Require(ChatTranscriber.Choose([model], null, new AppAgentDefinition("Voice", "", "") { Models = [new(model.Id)] })?.Model == model,
            "agent selection");

        var confirmed = new List<RealtimeTranscriptionUpdate>();
        var page = new BreadTranscriptionState(new Inline<RealtimeTranscriptionUpdate>(confirmed.Add), null);
        var utterances = new List<string>();
        var chat = new BreadTranscriptionState(null, new Inline<string>(utterances.Add));
        foreach (var state in new[] { page, chat })
        {
            Connect(state, null);
            Push(state); Push(state);
            Deliver(state, """{"type":"partial","seq":2,"text":"Draft"}""");
            Deliver(state, """{"type":"final","seq":3,"start_ms":0,"end_ms":100,"text":"First."}""");
            Require(utterances.Count == 0, "a sentence is not a chat turn");
            Connect(state, 3200);
            var replay = state.Replay();
            Require(replay is [{ Start: 1600, End: 3200 }], "only unconfirmed audio replays");
            state.MarkSent(replay[0].End);
            Deliver(state, """{"type":"final","seq":2,"start_ms":0,"end_ms":100,"text":"First."}""");
            Deliver(state, """{"type":"final","seq":3,"start_ms":200,"end_ms":300,"text":"Second."}""");
            Deliver(state, """{"type":"speech_ended","seq":4}""");
            Connect(state, 4800);
            Require(state.Replay().Length == 0, "do not replay a delivered turn");
            Deliver(state, """{"type":"final","seq":2,"start_ms":200,"end_ms":300,"text":"Second."}""");
            Deliver(state, """{"type":"speech_ended","seq":3}""");
            Push(state);
            Deliver(state, """{"type":"final","seq":4,"start_ms":300,"end_ms":400,"text":"Second."}""");
            Deliver(state, """{"type":"speech_ended","seq":5}""");
            Require(Deliver(state, """{"type":"finalized","seq":6}""", true), "stop awaits finalize acknowledgment");
        }
        Require(confirmed[0].Partial == "Draft" && page.Snapshot().Segments.Select(s => s.EndSecond).SequenceEqual([.1, .2, .3]), "rebased unique segments");
        Require(utterances.SequenceEqual(["First. Second.", "Second."]), "chat turns are unique but deliberate repetition works");
    }

    private static void Connect(BreadTranscriptionState state, int? micPosition)
    {
        state.Connect(micPosition is not null);
        Deliver(state, """{"type":"session","session_id":"sess_fixture"}""");
        Deliver(state, micPosition is { } p
            ? $$"""{"type":"ready","seq":1,"resume_token":"rs_fixture","resumed":true,"mic_position":{{p}}}"""
            : """{"type":"ready","seq":1,"resume_token":"rs_fixture"}""");
    }

    private static void Push(BreadTranscriptionState state) => state.MarkSent(state.Enqueue(new byte[3200]).End);
    private static bool Deliver(BreadTranscriptionState state, string json, bool finalizing = false)
    {
        using var doc = JsonDocument.Parse(json);
        return state.Receive(doc.RootElement, finalizing);
    }

    private static void Require(bool condition, string message)
    { if (!condition) throw new InvalidOperationException("BreadTTS: " + message); }

    private sealed class Inline<T>(Action<T> report) : IProgress<T>
    { public void Report(T value) => report(value); }
}

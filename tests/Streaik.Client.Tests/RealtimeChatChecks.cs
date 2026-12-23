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
        for (var turn = 0; turn < 2; turn++)
        {
            // Spoken input and assistant text may arrive in independent packets, before any audioStreamEnd.
            socket.Push("""{"serverContent":{"inputTranscription":{"text":"spoken "}}}""");
            socket.Push("""{"serverContent":{"inputTranscription":{"text":"turn"}}}""");
            socket.Push("""{"usageMetadata":{"promptTokenCount":7,"cachedContentTokenCount":3,"cacheTokensDetails":[{"modality":"TEXT","tokenCount":3}]}}""");
            socket.Push("""{"serverContent":{"outputTranscription":{"text":"heard"},"modelTurn":{"parts":[{"text":"duplicate"}]},"turnComplete":true},"usageMetadata":{"responseTokenCount":2,"thoughtsTokenCount":1,"totalTokenCount":10}}""");
            await next.WaitAsync(token);
        }
        await session.SendPcmAsync(new byte[] { 0, 1 }, token);
        await session.EndAudioAsync();
        Check(sent[^2].GetProperty("realtimeInput").GetProperty("audio").GetProperty("mimeType").GetString() == "audio/pcm;rate=16000"
            && sent[^1].GetProperty("realtimeInput").GetProperty("audioStreamEnd").GetBoolean(), "audio is separate from camera and ends independently");
        socket.Push("""{"goAway":{}}""");
        await receive;
        Check(string.Concat(replies.Select(update => update.Input)) == "spoken turnspoken turn"
            && string.Concat(replies.Select(update => update.Text)) == "Live replyLive replyheardheard",
            "two typed and two spoken turns on one socket; no duplicate assistant text");
        Check(replies.Where(update => update.Message is not null).Select(update =>
            ((JsonElement)update.Message!.Metadata!["usage"]).GetProperty("totalTokens").GetInt32()).SequenceEqual([10, 10]),
            "Gemini usage snapshots are booked once at each turn boundary, even when counts match across turns");
        await CheckChatTranscriptionAsync();
        using var invalid = JsonDocument.Parse("""{"url":"wss://example.com/","token":"auth_tokens/short-lived","expiresAt":4102444800}""");
        try { GeminiLiveChat.ReadTarget(invalid.RootElement, DateTimeOffset.UtcNow); }
        catch (ClientFailure) { return; }
        throw new InvalidOperationException("Realtime chat: must reject untrusted credential destinations.");
    }

    private static async Task CheckChatTranscriptionAsync()
    {
        var google = new CatalogItem("google/gemini-3.5-transcribe-live", "Google", null, ["google"], "transcription") { Tags = ["realtime"] };
        var openai = new CatalogItem("openai/gpt-live-transcribe", "OpenAI", null, ["openai"], "transcription") { Tags = ["realtime"] };
        var mistral = new CatalogItem("mistral/voxtral-mini-transcribe-realtime-2602", "Mistral", null, ["mistral"], "transcription") { Tags = ["realtime"] };
        using var definition = JsonDocument.Parse("""{"transcription":{"id":"google/gemini-3.5-transcribe-live","providerMetadata":{"google":{"language":"nl"}}}}""");
        var agent = new AppAgentDefinition("Agent", "", "") { Extra = new() { ["transcription"] = definition.RootElement.GetProperty("transcription") } };
        var fallback = new AppAgentDefinition("Fallback", "", "") { Models = [new(mistral.Id), new(openai.Id)] };
        Check(ChatTranscriber.Choose([google, openai, mistral], agent, fallback) == new ChatTranscriber(google, "nl")
            && ChatTranscriber.Choose([openai, mistral], agent, fallback)?.Model == openai
            && ChatTranscriber.Choose([mistral], null, fallback) is null, "agent first; only turn-capable fallback models");

        var utterances = new List<string>();
        var observe = new InlineTextProgress(utterances.Add);
        var gemini = new RealtimeChatUtterances("google", observe);
        Deliver(gemini, """{"serverContent":{"interimInputTranscription":{"text":"draft"}}}""");
        Deliver(gemini, """{"serverContent":{"inputTranscription":{"text":"one"}}}""");
        Check(utterances.Count == 0, "never submit draft or non-terminal Google fragments");
        Deliver(gemini, """{"serverContent":{"inputTranscription":{"text":"two"},"turnComplete":true}}""");
        Deliver(gemini, """{"serverContent":{"inputTranscription":{"text":"next"},"turnComplete":true}}""");
        Deliver(gemini, """{"serverContent":{"turnComplete":true}}""");
        Check(utterances.SequenceEqual(["one two", "next"]), "Google sends completed utterances only");

        utterances.Clear();
        var whisper = new RealtimeChatUtterances("openai", observe);
        Deliver(whisper, """{"type":"input_audio_buffer.committed","item_id":"a"}""");
        Deliver(whisper, """{"type":"input_audio_buffer.committed","item_id":"b"}""");
        Deliver(whisper, """{"type":"conversation.item.input_audio_transcription.completed","item_id":"b","transcript":"second"}""");
        Check(utterances.Count == 0, "out-of-order completions wait for older utterances");
        Deliver(whisper, """{"type":"conversation.item.input_audio_transcription.completed","item_id":"a","transcript":"first"}""");
        Deliver(whisper, """{"type":"input_audio_buffer.committed","item_id":"a"}""");
        Deliver(whisper, """{"type":"conversation.item.input_audio_transcription.completed","item_id":"a","transcript":"duplicate"}""");
        Check(utterances.SequenceEqual(["first", "second"]), "OpenAI utterances are emitted once and in microphone order");

        var audio = new OpenAIChatAudio();
        var silence = new byte[4800];
        var voice = new byte[4800];
        for (var i = 1; i < voice.Length; i += 2) voice[i] = 32;
        var commits = 0;
        var sent = 0;
        ValueTask Send(ReadOnlyMemory<byte> frame) { sent += frame.Length; return ValueTask.CompletedTask; }
        ValueTask Commit() { Check(sent >= 4800, "minimum OpenAI commit size"); commits++; sent = 0; return ValueTask.CompletedTask; }
        for (var i = 0; i < 10; i++) await audio.PushAsync(silence, Send, Commit);
        Check(sent == 0 && commits == 0, "idle silence makes no requests");
        for (var take = 0; take < 2; take++)
        {
            await audio.PushAsync(voice, Send, Commit);
            for (var i = 0; i < 7; i++) await audio.PushAsync(silence, Send, Commit);
        }
        Check(commits == 2, "two silence-delimited takes without stopping capture");

        static void Deliver(RealtimeChatUtterances turns, string json)
        {
            using var packet = JsonDocument.Parse(json);
            turns.Receive(packet.RootElement);
        }
    }

    private static void Check(bool condition, string label)
    { if (!condition) throw new InvalidOperationException("Realtime chat: " + label); }

    private sealed class InlineProgress(Action<RealtimeChatUpdate> report) : IProgress<RealtimeChatUpdate>
    { public void Report(RealtimeChatUpdate value) => report(value); }

    private sealed class InlineTextProgress(Action<string> report) : IProgress<string>
    { public void Report(string value) => report(value); }
}

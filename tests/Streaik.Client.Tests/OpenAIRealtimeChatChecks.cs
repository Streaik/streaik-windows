using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.Client;
using Streaik.Vercel.Models;
using Socket = RealtimeTranscriptionChecks.ScriptedSocket;

internal static class OpenAIRealtimeChatChecks
{
    internal static async Task RunAsync(CancellationToken token)
    {
        var model = new CatalogItem("openai/gpt-realtime", "OpenAI", null, ["openai"], "audio") { Tags = ["realtime"] };
        Check(model.SupportsChat() && !model.SupportsCamera()
            && !(model with { Id = "openai/gpt-live-1.2" }).SupportsChat()
            && !(model with { Id = "openai/gpt-realtime-whisper" }).SupportsChat()
            && !(model with { Type = "speech" }).SupportsChat(), "chat accepts only the native Realtime audio variant");
        var preset = model with { Id = "openai/gpt-realtime-2.1-mini/cedar", Tags = ["realtime", "voice"] };
        var live = preset with { Id = "openai/gpt-live-1.2/luciernaga", Tags = ["realtime", "voice", "video"] };
        Check(preset.SupportsChat() && !live.SupportsChat()
            && ModelSelection.VisibleModels([model, preset, live], false).SequenceEqual([model])
            && ModelSelection.VisibleModels([model, preset, live], true).Contains(live), "Live aliases are listed but not launchable, and Voice filtering does not hide the base model");
        Check(OpenAIRealtimeChat.Settings(null, RealtimeChatModels.OpenAIRealtimeIdentity(preset.Id)?.Voice)["audio"]?["output"]?["voice"]?.GetValue<string>() == "cedar"
            && OpenAIRealtimeChat.Settings(null)["audio"]?["output"]?["voice"] is null, "voice alias changes startup voice but leaves base defaults alone");

        using var socket = new Socket();
        var sent = new List<JsonElement>();
        socket.OnSend = item => sent.Add(item.Clone());
        socket.Push("""{"type":"session.created"}""");
        socket.Push("""{"type":"session.updated"}""", fragment: true);
        await using var chat = new OpenAIRealtimeChat(socket, model.Id, token);
        await chat.StartAsync(OpenAIRealtimeChat.Settings("Be concise."),
            [PortableConversations.Message(Role.assistant, [new TextUIPart { Text = "History" }])], token);
        var session = sent[0].GetProperty("session");
        Check(session.GetProperty("type").ValueEquals("realtime")
            && session.GetProperty("audio").GetProperty("input").GetProperty("format").GetProperty("rate").GetInt32() == 24000
            && sent[1].GetProperty("item").GetProperty("content")[0].GetProperty("text").ValueEquals("History"), "session update and history precede capture");
        var mic = new Mic();
        await chat.CaptureMicrophoneAsync(mic, token);
        Check(mic.Disposed && sent[2].GetProperty("type").ValueEquals("input_audio_buffer.append")
            && sent[2].GetProperty("audio").ValueEquals("/38="), "PCM capture uses native audio buffer events");
        Check(await chat.SendPromptAsync("Typed turn") && !await chat.SendPromptAsync("Do not overlap")
            && sent[^2].GetProperty("type").ValueEquals("conversation.item.create") && sent[^1].GetProperty("type").ValueEquals("response.create"), "typed turns use the same session");

        var updates = new List<RealtimeChatUpdate>();
        var progress = new ProgressSink(updates.Add);
        Feed("""{"type":"input_audio_buffer.committed","item_id":"user"}""");
        Feed("""{"type":"response.created","response":{"id":"a"}}""");
        Feed("""{"type":"response.output_audio.delta","response_id":"a","delta":"/38="}""");
        Feed("""{"type":"response.output_audio_transcript.delta","response_id":"a","delta":"Hi"}""");
        Feed("""{"type":"response.output_audio_transcript.done","response_id":"a","transcript":"Hi there!"}""");
        Feed("""{"type":"response.done","response":{"id":"a","status":"completed"}}""");
        Feed("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"user","transcript":"Hello"}""");
        var pcm = new float[1];
        chat.Audio.Render(pcm);
        Check(pcm[0] > .99f && chat.Audio.SampleRate == 24000, "OpenAI PCM output plays through the native queue");
        Check(updates[0].Message!.Parts.Count == 0 && updates.Last().Message!.Id == updates[0].Message!.Id
            && updates.Any(item => item.TurnComplete) && updates.Where(item => !item.Provisional && item.Message is not null)
                .Select(item => PortableConversations.Text(item.Message!)).SequenceEqual(["Hi there!", "Hello"]), "late microphone transcription and assistant text remain separate");

        Feed("""{"type":"response.created","response":{"id":"b"}}""");
        Feed("""{"type":"response.output_audio.delta","response_id":"b","delta":"/38="}""");
        Feed("""{"type":"input_audio_buffer.speech_started"}""");
        Feed("""{"type":"response.output_audio.delta","response_id":"b","delta":"/38="}""");
        chat.Audio.Render(pcm);
        Check(pcm[0] == 0, "barge-in drops interrupted audio");
        const string billed = """{"type":"response.done","response":{"id":"b","status":"cancelled","usage":{"input_tokens":8,"output_tokens":2,"total_tokens":10,"input_token_details":{"audio_tokens":8,"cached_tokens":1,"cached_tokens_details":{"audio_tokens":1}},"output_token_details":{"reasoning_tokens":1}}}}""";
        Feed(billed);
        Feed(billed);
        const string asr = """{"type":"conversation.item.input_audio_transcription.completed","item_id":"late","content_index":0,"usage":{"type":"duration","seconds":2.25}}""";
        Feed(asr);
        Feed(asr);
        var saved = new Conversation();
        saved.Messages.AddRange(updates.Where(update => update.Message is { } row && PortableConversations.HasRealtimeUsage(row)).Select(update => update.Message!));
        var reloaded = PortableConversations.Parse(PortableConversations.Write(saved)).Messages;
        Check(reloaded.Count == 2 && reloaded.All(row => row.Parts.Count == 0), "interrupted response and auxiliary ASR usage survive replay without a transcript or duplicate");
        var usage = (JsonElement)reloaded[0].Metadata!["usage"];
        var native = (JsonElement)reloaded[0].Metadata!["providerMetadata"];
        Check(usage.GetProperty("totalTokens").GetInt32() == 10 && !native.TryGetProperty("gateway", out _) && native.GetProperty("openai")
            .GetProperty("usage").GetProperty("input_token_details").GetProperty("cached_tokens_details").GetProperty("audio_tokens").GetInt32() == 1,
            "cache modality survives without booking audio at text rates");
        Check(((JsonElement)reloaded[1].Metadata!["usage"]).GetProperty("durationInSeconds").GetDouble() == 2.25 &&
            PortableConversations.MetadataString(reloaded[1], "model") == "openai/gpt-4o-mini-transcribe", "ASR uses its actual model and reports duration");
        socket.CloseFromServer();
        try { await chat.ReceiveTurnsAsync(progress); }
        catch (ClientFailure error) when (error.Message.Contains("disconnected", StringComparison.Ordinal)) { return; }
        throw new InvalidOperationException("OpenAI socket close was not reported.");

        void Feed(string json)
        {
            using var message = JsonDocument.Parse(json);
            chat.Observe(message.RootElement, progress);
        }
    }

    private static void Check(bool success, string description)
    { if (!success) throw new InvalidOperationException("OpenAI Realtime: " + description); }

    private sealed class ProgressSink(Action<RealtimeChatUpdate> report) : IProgress<RealtimeChatUpdate>
    { public void Report(RealtimeChatUpdate value) => report(value); }

    private sealed class Mic : IPcmAudioSource, IPcmAudioCapture
    {
        public bool Disposed { get; private set; }
        public ValueTask<IPcmAudioCapture> StartAsync(int rate, CancellationToken token)
        { Check(rate == 24000, "microphone runs at the negotiated rate"); return ValueTask.FromResult<IPcmAudioCapture>(this); }
        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadAsync([EnumeratorCancellation] CancellationToken token)
        { await Task.Yield(); token.ThrowIfCancellationRequested(); yield return new byte[] { 255, 127 }; }
        public void Stop() { }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }
}

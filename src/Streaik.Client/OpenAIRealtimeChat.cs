using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Streaik.Vercel.Models;
using static Streaik.Client.RealtimeTranscriptionRequest;

namespace Streaik.Client;

public static partial class RealtimeChatModels
{
    [GeneratedRegex(@"^openai/(gpt-(?:4o-)?realtime(?:-[a-z0-9.]+)*)(?:/([a-z]+))?\z", RegexOptions.CultureInvariant)]
    private static partial Regex OpenAIRealtimeModel();
    [GeneratedRegex(@"(?:^|[-.])(?:transcribe|transcription|whisper|stt|asr|tts)(?:[-.]|$)", RegexOptions.CultureInvariant)]
    private static partial Regex OpenAIRealtimeNonChat();

    // Eligibility is published by the gateway. Parse the native model separately from the voice suffix.
    internal static (string Model, string? Voice)? OpenAIRealtimeIdentity(string id)
    {
        var match = OpenAIRealtimeModel().Match(id);
        if (!match.Success || OpenAIRealtimeNonChat().IsMatch(match.Groups[1].Value)) return null;
        return (match.Groups[1].Value, match.Groups[2].Success ? match.Groups[2].Value : null);
    }

    internal static bool IsOpenAIRealtime(string id) => OpenAIRealtimeIdentity(id) is not null;

    public static bool SupportsOpenAIRealtime(this CatalogItem model) => model.Type == "audio"
        && model.Tags.Contains("realtime") && IsOpenAIRealtime(model.Id);
}

public sealed partial class StreaikApi
{
    public async Task<OpenAIRealtimeChat> ConnectOpenAIRealtimeAsync(CatalogItem model, IEnumerable<UIMessage> history,
        string? instructions, CancellationToken token)
    {
        if (!model.SupportsOpenAIRealtime()) throw new ClientFailure("Choose an OpenAI Realtime conversation model.");
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
        startup.CancelAfter(TimeSpan.FromSeconds(25));
        var socket = new ClientWebSocket();
        var connected = false;
        try
        {
            var settings = OpenAIRealtimeChat.Settings(instructions, RealtimeChatModels.OpenAIRealtimeIdentity(model.Id)?.Voice);
            var session = (JsonObject)settings.DeepClone();
            session["model"] = model.Id;
            var credential = new JsonObject { ["session"] = session, ["expires_after"] = new JsonObject { ["anchor"] = "created_at", ["seconds"] = 60 } };
            var target = await OpenAIRealtimeTargetAsync(model, credential, new(ApiOperation.Chat, model, "openai"), startup.Token).ConfigureAwait(false);
            socket.Options.SetRequestHeader("Authorization", "Bearer " + target.Bearer);
            await socket.ConnectAsync(target.Uri, RealtimeSocketHttp, startup.Token).ConfigureAwait(false);
            var chat = new OpenAIRealtimeChat(socket, model.Id, token) { Pricing = model.Pricing };
            await chat.StartAsync(settings, history, startup.Token).ConfigureAwait(false);
            connected = true;
            return chat;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new ClientFailure("The OpenAI Realtime connection timed out."); }
        catch (Exception error) when (error is JsonException or WebSocketException or HttpRequestException or IOException)
        {
            token.ThrowIfCancellationRequested();
            throw new ClientFailure("The OpenAI Realtime WebSocket could not connect.");
        }
        finally { if (!connected) socket.Dispose(); }
    }
}

public sealed class OpenAIRealtimeChat(WebSocket socket, string model, CancellationToken lifetime) : IRealtimeChatSession
{
    private const int Rate = 24000;
    private const int FrameLimit = 1024 * 1024;
    private readonly SemaphoreSlim sending = new(1, 1);
    private readonly byte[] receiveBuffer = new byte[16384];
    private readonly Dictionary<string, UIMessage> input = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Output> output = new(StringComparer.Ordinal);
    private readonly HashSet<string> terminalResponses = new(StringComparer.Ordinal);
    private readonly HashSet<(string Item, long Index)> transcriptionUsage = [];
    private string? transcriptionModel;
    internal JsonElement? Pricing { get; init; }
    private int sequence, responding;
    private sealed class Output(int audioIndex)
    {
        internal int AudioIndex { get; } = audioIndex;
        internal DateTimeOffset Timestamp { get; } = DateTimeOffset.UtcNow;
        internal string? RowId;
        internal string Text = "";
        internal bool Interrupted;
    }

    public bool SupportsVideo => false;
    public OmnioAudio Audio { get; } = new(Rate);

    internal static JsonObject Settings(string? instructions, string? voice = null)
    {
        static JsonObject Format() => new() { ["type"] = "audio/pcm", ["rate"] = Rate };
        var result = new JsonObject
        {
            ["type"] = "realtime", ["output_modalities"] = new JsonArray("audio"),
            ["audio"] = new JsonObject
            {
                ["input"] = new JsonObject { ["format"] = Format(), ["transcription"] = new JsonObject { ["model"] = "gpt-4o-mini-transcribe" },
                    ["turn_detection"] = new JsonObject { ["type"] = "server_vad", ["create_response"] = true, ["interrupt_response"] = true } },
                ["output"] = new JsonObject { ["format"] = Format() }
            }
        };
        if (!string.IsNullOrWhiteSpace(instructions)) result["instructions"] = instructions;
        if (voice is not null) result["audio"]!["output"]!["voice"] = voice;
        return result;
    }

    internal async Task StartAsync(JsonObject settings, IEnumerable<UIMessage> history, CancellationToken token)
    {
        transcriptionModel = settings["audio"]?["input"]?["transcription"]?["model"]?.GetValue<string>();
        await SendAsync(new() { ["type"] = "session.update", ["session"] = settings }, token).ConfigureAwait(false);
        while (true)
        {
            using var message = await ReadAsync(token).ConfigureAwait(false) ?? throw Disconnected();
            var kind = ReadString(message.RootElement, "type");
            if (kind == "error") throw new ClientFailure("OpenAI rejected the Realtime session configuration.");
            if (kind == "session.updated") break;
        }
        var items = history.TakeLast(48).Where(row => row.Role is Role.user or Role.assistant)
            .Select(row => (row.Role, Text: PortableConversations.Text(row))).Where(row => !string.IsNullOrWhiteSpace(row.Text)).ToArray();
        var remaining = 24000;
        var replay = new Stack<JsonObject>();
        foreach (var (role, text) in items.Reverse())
        {
            var size = Math.Min(remaining, Math.Min(text.Length, 4000));
            replay.Push(TextItem(role, text[^size..]));
            if ((remaining -= size) == 0) break;
        }
        foreach (var item in replay) await SendAsync(item, token).ConfigureAwait(false);
    }

    public async Task<bool> SendPromptAsync(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 16000 || Interlocked.CompareExchange(ref responding, 1, 0) != 0) return false;
        await SendAsync(TextItem(Role.user, text.Trim()), lifetime).ConfigureAwait(false);
        await SendAsync(new() { ["type"] = "response.create" }, lifetime).ConfigureAwait(false);
        return true;
    }

    private static JsonObject TextItem(Role role, string text) => new()
    {
        ["type"] = "conversation.item.create", ["item"] = new JsonObject
        {
            ["type"] = "message", ["role"] = role == Role.user ? "user" : "assistant",
            ["content"] = new JsonArray(new JsonObject { ["type"] = role == Role.user ? "input_text" : "output_text", ["text"] = text })
        }
    };

    public async Task CaptureMicrophoneAsync(IPcmAudioSource source, CancellationToken token)
    {
        await using var capture = await source.StartAsync(Rate, token).ConfigureAwait(false);
        await foreach (var pcm in capture.ReadAsync(token).ConfigureAwait(false))
        {
            if (!pcm.IsEmpty && pcm.Length <= Rate * 2 && pcm.Length % 2 == 0)
                await SendAsync(new() { ["type"] = "input_audio_buffer.append", ["audio"] = Convert.ToBase64String(pcm.Span) }, token).ConfigureAwait(false);
        }
    }

    public Task SendJpegAsync(byte[] jpeg, CancellationToken token) => Task.CompletedTask;

    public async Task ReceiveTurnsAsync(IProgress<RealtimeChatUpdate> updates)
    {
        try
        {
            while (true)
            {
                using var item = await ReadAsync(lifetime).ConfigureAwait(false);
                if (item is null) throw Disconnected();
                Observe(item.RootElement, updates);
                _ = Audio.Drain(progress: false);
            }
        }
        catch (Exception error) when (error is JsonException or WebSocketException or IOException)
        {
            lifetime.ThrowIfCancellationRequested();
            throw Disconnected();
        }
    }

    internal void Observe(JsonElement item, IProgress<RealtimeChatUpdate> updates)
    {
        var kind = ReadString(item, "type");
        var response = Field(item, "response");
        var responseId = ReadString(item, "response_id") ?? ReadString(response, "id");
        var id = ReadString(item, "item_id");
        if (kind == "conversation.item.input_audio_transcription.completed" && id is not null && Field(item, "usage") is var usage && RealtimeUsage.Has(usage)
            && transcriptionUsage.Add((id, RealtimeUsage.Count(Field(item, "content_index")) ?? 0)))
        {
            var measured = PortableConversations.Message(Role.assistant, [], timestamp: DateTimeOffset.UtcNow);
            if (transcriptionModel is { } asr) measured.Metadata!["model"] = asr.StartsWith("openai/", StringComparison.Ordinal) ? asr : "openai/" + asr;
            RealtimeUsage.Apply(measured, usage, "openai", "transcription");
            updates.Report(new() { Message = measured });
        }
        switch (kind)
        {
            case "input_audio_buffer.speech_started":
                Audio.Stop();
                foreach (var pending in output.Values) pending.Interrupted = true;
                break;
            case "input_audio_buffer.committed" when id is not null && !input.ContainsKey(id):
                if (input.Count >= 128) throw new ClientFailure("Too many pending OpenAI Realtime transcripts.");
                var user = PortableConversations.Message(Role.user, [], timestamp: DateTimeOffset.UtcNow);
                input.Add(id, user);
                updates.Report(new() { Message = user, Provisional = true });
                break;
            case "conversation.item.input_audio_transcription.completed" when id is not null && input.Remove(id, out var turn):
                var text = ReadString(item, "transcript");
                if (!string.IsNullOrWhiteSpace(text))
                {
                    var completed = PortableConversations.Message(Role.user, [new TextUIPart { Text = Limit(text) }], turn.Id, DateTimeOffset.UtcNow);
                    updates.Report(new() { Message = completed });
                }
                break;
            case "conversation.item.input_audio_transcription.failed" when id is not null:
                input.Remove(id);
                break;
            case "response.created" when responseId is not null && !output.ContainsKey(responseId) && !terminalResponses.Contains(responseId):
                Interlocked.Exchange(ref responding, 1);
                var index = ++sequence;
                Audio.Start(index);
                output.Add(responseId, new(index));
                break;
            case "response.output_audio.delta" when responseId is not null && output.TryGetValue(responseId, out var audio) && !audio.Interrupted:
                if (Field(item, "delta") is not { ValueKind: JsonValueKind.String } delta || !delta.TryGetBytesFromBase64(out var pcm) || pcm.Length % 2 != 0)
                    throw new ClientFailure("OpenAI returned invalid Realtime audio.");
                Audio.Add(audio.AudioIndex, pcm);
                break;
            case "response.output_audio_transcript.delta" or "response.output_audio_transcript.done"
                when responseId is not null && output.TryGetValue(responseId, out var reply) && !reply.Interrupted:
                reply.Text = Limit(kind.EndsWith(".done", StringComparison.Ordinal) ? ReadString(item, "transcript") ?? reply.Text
                    : reply.Text + ReadString(item, "delta"));
                if (!string.IsNullOrWhiteSpace(reply.Text)) Publish(reply, true, updates);
                break;
            case "response.done" when (responseId ?? ReadString(item, "event_id")) is { } responseKey && terminalResponses.Add(responseKey):
                output.Remove(responseKey, out var done);
                var responseUsage = Field(response, "usage");
                var status = ReadString(response, "status");
                var complete = status == "completed" && done?.Interrupted != true;
                if (done is not null) { if (complete) Audio.End(done.AudioIndex); else Audio.Cancel(done.AudioIndex); }
                if (done?.RowId is not null || RealtimeUsage.Has(responseUsage))
                {
                    done ??= new Output(0);
                    if (!complete) done.Text = "";
                    Publish(done, false, updates, responseUsage);
                }
                Interlocked.Exchange(ref responding, output.Count == 0 ? 0 : 1);
                updates.Report(new(TurnComplete: true) { Notice = status == "failed" ? "The OpenAI Realtime response failed." : null });
                break;
            case "error":
                if (ReadString(Field(item, "error"), "code") == "conversation_already_has_active_response") break;
                throw new ClientFailure("OpenAI rejected a Realtime event.");
        }
    }

    private void Publish(Output reply, bool provisional, IProgress<RealtimeChatUpdate> updates, JsonElement usage = default)
    {
        var row = PortableConversations.Message(Role.assistant, reply.Text.Length == 0 ? [] : [new TextUIPart { Text = reply.Text }],
            reply.RowId ??= Guid.NewGuid().ToString(), reply.Timestamp);
        row.Metadata!["model"] = model;
        row.Metadata["provider"] = "openai";
        if (RealtimeUsage.Has(usage)) RealtimeUsage.Apply(row, usage, "openai", "response", RealtimeUsage.TextCost(usage, Pricing));
        updates.Report(new() { Message = row, Provisional = provisional });
    }

    private static string Limit(string text) => text.Length <= 32000 ? text : text[..32000];

    private async ValueTask SendAsync(JsonObject item, CancellationToken token)
    {
        await sending.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(item);
            await socket.SendAsync(json.AsMemory(), WebSocketMessageType.Text, true, token).ConfigureAwait(false);
        }
        catch (WebSocketException) { token.ThrowIfCancellationRequested(); throw Disconnected(); }
        finally { sending.Release(); }
    }

    private async ValueTask<JsonDocument?> ReadAsync(CancellationToken token)
    {
        using var frame = new MemoryStream();
        while (true)
        {
            var next = await socket.ReceiveAsync(receiveBuffer.AsMemory(), token).ConfigureAwait(false);
            if (next.MessageType == WebSocketMessageType.Close) return null;
            if (next.MessageType != WebSocketMessageType.Text || frame.Length + next.Count > FrameLimit)
                throw new ClientFailure("OpenAI returned an invalid Realtime event.");
            frame.Write(receiveBuffer, 0, next.Count);
            if (next.EndOfMessage) return JsonDocument.Parse(frame.GetBuffer().AsMemory(0, (int)frame.Length));
        }
    }

    private static ClientFailure Disconnected() => new("The OpenAI Realtime WebSocket was disconnected.");

    public ValueTask DisposeAsync()
    {
        socket.Dispose();
        Audio.Stop();
        return ValueTask.CompletedTask;
    }
}

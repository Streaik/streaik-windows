using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Client.RealtimeTranscriptionRequest;

namespace Streaik.Client;

public sealed class OmnioChat : IRealtimeChatSession
{
    private readonly WebSocket socket;
    private readonly CancellationTokenSource lifetime;
    private readonly SemaphoreSlim sending = new(1, 1);
    private readonly IReadOnlyDictionary<string, LocalTool> tools;
    private readonly LocalToolContext context;
    private readonly ToolOutputPreferences outputPreferences;
    private readonly ChatToolPolicy policy;
    private readonly int inputRate;
    private int stopping, closed;

    private sealed class Speech(string id)
    {
        public string Id { get; } = id;
        public string Text = "";
        public bool Cancelled;
    }

    private sealed record ToolResult(string Wire, JsonElement Visual);
    private sealed class Call(string row, string name, JsonElement input)
    {
        public string Row { get; } = row;
        public string Name { get; } = name;
        public JsonElement Input = input;
        public CancellationTokenSource? Pending;
        public bool Dispatched, Executed;
        public volatile ToolResult? Result;
    }

    private OmnioChat(WebSocket socket, int inputRate, int outputRate, IReadOnlyDictionary<string, LocalTool> tools,
        LocalToolContext context, ToolOutputPreferences output, ChatToolPolicy policy, CancellationToken token)
    {
        this.socket = socket; this.inputRate = inputRate; this.tools = tools; this.context = context; outputPreferences = output; this.policy = policy;
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        Audio = new(outputRate);
    }

    public OmnioAudio Audio { get; }
    public bool SupportsVideo => false;
    public Task SendJpegAsync(byte[] jpeg, CancellationToken token) => Task.CompletedTask;

    internal static async Task<OmnioChat> StartAsync(WebSocket socket, Guid id, IReadOnlyDictionary<string, LocalTool> tools,
        LocalToolContext context, ToolOutputPreferences output, ChatToolPolicy policy, CancellationToken token, CancellationToken startup)
    {
        using var first = await ReceiveAsync(socket, startup).ConfigureAwait(false);
        var frame = first?.RootElement ?? default;
        if (ReadString(frame, "type") != "interaction_ready" || !Guid.TryParseExact(ReadString(frame, "interaction_id"), "D", out var readyId) || id != readyId
            || ReadString(frame, "input_format") != "pcm_s16le" || ReadString(frame, "output_format") != "pcm_s16le" || Number(frame, "input_num_channels") != 1
            || !ValidRate(Number(frame, "input_sample_rate"), out var inputRate) || !ValidRate(Number(frame, "output_sample_rate"), out var outputRate))
            throw new ClientFailure("Soniox Omnio did not accept the session or audio format.");
        return new(socket, inputRate, outputRate, tools, context, output, policy, token);
    }

    private static int? Number(JsonElement frame, string name) => Field(frame, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var value) ? value : null;
    private static bool ValidRate(int? value, out int rate)
    {
        rate = value ?? 0;
        return rate is 8000 or 16000 or 24000 or 44100 or 48000;
    }

    public async Task<bool> SendPromptAsync(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 16_000 || Volatile.Read(ref stopping) != 0) return false;
        await SendAsync(new { type = "user_text", text }, lifetime.Token).ConfigureAwait(false);
        return true;
    }

    public void Stop()
    {
        if (Interlocked.Exchange(ref stopping, 1) == 0) Audio.Stop();
    }

    public async Task CaptureMicrophoneAsync(IPcmAudioSource source, CancellationToken token)
    {
        using var link = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        var ct = link.Token;
        await using var microphone = await source.StartAsync(inputRate, ct).ConfigureAwait(false);
        var chunk = new byte[inputRate * 2 / 25]; // 40 ms of PCM16.
        var used = 0;
        await foreach (var data in microphone.ReadAsync(ct).ConfigureAwait(false))
        {
            if (Volatile.Read(ref stopping) != 0) return;
            if ((data.Length & 1) != 0) throw new ClientFailure("The microphone returned an invalid audio frame.");
            var rest = data;
            while (!rest.IsEmpty)
            {
                var count = Math.Min(rest.Length, chunk.Length - used);
                rest[..count].CopyTo(chunk.AsMemory(used)); rest = rest[count..]; used += count;
                if (used != chunk.Length) continue;
                await WriteAsync(chunk, WebSocketMessageType.Binary, ct).ConfigureAwait(false);
                used = 0;
            }
        }
        ct.ThrowIfCancellationRequested();
        throw new ClientFailure("The microphone stopped unexpectedly.");
    }

    public async Task ReceiveTurnsAsync(IProgress<RealtimeChatUpdate> updates)
    {
        var token = lifetime.Token;
        var speech = new Dictionary<int, Speech>();
        var committed = new Dictionary<int, string>();
        var calls = new Dictionary<string, Call>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var outputIndex = -1;
        var executed = 0;
        var toolsStopped = false;
        var fatal = false;
        var lastReport = Stopwatch.GetTimestamp();
        long stopStarted = 0;
        var stopSent = false;
        using var clock = new PeriodicTimer(TimeSpan.FromMilliseconds(25));
        Task<JsonDocument?>? receive = null;
        try
        {
            receive = ReceiveAsync(socket, token);
            var tick = clock.WaitForNextTickAsync(token).AsTask();
            while (!token.IsCancellationRequested)
            {
                var next = await Task.WhenAny(receive, tick).ConfigureAwait(false);
                if (next == receive)
                {
                    using var data = await receive.ConfigureAwait(false);
                    receive = null;
                    if (data is null)
                    {
                        if (stopSent && !fatal) break;
                        throw Disconnected();
                    }
                    if (await Handle(data.RootElement).ConfigureAwait(false)) break;
                    receive = ReceiveAsync(socket, token);
                }
                if (tick.IsCompleted)
                {
                    if (!await tick.ConfigureAwait(false)) break;
                    tick = clock.WaitForNextTickAsync(token).AsTask();
                    var isStopping = Volatile.Read(ref stopping) != 0;
                    if (isStopping && stopStarted == 0)
                    {
                        stopStarted = Stopwatch.GetTimestamp();
                        foreach (var call in calls.Values) call.Pending?.Cancel();
                    }
                    var progress = Stopwatch.GetElapsedTime(lastReport) >= TimeSpan.FromMilliseconds(250);
                    if (progress) lastReport = Stopwatch.GetTimestamp();
                    var (positions, idle) = Audio.Drain(progress);
                    foreach (var position in positions)
                    {
                        await SendAsync(new { type = "position", output_index = position.Index, played_s = position.Seconds, done = position.Done }, token).ConfigureAwait(false);
                        if (!position.Done || position.Cancelled || !speech.Remove(position.Index, out var output)) continue;
                        PublishSpeech(output.Id, output.Text, false);
                        committed[position.Index] = output.Id;
                        if (committed.Count > 4096) committed.Remove(committed.Keys.First());
                    }
                    if (isStopping && idle && !stopSent)
                    {
                        stopSent = true;
                        await SendAsync(new { type = "stop" }, token).ConfigureAwait(false);
                    }
                    if (isStopping && Stopwatch.GetElapsedTime(stopStarted) > TimeSpan.FromSeconds(2)) break;
                }
            }
        }
        catch (Exception error) when (error is JsonException or WebSocketException or FormatException) { throw Disconnected(); }
        finally
        {
            lifetime.Cancel();
            if (receive is not null)
                try { using var ignored = await receive.ConfigureAwait(false); }
                catch (Exception error) when (error is JsonException or WebSocketException or OperationCanceledException or ObjectDisposedException) { }
            foreach (var output in speech.Values) PublishSpeech(output.Id, "", false);
            foreach (var (id, call) in calls)
            {
                CancelCall(call);
                PublishTool(id, call, "cancelled", call.Executed ? "The tool may have run, but Omnio did not confirm the result." : "The tool call was cancelled.");
            }
            updates.Report(new() { Caption = "" });
        }

        async ValueTask<bool> Handle(JsonElement frame)
        {
            var type = ReadString(frame, "type");
            switch (type)
            {
                case "error": fatal = true; break;
                case "interaction_ended":
                    if (fatal || Volatile.Read(ref stopping) == 0 && ReadString(frame, "reason") is not ("max_duration" or "context_limit_exceeded")) throw Disconnected();
                    return true;
                case "user_hearing":
                    updates.Report(new() { Caption = Bound((ReadString(frame, "final") ?? "") + (ReadString(frame, "nonfinal") ?? ""), 4000) });
                    break;
                case "user_input":
                    updates.Report(new() { Caption = "" });
                    if (ReadString(frame, "text") is { } text && !string.IsNullOrWhiteSpace(text))
                    {
                        var message = PortableConversations.TextMessage(Role.user, Bound(text, 32_000), timestamp: DateTimeOffset.UtcNow);
                        message.Metadata!["omnioTyped"] = Field(frame, "typed").ValueKind == JsonValueKind.True;
                        updates.Report(new() { Message = message });
                    }
                    break;
                case "user_text_rejected":
                    updates.Report(new() { Notice = "Omnio did not accept the typed message. Try a shorter message or send it again shortly." });
                    break;
                case "tool_start": case "tool_call":
                    await HandleCall(frame, type == "tool_call").ConfigureAwait(false);
                    break;
                case "tool_cancel": case "tool_result":
                    if (ReadString(frame, "call_id") is { } id && calls.TryGetValue(id, out var call))
                    {
                        CancelCall(call);
                        call.Dispatched = true;
                        if (type == "tool_cancel") { PublishTool(id, call, "cancelled", "The tool call was cancelled."); break; }
                        calls.Remove(id); seen.Add(id);
                        var result = ReadString(frame, "output") ?? "";
                        PublishTool(id, call, ReadString(frame, "status") ?? "error", result);
                    }
                    break;
            }
            if (Number(frame, "output_index") is not { } index || index < 0) return false;
            if (type == "agent_output_start" && index > outputIndex && Volatile.Read(ref stopping) == 0)
            {
                outputIndex = index;
                if (speech.Count >= 128) throw Disconnected();
                speech.Add(index, new(Guid.NewGuid().ToString("N")));
                Audio.Start(index);
            }
            if (type == "agent_output_heard")
            {
                var row = speech.Remove(index, out var heard) ? heard.Id : committed.GetValueOrDefault(index);
                if (row is not null) PublishSpeech(row, Bound(ReadString(frame, "text") ?? "", 32_000), false);
                committed.Remove(index);
            }
            else if (speech.TryGetValue(index, out var output))
                switch (type)
                {
                    case "agent_output_audio" when !output.Cancelled && ReadString(frame, "audio") is { Length: > 0 } encoded:
                        Audio.Add(index, Convert.FromBase64String(encoded)); break;
                    case "agent_output_cancel": output.Cancelled = true; Audio.Cancel(index); break;
                    case "agent_output_end": Audio.End(index); break;
                    case "agent_output_text" or "agent_output_text_end" when !output.Cancelled && Volatile.Read(ref stopping) == 0:
                        output.Text = Bound((type == "agent_output_text" ? output.Text : "") + (ReadString(frame, "text") ?? ""), 32_000);
                        PublishSpeech(output.Id, output.Text, true);
                        break;
                }
            return false;
        }

        async ValueTask HandleCall(JsonElement frame, bool run)
        {
            if (ReadString(frame, "call_id") is not { Length: > 0 and <= 256 } id || ReadString(frame, "name") is not { Length: > 0 and <= 256 } name || seen.Contains(id)) return;
            var input = Arguments(ReadString(frame, "arguments"));
            if (!calls.TryGetValue(id, out var call))
            {
                if (calls.Count >= 64 || seen.Count >= 4096) throw Disconnected();
                call = new(Guid.NewGuid().ToString("N"), name, input);
                calls.Add(id, call);
                PublishTool(id, call);
            }
            if (!run || call.Dispatched || Volatile.Read(ref stopping) != 0) return;
            call.Dispatched = true;
            if (name != call.Name || !tools.TryGetValue(name, out var tool) || toolsStopped || executed >= (policy.MaxToolCalls ?? int.MaxValue))
            {
                await SendResult(id, null, "This tool is not available for the voice session.", token).ConfigureAwait(false);
                return;
            }
            if (input.ValueKind != JsonValueKind.Object)
            {
                await SendResult(id, null, "Tool arguments must be a valid JSON object.", token).ConfigureAwait(false);
                return;
            }
            call.Input = input;
            call.Executed = true;
            executed++;
            toolsStopped = policy.StopTools.Contains(name, StringComparer.Ordinal);
            var pending = call.Pending = CancellationTokenSource.CreateLinkedTokenSource(token);
            _ = ExecuteAsync(id, call, tool, input, pending.Token);
        }

        void PublishSpeech(string row, string text, bool draft)
            => Publish(row, string.IsNullOrWhiteSpace(text) ? [] : [new TextUIPart { Text = text }], draft);

        void PublishTool(string id, Call call, string? status = null, string? output = null)
        {
            var result = status == "ok" && call.Result is { } returned && returned.Wire == output ? returned.Visual : Arguments(output, objectsOnly: false);
            Publish(call.Row, [new ToolInvocationPart { Type = "dynamic-tool", ToolName = call.Name, ToolCallId = id,
                Input = call.Input.ValueKind == JsonValueKind.Undefined ? new { } : call.Input, ProviderExecuted = call.Executed ? null : true,
                State = status is null ? "input-available" : status == "ok" ? "output-available" : "output-error",
                Output = result.ValueKind == JsonValueKind.Undefined ? output! : result,
                ErrorText = status is null or "ok" ? null : string.IsNullOrEmpty(output) ? "The tool call ended without a result." : output }], status is null);
        }

        void Publish(string row, List<UIMessagePart> parts, bool provisional)
        {
            var message = PortableConversations.Message(Role.assistant, parts, row, DateTimeOffset.UtcNow);
            message.Metadata!["model"] = RealtimeChatModels.Omnio;
            message.Metadata["provider"] = "soniox";
            updates.Report(new() { Message = message, Provisional = provisional });
        }
    }

    private static void CancelCall(Call call)
    {
        if (call.Pending is not { } pending) return;
        call.Pending = null;
        pending.Cancel(); pending.Dispose();
    }

    private async Task ExecuteAsync(string id, Call call, LocalTool tool, JsonElement input, CancellationToken token)
    {
        // Never await a tool on the socket receive loop. Audio, transcript and cancellation must keep flowing.
        await Task.Yield();
        try
        {
            string? wire = null, error;
            try
            {
                var result = await LocalPlugins.ExecuteAsync(tool, input, context, token).ConfigureAwait(false);
                error = result.Error;
                if (result.Output is { } output)
                {
                    if (Field(output, "isError").ValueKind == JsonValueKind.True || Field(output, "is_error").ValueKind == JsonValueKind.True)
                        error ??= Bound(output.GetRawText(), 8000);
                    else
                    {
                        wire = outputPreferences.Filter(LocalToolWire.WithoutResultMetadata(output), structuredText: true).GetRawText();
                        call.Result = new(wire, output);
                    }
                }
            }
            catch (Exception) when (token.IsCancellationRequested) { return; }
            catch (Exception) { error = "The client could not complete this tool call."; }
            if (!token.IsCancellationRequested && Volatile.Read(ref stopping) == 0)
                await SendResult(id, wire, error, token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is OperationCanceledException or ClientFailure or ObjectDisposedException) { }
    }

    private static JsonElement Arguments(string? json, bool objectsOnly = true)
    {
        if (json is not { Length: > 0 and <= 65_536 }) return default;
        try
        {
            using var parsed = JsonDocument.Parse(json);
            return !objectsOnly || parsed.RootElement.ValueKind == JsonValueKind.Object ? parsed.RootElement.Clone() : default;
        }
        catch (JsonException) { return default; }
    }

    private Task SendResult(string call_id, string? result, string? error, CancellationToken token)
        => error is not null || result is null || Encoding.UTF8.GetByteCount(result) > 65_536
            ? SendAsync(new { type = "tool_result", call_id, error = Bound(error ?? "The tool did not return an Omnio-sized result.", 8000) }, token)
            : SendAsync(new { type = "tool_result", call_id, result }, token);

    private static string Bound(string value, int length) => value.Length <= length ? value : value[..length];
    private static ClientFailure Disconnected() => new("The Soniox Omnio voice session disconnected.");

    private Task SendAsync(object frame, CancellationToken token)
        => WriteAsync(JsonSerializer.SerializeToUtf8Bytes(frame), WebSocketMessageType.Text, token);

    private async Task WriteAsync(ReadOnlyMemory<byte> bytes, WebSocketMessageType type, CancellationToken token)
    {
        await sending.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            if (type != WebSocketMessageType.Binary || Volatile.Read(ref stopping) == 0)
                await socket.SendAsync(bytes, type, true, lifetime.Token).ConfigureAwait(false);
        }
        catch (WebSocketException) { throw Disconnected(); }
        finally { sending.Release(); }
    }

    private static async Task<JsonDocument?> ReceiveAsync(WebSocket socket, CancellationToken token)
    {
        var buffer = new byte[16 * 1024];
        using var data = new MemoryStream();
        ValueWebSocketReceiveResult frame;
        do
        {
            frame = await socket.ReceiveAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            if (frame.MessageType == WebSocketMessageType.Close) return null;
            if (frame.MessageType != WebSocketMessageType.Text || data.Length + frame.Count > 1_000_000) throw new JsonException("Invalid Omnio message.");
            data.Write(buffer, 0, frame.Count);
        } while (!frame.EndOfMessage);
        return JsonDocument.Parse(data.GetBuffer().AsMemory(0, (int)data.Length));
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref closed, 1) != 0) return;
        lifetime.Cancel();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await sending.WaitAsync(timeout.Token).ConfigureAwait(false);
            try
            {
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", timeout.Token).ConfigureAwait(false);
            }
            finally { sending.Release(); }
        }
        catch (Exception error) when (error is WebSocketException or OperationCanceledException) { }
        finally { socket.Dispose(); lifetime.Dispose(); }
    }
}

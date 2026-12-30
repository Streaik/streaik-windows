using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Vercel.Models;
using static Streaik.Client.RealtimeTranscriptionRequest;

namespace Streaik.Client;

public static partial class RealtimeChatModels
{
    public static bool SupportsLison(this CatalogItem model) => model.Type == "audio" && model.Id == "voicelab/lison-v2-live" && model.Tags.Contains("realtime");
}

public sealed partial class StreaikApi
{
    public async Task<LisonChat> ConnectLisonAsync(CatalogItem model, JsonObject? options, CancellationToken token)
    {
        if (!model.SupportsLison()) throw new ClientFailure("Select Lison v2 Live.");
        var start = LisonChat.Start(options);
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(token);
        setup.CancelAfter(TimeSpan.FromSeconds(25));
        var socket = new ClientWebSocket();
        try
        {
            var lease = await ReadRealtimeCredentialAsync("api/realtime/token/" + model.Id, new { }, new(ApiOperation.Chat, model, "voicelab"), setup.Token).ConfigureAwait(false);
            var target = VoiceLabSocket.Target(lease, "agents/live", DateTimeOffset.UtcNow);
            await socket.ConnectAsync(target, RealtimeSocketHttp, setup.Token).ConfigureAwait(false);
            if (ReadString(await VoiceLabSocket.ReadAsync(socket, setup.Token).ConfigureAwait(false), "event") != "ready") throw LisonChat.Failed();
            await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(start).AsMemory(), WebSocketMessageType.Text, true, setup.Token).ConfigureAwait(false);
            if (ReadString(await VoiceLabSocket.ReadAsync(socket, setup.Token).ConfigureAwait(false), "event") != "session.started") throw LisonChat.Failed();
            return new(socket, token);
        }
        catch { socket.Dispose(); token.ThrowIfCancellationRequested(); throw LisonChat.Failed(); }
    }
}

public sealed class LisonChat(WebSocket socket, CancellationToken lifetime) : IRealtimeChatSession
{
    private readonly SemaphoreSlim sending = new(1, 1);
    private int microphone;
    private bool ended;
    public OmnioAudio Audio { get; } = new(24000);
    public bool SupportsVideo => false;
    public Task SendJpegAsync(byte[] jpeg, CancellationToken token) => Task.CompletedTask;
    internal static ClientFailure Failed() => new("VoiceLab live session could not continue.");
    internal static JsonObject Start(JsonObject? options)
    {
        var agent = options?["agent_id"]?.ToString();
        var version = options?["version_id"]?.ToString();
        if (string.IsNullOrWhiteSpace(agent) != string.IsNullOrWhiteSpace(version)) throw new ClientFailure("Select agent and version together.");
        var start = new JsonObject { ["type"] = "session.start", ["language"] = options?["language"]?.ToString() ?? "auto" };
        if (string.IsNullOrWhiteSpace(agent)) start["builtin_agent_id"] = "voicelab-support";
        else { start["agent_id"] = agent; start["version_id"] = version; }
        return start;
    }

    private async Task Send(ReadOnlyMemory<byte> data, WebSocketMessageType kind, CancellationToken token)
    {
        await sending.WaitAsync(token).ConfigureAwait(false);
        try { await socket.SendAsync(data, kind, true, token).ConfigureAwait(false); }
        finally { sending.Release(); }
    }

    public async Task<bool> SendPromptAsync(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || Encoding.UTF8.GetByteCount(text) > 4096) return false;
        await Send(JsonSerializer.SerializeToUtf8Bytes(new { type = "text", text }), WebSocketMessageType.Text, lifetime).ConfigureAwait(false);
        return true;
    }

    public async Task CaptureMicrophoneAsync(IPcmAudioSource source, CancellationToken token)
    {
        var generation = Interlocked.Increment(ref microphone);
        await using var capture = await source.StartAsync(16000, token).ConfigureAwait(false);
        using var registration = token.Register(capture.Stop);
        var frame = new byte[1280];
        int count = 0;
        try
        {
            await foreach (var input in capture.ReadAsync(token).ConfigureAwait(false))
            {
                var remaining = input;
                while (!remaining.IsEmpty)
                {
                    int n = Math.Min(remaining.Length, frame.Length - count);
                    remaining[..n].CopyTo(frame.AsMemory(count)); count += n; remaining = remaining[n..];
                    if (count < frame.Length) continue;
                    await Send(frame, WebSocketMessageType.Binary, lifetime).ConfigureAwait(false);
                    count = 0;
                }
            }
        }
        finally { if (!lifetime.IsCancellationRequested) _ = PauseAsync(generation); }
    }

    private async Task PauseAsync(int generation)
    {
        try
        {
            await Task.Delay(1000, lifetime).ConfigureAwait(false);
            if (generation == Volatile.Read(ref microphone) && !ended)
                await Send("{\"type\":\"input_audio.end\"}"u8.ToArray(), WebSocketMessageType.Text, lifetime).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or InvalidOperationException) { }
    }

    public async Task ReceiveTurnsAsync(IProgress<RealtimeChatUpdate> updates)
    {
        int index = 0, firstQueued = 0;
        var rows = new Dictionary<Role, (string Id, string Text)>();
        Audio.Start(index);
        while (!lifetime.IsCancellationRequested)
        {
            // Cancelling a ClientWebSocket read aborts both directions. Send session.end before cancelling that read.
            using var read = new CancellationTokenSource();
            var next = VoiceLabSocket.ReadAsync(socket, read.Token, bytes => Audio.Add(index, bytes));
            JsonElement packet;
            try { packet = await next.WaitAsync(lifetime).ConfigureAwait(false); }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                await EndAsync().ConfigureAwait(false);
                read.Cancel();
                await ((Task)next).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                return;
            }
            switch (ReadString(packet, "event"))
            {
                case "transcript" when ReadString(packet, "text") is { } text:
                    var role = ReadString(packet, "role") == "user" ? Role.user : Role.assistant;
                    if (!rows.TryGetValue(role, out var row)) row = (Guid.NewGuid().ToString("N"), "");
                    row.Text += text; rows[role] = row;
                    var message = PortableConversations.Message(role, [new TextUIPart { Text = row.Text }], row.Id, DateTimeOffset.UtcNow);
                    message.Metadata!["providerMetadata"] = JsonSerializer.SerializeToElement(new { voicelab = packet });
                    updates.Report(new() { Message = message });
                    break;
                case "interrupted":
                    for (var i = firstQueued; i <= index; i++) Audio.Drop(i);
                    Audio.Drain(false); rows.Clear(); Audio.Start(++index); firstQueued = index; break;
                case "turn.done":
                    Audio.End(index);
                    foreach (var position in Audio.Drain(true).Updates)
                        if (position.Done) firstQueued = Math.Max(firstQueued, position.Index + 1);
                    rows.Clear(); Audio.Start(++index); break;
                case "session.ended": ended = true; return;
                case "error": throw Failed();
            }
        }
    }

    private async Task EndAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        try
        {
            if (!ended && socket.State == WebSocketState.Open)
                await Send("{\"type\":\"session.end\"}"u8.ToArray(), WebSocketMessageType.Text, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or InvalidOperationException) { }
        finally { ended = true; }
    }

    public async ValueTask DisposeAsync()
    {
        try { await EndAsync().ConfigureAwait(false); }
        finally { socket.Dispose(); Audio.Stop(); }
    }
}

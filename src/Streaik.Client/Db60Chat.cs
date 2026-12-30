using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;

namespace Streaik.Client;

public static partial class RealtimeChatModels
{
    public static bool SupportsDb60(this CatalogItem model) => model.Type == "audio" && model.Tags.Contains("realtime")
        && model.Id.StartsWith("db60/agents/", StringComparison.Ordinal) && model.Id.Length == "db60/agents/".Length + 36
        && Guid.TryParseExact(model.Id.AsSpan("db60/agents/".Length), "D", out var id) && id != Guid.Empty;
}

public sealed partial class StreaikApi
{
    public async Task<Db60Chat> ConnectDb60Async(CatalogItem model, CancellationToken token)
    {
        if (!model.SupportsDb60()) throw new ClientFailure("Choose a 60dB agent.");
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(token);
        setup.CancelAfter(TimeSpan.FromSeconds(25));
        var socket = new ClientWebSocket();
        var connected = false;
        try
        {
            var lease = await ReadRealtimeCredentialAsync("api/realtime/token/" + model.Id, new { },
                new(ApiOperation.Chat, model, "db60"), setup.Token).ConfigureAwait(false);
            var (url, expiry) = Db60Chat.Credential(lease, DateTimeOffset.UtcNow);
            await socket.ConnectAsync(url, RealtimeSocketHttp, setup.Token).ConfigureAwait(false);
            if (DateTimeOffset.UtcNow >= expiry) throw Db60Chat.Failed();
            var session = new Db60Chat(socket, token);
            await session.StartAsync(setup.Token).ConfigureAwait(false);
            connected = true;
            return session;
        }
        catch (Exception error) when (error is JsonException or WebSocketException or HttpRequestException or OperationCanceledException)
        { token.ThrowIfCancellationRequested(); throw Db60Chat.Failed(); }
        finally { if (!connected) socket.Dispose(); }
    }
}

public sealed class Db60Chat(WebSocket socket, CancellationToken lifetime) : IRealtimeChatSession
{
    private const int FrameSize = 320, DeviceRate = 16000;
    private readonly Channel<byte[]> outgoing = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(5) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly SemaphoreSlim sending = new(1);
    private readonly byte[] packet = new byte[4096];
    private volatile bool connected;
    private int started, disposed;

    public OmnioAudio Audio { get; } = new(DeviceRate);
    public bool SupportsVideo => false;
    public bool SupportsText => false;
    public Task<bool> SendPromptAsync(string text) => Task.FromResult(false);
    public Task SendJpegAsync(byte[] jpeg, CancellationToken token) => Task.CompletedTask;
    internal static ClientFailure Failed() => new("The 60dB voice call could not connect or was interrupted.");

    internal static (Uri Url, DateTimeOffset Expiry) Credential(JsonElement lease, DateTimeOffset now)
    {
        const string prefix = "wss://api.60db.ai/ws/agents/stream/";
        if (lease.ValueKind != JsonValueKind.Object || !lease.TryGetProperty("url", out var url) || url.ValueKind != JsonValueKind.String
            || url.GetString() is not { } address || !address.StartsWith(prefix, StringComparison.Ordinal) || address.Length != prefix.Length + 36
            || !Guid.TryParseExact(address.AsSpan(prefix.Length), "D", out var call) || call == Guid.Empty
            || !lease.TryGetProperty("token", out var value) || value.ValueKind != JsonValueKind.String
            || value.GetString() is not { Length: > 0 and <= 2048 } token || token.StartsWith("sk_", StringComparison.OrdinalIgnoreCase)
            || token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.' or '~' or '='))
            || !lease.TryGetProperty("expiresAt", out var expiry) || expiry.ValueKind != JsonValueKind.Number || !expiry.TryGetInt64(out var unix)
            || unix <= now.ToUnixTimeSeconds() || unix > now.ToUnixTimeSeconds() + 55) throw Failed();
        return (new Uri(address + "?token=" + token), DateTimeOffset.FromUnixTimeSeconds(unix));
    }

    internal async Task StartAsync(CancellationToken token)
    {
        if (Interlocked.Exchange(ref started, 1) != 0) throw Failed();
        await SendAsync("{\"event\":\"start\",\"format\":\"pcm16\"}"u8.ToArray(), WebSocketMessageType.Text, token).ConfigureAwait(false);
        if (await ReadAsync(token).ConfigureAwait(false) != "started") throw Failed();
        Audio.Start(0);
        connected = true;
    }

    public async Task CaptureMicrophoneAsync(IPcmAudioSource source, CancellationToken token)
    {
        if (!connected) throw Failed();
        await using var capture = await source.StartAsync(DeviceRate, token).ConfigureAwait(false);
        using var stop = token.Register(capture.Stop);
        var frame = new byte[FrameSize];
        int? first = null;
        var count = 0;
        try
        {
            await foreach (var block in capture.ReadAsync(token).WithCancellation(token).ConfigureAwait(false))
            {
                if (!connected || token.IsCancellationRequested) return;
                if (block.Length % 2 != 0) throw Failed();
                for (var i = 0; i < block.Length; i += 2)
                {
                    int sample = BinaryPrimitives.ReadInt16LittleEndian(block.Span[i..]);
                    if (first is not int previous) { first = sample; continue; }
                    first = null;
                    BinaryPrimitives.WriteInt16LittleEndian(frame.AsSpan(count), (short)((previous + sample) / 2));
                    count += 2;
                    if (count < FrameSize) continue;
                    outgoing.Writer.TryWrite(frame);
                    frame = new byte[FrameSize];
                    count = 0;
                }
            }
        }
        finally { while (outgoing.Reader.TryRead(out _)) { } }
    }

    // Keep sending silence when the existing microphone toggle stops capture.
    private async Task PumpAsync(CancellationToken token)
    {
        var silence = new byte[FrameSize];
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false) && connected)
            await SendAsync(outgoing.Reader.TryRead(out var frame) ? frame : silence, WebSocketMessageType.Binary, token).ConfigureAwait(false);
    }

    public async Task ReceiveTurnsAsync(IProgress<RealtimeChatUpdate> updates)
    {
        if (!connected) throw Failed();
        // Cancelling a pending ClientWebSocket read aborts the socket. Send stop first.
        using var run = new CancellationTokenSource();
        var ending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = lifetime.Register(() => ending.TrySetResult());
        var pump = PumpAsync(run.Token);
        var read = ListenAsync(run.Token);
        try
        {
            var completed = await Task.WhenAny(read, pump, ending.Task).ConfigureAwait(false);
            if (completed == ending.Task)
            {
                connected = false;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                if (socket.State == WebSocketState.Open)
                    await SendAsync("{\"event\":\"stop\"}"u8.ToArray(), WebSocketMessageType.Text, timeout.Token).ConfigureAwait(false);
                lifetime.ThrowIfCancellationRequested();
            }
            await completed.ConfigureAwait(false);
        }
        catch (Exception error) when (error is WebSocketException or JsonException or InvalidOperationException)
        { lifetime.ThrowIfCancellationRequested(); throw Failed(); }
        finally
        {
            connected = false;
            await run.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(read, pump).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            Audio.Clear(0);
        }
    }

    private async Task ListenAsync(CancellationToken token)
    {
        while (connected)
        {
            switch (await ReadAsync(token).ConfigureAwait(false))
            {
                case "clear": Audio.Clear(0); break;
                case "transfer":
                    await SendAsync("{\"event\":\"transfer_result\",\"outcome\":\"failed\"}"u8.ToArray(), WebSocketMessageType.Text, token).ConfigureAwait(false);
                    break;
                case "dtmf": case "audio": break;
                case "hangup": case "ended": return;
                default: throw Failed();
            }
        }
    }

    private async Task<string> ReadAsync(CancellationToken token)
    {
        var count = 0;
        ValueWebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(packet.AsMemory(count), token).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
                return socket.CloseStatus == WebSocketCloseStatus.NormalClosure ? "ended" : throw Failed();
            count += result.Count;
            if (count >= packet.Length) throw Failed();
        } while (!result.EndOfMessage);
        if (result.MessageType == WebSocketMessageType.Text)
        {
            using var json = JsonDocument.Parse(packet.AsMemory(0, count));
            return json.RootElement.TryGetProperty("event", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString()! : throw Failed();
        }
        if (!connected || count != FrameSize) throw Failed();
        var audio = new byte[FrameSize * 2];
        for (var i = 0; i < count; i += 2)
        {
            packet.AsSpan(i, 2).CopyTo(audio.AsSpan(i * 2));
            packet.AsSpan(i, 2).CopyTo(audio.AsSpan(i * 2 + 2));
        }
        Audio.AddLatest(0, audio, DeviceRate * 2 * 3);
        return "audio";
    }

    private async Task SendAsync(byte[] data, WebSocketMessageType type, CancellationToken token)
    {
        await sending.WaitAsync(token).ConfigureAwait(false);
        try { await socket.SendAsync(data.AsMemory(), type, true, token).ConfigureAwait(false); }
        finally { sending.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        var stop = connected;
        connected = false;
        Audio.Clear(0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try
        {
            if (socket.State == WebSocketState.Open && stop)
                await SendAsync("{\"event\":\"stop\"}"u8.ToArray(), WebSocketMessageType.Text, timeout.Token).ConfigureAwait(false);
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", timeout.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is WebSocketException or OperationCanceledException) { }
        finally { socket.Dispose(); }
    }
}

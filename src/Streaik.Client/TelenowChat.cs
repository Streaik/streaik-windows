using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Text.Json;
using Streaik.Vercel.Models;

namespace Streaik.Client;

public static partial class RealtimeChatModels
{
    public static bool SupportsTelenow(this CatalogItem model) => model.Type == "audio" && model.Tags.Contains("realtime")
        && model.Id.StartsWith("telenow/agents/", StringComparison.Ordinal)
        && model.Id.Length == "telenow/agents/".Length + 36 && Guid.TryParseExact(model.Id.AsSpan("telenow/agents/".Length), "D", out var id)
        && id != Guid.Empty;
}

public sealed partial class StreaikApi
{
    public async Task<TelenowChat> ConnectTelenowAsync(CatalogItem model, CancellationToken token)
    {
        if (!model.SupportsTelenow()) throw new ClientFailure("Choose a Telenow agent model.");
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
        startup.CancelAfter(TimeSpan.FromSeconds(25));
        var socket = new ClientWebSocket();
        var connected = false;
        try
        {
            var lease = await ReadRealtimeCredentialAsync("api/realtime/token/" + model.Id,
                new { }, new(ApiOperation.Chat, model, "telenow"), startup.Token).ConfigureAwait(false);
            var (url, sessionId, joinBy) = TelenowChat.ReadCredential(lease, DateTimeOffset.UtcNow);
            using var joining = CancellationTokenSource.CreateLinkedTokenSource(startup.Token);
            var remaining = joinBy - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) throw TelenowChat.Disconnected();
            if (remaining < TimeSpan.FromSeconds(25)) joining.CancelAfter(remaining);
            await socket.ConnectAsync(url, RealtimeSocketHttp, joining.Token).ConfigureAwait(false);
            if (DateTimeOffset.UtcNow >= joinBy) throw TelenowChat.Disconnected();
            var session = new TelenowChat(socket, model, token);
            await session.StartAsync(sessionId, joining.Token).ConfigureAwait(false);
            if (DateTimeOffset.UtcNow >= joinBy) throw TelenowChat.Disconnected();
            connected = true;
            return session;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw TelenowChat.Disconnected(); }
        catch (Exception error) when (error is JsonException or WebSocketException or HttpRequestException)
        { token.ThrowIfCancellationRequested(); throw TelenowChat.Disconnected(); }
        finally { if (!connected) socket.Dispose(); }
    }
}

public sealed class TelenowChat : IRealtimeChatSession
{
    private const string Endpoint = "wss://api.telenow.ai/ws/web-agent";
    private const int WireRate = 8000, FrameSamples = WireRate / 50, AudioRate = 16000, MaxMessage = 2 * 1024 * 1024;
    private readonly WebSocket socket;
    private readonly CatalogItem model;
    private readonly CancellationToken lifetime;
    private readonly SemaphoreSlim sending = new(1);
    private volatile bool connected;
    private bool started;
    private int closed;

    internal TelenowChat(WebSocket socket, CatalogItem model, CancellationToken lifetime)
    {
        this.socket = socket;
        this.model = model;
        this.lifetime = lifetime;
        Audio.Start(0);
    }

    public OmnioAudio Audio { get; } = new(AudioRate);
    public bool SupportsVideo => false;
    public bool SupportsText => false;
    public Task<bool> SendPromptAsync(string text) => Task.FromResult(false);
    public Task SendJpegAsync(byte[] jpeg, CancellationToken token) => Task.CompletedTask;

    internal static ClientFailure Disconnected() => new("The Telenow voice session could not connect or was interrupted. Start a new call to try again.");

    internal static (Uri Url, string SessionId, DateTimeOffset JoinBy) ReadCredential(JsonElement lease, DateTimeOffset now)
    {
        if (Text(lease, "url") != Endpoint || Text(lease, "token") is not { Length: > 0 and <= 256 } sessionId ||
            sessionId.Any(c => c is < '!' or > '~') || sessionId.StartsWith("vai_live_", StringComparison.OrdinalIgnoreCase) ||
            Property(lease, "expiresAt") is not { ValueKind: JsonValueKind.Number } expiry || !expiry.TryGetInt64(out var unix) ||
            unix <= now.ToUnixTimeSeconds() || unix > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
            throw new ClientFailure("The gateway returned an invalid or expired Telenow voice credential.");
        return (new Uri(Endpoint), sessionId, DateTimeOffset.FromUnixTimeSeconds(unix));
    }

    internal async Task StartAsync(string sessionId, CancellationToken token)
    {
        if (started) throw Disconnected();
        started = true;
        await SendAsync(new { @event = "start", sessionId }, token).ConfigureAwait(false);
        while (!connected)
        {
            using var message = await ReceiveAsync(token).ConfigureAwait(false) ?? throw Disconnected();
            var frame = message.RootElement;
            switch (Text(frame, "event"))
            {
                case "connected": token.ThrowIfCancellationRequested(); connected = true; break;
                case "ping": await PongAsync(frame, token).ConfigureAwait(false); break;
                case "session_end" or "error": throw Disconnected();
            }
        }
    }

    public async Task CaptureMicrophoneAsync(IPcmAudioSource source, CancellationToken token)
    {
        if (!connected) throw Disconnected();
        await using var capture = await source.StartAsync(AudioRate, token).ConfigureAwait(false);
        using var stop = token.Register(capture.Stop);
        var bytes = new byte[FrameSamples];
        var count = 0;
        int? first = null;
        await foreach (var frame in capture.ReadAsync(token).WithCancellation(token).ConfigureAwait(false))
        {
            if (frame.Length % 2 != 0 || frame.Length > 128_000) throw Disconnected();
            for (var offset = 0; offset < frame.Length; offset += 2)
            {
                var sample = BinaryPrimitives.ReadInt16LittleEndian(frame.Span[offset..]);
                if (first is not int previous) { first = sample; continue; }
                first = null;
                bytes[count++] = EncodeMuLaw((previous + sample) / 2);
                if (count < bytes.Length) continue;
                if (!connected || token.IsCancellationRequested) return;
                await SendAsync(new { @event = "media", data = Convert.ToBase64String(bytes) }, lifetime).ConfigureAwait(false);
                count = 0;
            }
        }
    }

    public async Task ReceiveTurnsAsync(IProgress<RealtimeChatUpdate> updates)
    {
        if (!connected) throw Disconnected();
        try
        {
            while (true)
            {
                using var message = await ReceiveAsync(lifetime).ConfigureAwait(false) ?? throw Disconnected();
                var frame = message.RootElement;
                switch (Text(frame, "event"))
                {
                    case "ping": await PongAsync(frame, lifetime).ConfigureAwait(false); break;
                    case "media":
                        if (Text(frame, "format") != "mulaw" || Property(frame, "sampleRate") is not { ValueKind: JsonValueKind.Number } rate ||
                            !rate.TryGetInt32(out var hz) || hz != WireRate || Text(frame, "data") is not { } audio) throw Disconnected();
                        Audio.AddLatest(0, DecodeMuLaw(Convert.FromBase64String(audio)), AudioRate * 2 * 3);
                        break;
                    case "clear": Audio.Clear(0); break;
                    case "transcript": Publish(frame, updates); break;
                    case "session_end": return;
                    case "error": throw Disconnected();
                }
            }
        }
        catch (Exception error) when (error is WebSocketException or JsonException or FormatException)
        { lifetime.ThrowIfCancellationRequested(); throw Disconnected(); }
        finally { connected = false; Audio.Clear(0); }
    }

    private void Publish(JsonElement frame, IProgress<RealtimeChatUpdate> updates)
    {
        var role = Text(frame, "role");
        if (role is not ("user" or "assistant") || Text(frame, "text")?.Trim() is not { } text) return;
        text = text[..Math.Min(text.Length, 32_000)];
        var final = Property(frame, "isFinal").ValueKind;
        if (final == JsonValueKind.False) { updates.Report(new() { Caption = text }); return; }
        if (final != JsonValueKind.True) return;
        var row = text.Length == 0 ? null : PortableConversations.Message(role == "user" ? Role.user : Role.assistant,
            [new TextUIPart { Text = text }], timestamp: DateTimeOffset.UtcNow);
        if (row?.Role == Role.assistant) { row.Metadata!["model"] = model.Id; row.Metadata["provider"] = "telenow"; }
        updates.Report(new() { Caption = "", Message = row });
    }

    private Task PongAsync(JsonElement frame, CancellationToken token) => Property(frame, "t") is { ValueKind: JsonValueKind.Number } t
        ? SendAsync(new { @event = "pong", t }, token) : Task.CompletedTask;

    private static JsonElement Property(JsonElement frame, string key) => frame.ValueKind == JsonValueKind.Object && frame.TryGetProperty(key, out var value) ? value : default;
    private static string? Text(JsonElement frame, string key) => Property(frame, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private async Task SendAsync(object frame, CancellationToken token)
    {
        await sending.WaitAsync(token).ConfigureAwait(false);
        try { await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(frame).AsMemory(), WebSocketMessageType.Text, true, token).ConfigureAwait(false); }
        catch (WebSocketException) { token.ThrowIfCancellationRequested(); throw Disconnected(); }
        finally { sending.Release(); }
    }

    private async Task<JsonDocument?> ReceiveAsync(CancellationToken token)
    {
        var buffer = new byte[8192];
        using var data = new MemoryStream();
        ValueWebSocketReceiveResult frame;
        do
        {
            frame = await socket.ReceiveAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            if (frame.MessageType == WebSocketMessageType.Close) return null;
            if (frame.MessageType != WebSocketMessageType.Text || data.Length + frame.Count > MaxMessage) throw Disconnected();
            data.Write(buffer, 0, frame.Count);
        } while (!frame.EndOfMessage);
        return JsonDocument.Parse(data.GetBuffer().AsMemory(0, (int)data.Length));
    }

    internal static byte EncodeMuLaw(int sample)
    {
        var magnitude = Math.Min(Math.Abs(sample), 32635) + 132;
        var segment = 7;
        for (var mask = 0x4000; segment > 0 && (magnitude & mask) == 0; mask >>= 1) segment--;
        return (byte)(~((sample < 0 ? 0x80 : 0) | (segment << 4) | ((magnitude >> (segment + 3)) & 15)));
    }

    internal static byte[] DecodeMuLaw(ReadOnlySpan<byte> audio)
    {
        var pcm = new byte[audio.Length * 4];
        for (var i = 0; i < audio.Length; i++)
        {
            var code = audio[i] ^ 0xff;
            var magnitude = ((((code & 15) << 3) + 132) << ((code >> 4) & 7)) - 132;
            var sample = (short)((code & 0x80) != 0 ? -magnitude : magnitude);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 4), sample);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 4 + 2), sample);
        }
        return pcm;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref closed, 1) != 0) return;
        Audio.Clear(0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try
        {
            await sending.WaitAsync(timeout.Token).ConfigureAwait(false);
            try
            {
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", timeout.Token).ConfigureAwait(false);
            }
            finally { sending.Release(); }
        }
        catch (Exception error) when (error is WebSocketException or OperationCanceledException) { }
        finally { socket.Dispose(); }
    }
}

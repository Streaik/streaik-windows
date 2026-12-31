using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Vercel.Models;
using static Streaik.Client.RealtimeTranscriptionRequest;

namespace Streaik.Client;

public static partial class RealtimeChatModels
{
    public static bool SupportsOrbitali(this CatalogItem model) => model.Type == "audio" && model.Tags.Contains("realtime")
        && model.Id.StartsWith("orbitali/agents/", StringComparison.Ordinal) && model.Id.Length == "orbitali/agents/".Length + 36
        && Guid.TryParseExact(model.Id.AsSpan("orbitali/agents/".Length), "D", out var id) && id != Guid.Empty;
}

public sealed partial class StreaikApi
{
    public async Task<OrbitaliChat> ConnectOrbitaliAsync(CatalogItem model, JsonObject? options, CancellationToken token)
    {
        if (!model.SupportsOrbitali()) throw new ClientFailure("Choose an Orbitali agent.");
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(token);
        setup.CancelAfter(TimeSpan.FromSeconds(25));
        var socket = new ClientWebSocket();
        var ready = false;
        try
        {
            var lease = await ReadRealtimeCredentialAsync("api/realtime/token/" + model.Id,
                new { sessionConfig = new { providerOptions = new { orbitali = options ?? new JsonObject() } } },
                new(ApiOperation.Chat, model, "orbitali"), setup.Token).ConfigureAwait(false);
            var (url, expiry) = OrbitaliChat.ReadCredential(lease, DateTimeOffset.UtcNow);
            using var join = CancellationTokenSource.CreateLinkedTokenSource(setup.Token);
            var remaining = expiry - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) throw OrbitaliChat.Failed();
            join.CancelAfter(remaining);
            await socket.ConnectAsync(url, RealtimeSocketHttp, join.Token).ConfigureAwait(false);
            var session = new OrbitaliChat(socket, model, token);
            await session.StartAsync(setup.Token).ConfigureAwait(false);
            ready = true;
            return session;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw OrbitaliChat.Failed(); }
        catch (Exception ex) when (ex is WebSocketException or JsonException or HttpRequestException)
        { token.ThrowIfCancellationRequested(); throw OrbitaliChat.Failed(); }
        finally { if (!ready) socket.Dispose(); }
    }
}

public sealed class OrbitaliChat : IRealtimeChatSession
{
    private readonly WebSocket socket;
    private readonly CatalogItem model;
    private readonly CancellationToken lifetime;
    private readonly byte[] buffer = new byte[16384];
    private readonly SemaphoreSlim sending = new(1);
    private Task<JsonDocument?>? pending;
    private volatile bool started;
    private int closed;
    public OmnioAudio Audio { get; } = new(24000);
    public bool SupportsVideo => false;
    public bool SupportsText => false;
    public Task<bool> SendPromptAsync(string text) => Task.FromResult(false);
    public Task SendJpegAsync(byte[] jpeg, CancellationToken token) => Task.CompletedTask;

    internal OrbitaliChat(WebSocket socket, CatalogItem model, CancellationToken lifetime)
    {
        this.socket = socket;
        this.model = model;
        this.lifetime = lifetime;
        Audio.Start(0);
    }

    internal static ClientFailure Failed() => new("Orbitali voice connection failed.");
    internal static (Uri Url, DateTimeOffset Expiry) ReadCredential(JsonElement lease, DateTimeOffset now)
    {
        if (!Uri.TryCreate(ReadString(lease, "url"), UriKind.Absolute, out var url) || url.Scheme != "wss" || !url.IsDefaultPort ||
            !url.IdnHost.EndsWith(".orbitali.ai", StringComparison.OrdinalIgnoreCase) || url.UserInfo != "" || url.Fragment != "" ||
            ReadString(lease, "token") is not { Length: > 0 } token || token.StartsWith("orb_live_", StringComparison.Ordinal) ||
            System.Web.HttpUtility.ParseQueryString(url.Query)["token"] != token ||
            Field(lease, "expiresAt") is not { ValueKind: JsonValueKind.Number } expiry || !expiry.TryGetInt64(out var unix) ||
            unix <= now.ToUnixTimeSeconds() || unix > now.ToUnixTimeSeconds() + 65) throw Failed();
        return (url, DateTimeOffset.FromUnixTimeSeconds(unix));
    }

    internal async Task StartAsync(CancellationToken token)
    {
        if (started) throw Failed();
        using var first = await RealtimeTranscriptionSession.ReadPacketAsync(socket, buffer, token).ConfigureAwait(false);
        if (first == null || ReadString(first.RootElement, "type") != "session.started") throw Failed();
        started = true;
    }

    public async Task CaptureMicrophoneAsync(IPcmAudioSource source, CancellationToken token)
    {
        if (!started) throw Failed();
        await using var capture = await source.StartAsync(16000, token).ConfigureAwait(false);
        using var stop = token.Register(capture.Stop);
        await foreach (var frame in capture.ReadAsync(token).WithCancellation(token).ConfigureAwait(false))
        {
            if (frame.Length % 2 != 0 || frame.Length > 128000) throw Failed();
            await sending.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (!started || token.IsCancellationRequested) return;
                var bytes = JsonSerializer.SerializeToUtf8Bytes(new { type = "input_audio", audio = Convert.ToBase64String(frame.Span) });
                await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, lifetime).ConfigureAwait(false);
            }
            finally { sending.Release(); }
        }
    }

    public async Task ReceiveTurnsAsync(IProgress<RealtimeChatUpdate> updates)
    {
        if (!started) throw Failed();
        try
        {
            while (true)
            {
                // Cancelling a ClientWebSocket receive aborts the socket, preventing the native stop frame.
                pending = RealtimeTranscriptionSession.ReadPacketAsync(socket, buffer, CancellationToken.None).AsTask();
                using var message = await pending.WaitAsync(lifetime).ConfigureAwait(false);
                pending = null;
                if (message == null) return;
                var frame = message.RootElement;
                switch (ReadString(frame, "type"))
                {
                    case "output_audio":
                        if (ReadString(frame, "encoding") != "pcm16" || Field(frame, "sampleRate").ToString() != "24000" ||
                            ReadString(frame, "audio") is not { } audio) throw Failed();
                        Audio.Add(0, Convert.FromBase64String(audio));
                        break;
                    case "clear": Audio.Clear(0); break;
                    case "transcript":
                        var role = ReadString(frame, "role");
                        if (role is not ("user" or "assistant") || ReadString(frame, "text") is not { Length: > 0 } text) break;
                        var row = PortableConversations.Message(role == "user" ? Role.user : Role.assistant,
                            [new TextUIPart { Text = text }], timestamp: DateTimeOffset.UtcNow);
                        if (row.Role == Role.assistant) { row.Metadata!["model"] = model.Id; row.Metadata["provider"] = "orbitali"; }
                        updates.Report(new() { Message = row });
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or FormatException or JsonException)
        { lifetime.ThrowIfCancellationRequested(); throw Failed(); }
        finally { started = false; Audio.Clear(0); }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref closed, 1) != 0) return;
        started = false;
        Audio.Clear(0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try
        {
            await sending.WaitAsync(timeout.Token).ConfigureAwait(false);
            if (socket.State == WebSocketState.Open)
                await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { type = "stop" }).AsMemory(), WebSocketMessageType.Text, true, timeout.Token).ConfigureAwait(false);
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException) { }
        finally
        {
            socket.Dispose();
            if (pending is { } read)
                _ = read.ContinueWith(task =>
                {
                    if (task.IsCompletedSuccessfully) task.Result?.Dispose();
                    else _ = task.Exception;
                }, TaskScheduler.Default);
        }
    }
}

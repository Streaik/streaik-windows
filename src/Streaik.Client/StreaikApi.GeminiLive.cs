using System.Diagnostics;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Client.RealtimeTranscriptionRequest;

namespace Streaik.Client;

public static partial class RealtimeChatModels
{
    public const string Robotics = "google/gemini-robotics-er-2-streaming-preview";
    public const string Live = "google/gemini-live-1";
    public const string Duplex = "google/gemini-live-duplex-1";
    public const string Omnio = "soniox/omnio-v1";
    public static bool SupportsOmnio(this CatalogItem model) => model.Id == Omnio && model.Type == "audio" && model.Tags.Contains("realtime");
    public static bool SupportsChat(this CatalogItem model) => IsRobotics(model) || model.SupportsGeminiLiveInteraction() || model.SupportsOmnio() || model.SupportsFishRealtime() || model.SupportsOpenAIRealtime() || model.SupportsAgentVoice() || model.SupportsOrbitali() || model.SupportsTelenow() || model.SupportsDb60() || model.SupportsPhonic() || model.SupportsSuisseSpeech() || model.SupportsLison() || model.SupportsAmphion();
    public static bool SupportsGeminiLiveInteraction(this CatalogItem model) => model.Id is Live or Duplex && model.Type == "audio" && model.Tags.Contains("realtime");
    public static bool SupportsFishRealtime(this CatalogItem model) => model.Id == "fishaudio/realtime-1-mini" && model.Type == "audio" && model.Tags.Contains("realtime");
    public static bool SupportsCamera(this CatalogItem model) => (IsRobotics(model) || model.SupportsGeminiLiveInteraction()) && model.Tags.Contains("video");
    internal static bool IsRobotics(CatalogItem model) => model.Id == Robotics && model.Type == "language" && model.Tags.Contains("realtime");
}

public sealed partial class StreaikApi
{
    public async Task<GeminiLiveChat> ConnectRealtimeChatAsync(CatalogItem model, CancellationToken cancellationToken)
    {
        if (!RealtimeChatModels.IsRobotics(model)) throw new ClientFailure("Choose a supported Gemini Live chat model.");
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        startup.CancelAfter(TimeSpan.FromSeconds(25));
        var socket = new ClientWebSocket();
        var connected = false;
        try
        {
            var setup = new { model = "models/" + model.Id["google/".Length..], generationConfig = new { responseModalities = new[] { "TEXT" } }, inputAudioTranscription = new { } };
            var payload = new { sessionConfig = new { providerOptions = new { google = new { uses = 1, bidiGenerateContentSetup = setup } } } };
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(root, "api/realtime/token/" + model.Id)) { Content = JsonContent.Create(payload) };
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.CacheControl = new() { NoStore = true };
            using var response = await SendAsync(request, new(ApiOperation.Chat, model, "google"), startup.Token).ConfigureAwait(false);
            await using var body = await response.Content.ReadAsStreamAsync(startup.Token).ConfigureAwait(false);
            var bytes = new byte[32 * 1024 + 1];
            var length = await body.ReadAtLeastAsync(bytes, bytes.Length, false, startup.Token).ConfigureAwait(false);
            if (length == bytes.Length) throw new ClientFailure("The gateway returned an oversized realtime credential.");
            using var document = JsonDocument.Parse(bytes.AsMemory(0, length));
            await socket.ConnectAsync(GeminiLiveChat.ReadTarget(document.RootElement, DateTimeOffset.UtcNow), RealtimeSocketHttp, startup.Token).ConfigureAwait(false);
            var session = new GeminiLiveChat(socket, cancellationToken, model.SupportsCamera()) { Pricing = model.Pricing };
            await session.StartAsync(new { setup }, startup.Token).ConfigureAwait(false);
            connected = true;
            return session;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw new ClientFailure("The Gemini Live connection timed out."); }
        catch (Exception error) when (error is WebSocketException or JsonException)
        { throw new ClientFailure("Could not connect to Gemini Live."); }
        finally { if (!connected) socket.Dispose(); }
    }
}

public sealed record RealtimeChatUpdate(string? Text = null, string? Input = null, bool TurnComplete = false)
{
    public Streaik.Vercel.Models.UIMessage? Message { get; init; }
    public bool Provisional { get; init; }
    public string? Caption { get; init; }
    public string? Notice { get; init; }
}

public interface IRealtimeChatSession : IAsyncDisposable
{
    bool SupportsVideo { get; }
    bool SupportsText => true;
    Task<bool> SendPromptAsync(string text);
    Task CaptureMicrophoneAsync(IPcmAudioSource source, CancellationToken token);
    Task SendJpegAsync(byte[] jpeg, CancellationToken token);
    Task ReceiveTurnsAsync(IProgress<RealtimeChatUpdate> updates);
}

public sealed class GeminiLiveChat : IRealtimeChatSession
{
    private const string Endpoint = "wss://generativelanguage.googleapis.com/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContentConstrained";
    private readonly WebSocket socket;
    private readonly CancellationToken lifetime;
    private readonly bool video;
    private readonly SemaphoreSlim sending = new(1, 1);
    internal JsonElement? Pricing { get; init; }
    private long lastFrame;
    private int waiting;

    internal GeminiLiveChat(WebSocket socket, CancellationToken lifetime, bool video) => (this.socket, this.lifetime, this.video) = (socket, lifetime, video);

    public bool SupportsVideo => video;

    internal static Uri ReadTarget(JsonElement payload, DateTimeOffset now)
    {
        if (ReadString(payload, "url") != Endpoint || Field(payload, "expiresAt") is not { ValueKind: JsonValueKind.Number } expiry
            || !expiry.TryGetInt64(out var seconds) || seconds <= now.ToUnixTimeSeconds()
            || ReadString(payload, "token") is not { Length: > 12 and <= 4096 } token || !token.StartsWith("auth_tokens/", StringComparison.Ordinal)
            || token[12..].Any(c => !char.IsAsciiLetterOrDigit(c) && !"._~+=-".Contains(c)))
            throw new ClientFailure("The gateway did not return a valid Gemini Live credential.");
        return new($"{Endpoint}?access_token={Uri.EscapeDataString(token)}");
    }

    internal async Task StartAsync(object setup, CancellationToken token)
    {
        await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(setup).AsMemory(), WebSocketMessageType.Text, true, token).ConfigureAwait(false);
        using var message = await ReceiveAsync(token).ConfigureAwait(false);
        if (message is null || Field(message.RootElement, "setupComplete").ValueKind != JsonValueKind.Object)
            throw new ClientFailure("Gemini Live did not accept the session setup.");
    }

    public async Task<bool> SendPromptAsync(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 16_000 || Interlocked.CompareExchange(ref waiting, 1, 0) != 0) return false;
        try
        {
            await SendAsync(new { clientContent = new { turns = new[] { new { role = "user", parts = new[] { new { text } } } }, turnComplete = true } }, lifetime).ConfigureAwait(false);
            return true;
        }
        catch { Volatile.Write(ref waiting, 0); throw; }
    }

    public Task SendPcmAsync(ReadOnlyMemory<byte> pcm, CancellationToken token) => pcm.Length is > 0 and <= 32000
        ? SendAsync(new { realtimeInput = new { audio = new { mimeType = "audio/pcm;rate=16000", data = Convert.ToBase64String(pcm.Span) } } }, token)
        : Task.CompletedTask;

    public Task EndAudioAsync() => SendAsync(new { realtimeInput = new { audioStreamEnd = true } }, lifetime);

    public async Task CaptureMicrophoneAsync(IPcmAudioSource source, CancellationToken token)
    {
        // AudioGraph can emit sub-10ms quanta. Batch to 40ms so WebSocket writes keep up with the device.
        var chunk = new byte[1280];
        var count = 0;
        var sent = false;
        try
        {
            await using var microphone = await source.StartAsync(16_000, token).ConfigureAwait(false);
            await foreach (var frame in microphone.ReadAsync(token).ConfigureAwait(false))
            {
                if ((frame.Length & 1) != 0) throw new ClientFailure("The microphone returned an invalid audio frame.");
                var rest = frame;
                while (!rest.IsEmpty)
                {
                    var take = Math.Min(rest.Length, chunk.Length - count);
                    rest[..take].CopyTo(chunk.AsMemory(count));
                    count += take;
                    rest = rest[take..];
                    if (count != chunk.Length) continue;
                    await SendPcmAsync(chunk, token).ConfigureAwait(false);
                    sent = true;
                    count = 0;
                }
            }
            token.ThrowIfCancellationRequested();
            throw new ClientFailure("The microphone stopped unexpectedly.");
        }
        finally
        {
            if (sent && !lifetime.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                try { await EndAudioAsync().ConfigureAwait(false); }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
                catch (ClientFailure) when (token.IsCancellationRequested) { }
            }
        }
    }

    public async Task SendJpegAsync(byte[] jpeg, CancellationToken token)
    {
        if (!video || jpeg.Length is 0 or > 180_000 || token.IsCancellationRequested || !sending.Wait(0)) return;
        try
        {
            var now = Stopwatch.GetTimestamp();
            if (lastFrame != 0 && Stopwatch.GetElapsedTime(lastFrame, now) < TimeSpan.FromSeconds(1)) return;
            await WriteAsync(new { realtimeInput = new { video = new { mimeType = "image/jpeg", data = Convert.ToBase64String(jpeg) } } }).ConfigureAwait(false);
            lastFrame = now;
        }
        finally { sending.Release(); }
    }

    private async Task SendAsync(object value, CancellationToken token)
    {
        await sending.WaitAsync(token).ConfigureAwait(false);
        try { token.ThrowIfCancellationRequested(); await WriteAsync(value).ConfigureAwait(false); }
        finally { sending.Release(); }
    }

    private async Task WriteAsync(object value)
    {
        try { await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(value).AsMemory(), WebSocketMessageType.Text, true, lifetime).ConfigureAwait(false); }
        catch (WebSocketException) { throw new ClientFailure("The Gemini Live session disconnected."); }
    }

    public async Task ReceiveTurnsAsync(IProgress<RealtimeChatUpdate> updates)
    {
        JsonElement usage = default, unassignedUsage = default;
        var betweenTurns = false;
        UIMessage? unassigned = null;
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                using var frame = await ReceiveAsync(lifetime).ConfigureAwait(false);
                if (frame is null || Field(frame.RootElement, "goAway").ValueKind != JsonValueKind.Undefined) break;
                if (Field(frame.RootElement, "error").ValueKind != JsonValueKind.Undefined) throw new ClientFailure("Gemini Live rejected a session event.");
                var content = Field(frame.RootElement, "serverContent");
                if (ReadString(Field(content, "inputTranscription"), "text") is { Length: > 0 } input) updates.Report(new(Input: input));
                var interrupted = Field(content, "interrupted").ValueKind == JsonValueKind.True;
                var completed = Field(content, "turnComplete").ValueKind == JsonValueKind.True;
                if (interrupted || Field(content, "generationComplete").ValueKind == JsonValueKind.True ||
                    new[] { "inputTranscription", "outputTranscription", "modelTurn" }.Any(name => Field(content, name).ValueKind == JsonValueKind.Object))
                {
                    betweenTurns = false;
                    unassigned = null;
                    unassignedUsage = default;
                }
                var sample = Field(frame.RootElement, "usageMetadata");
                if (betweenTurns && !completed && RealtimeUsage.Has(sample))
                {
                    // This frame has no turn ID or completion marker. Preserve it without billing another turn.
                    var row = PortableConversations.Message(Role.assistant, [], unassigned?.Id, DateTimeOffset.UtcNow);
                    if (unassigned is not null) row.Metadata!["timestamp"] = unassigned.Metadata!["timestamp"];
                    unassigned = row;
                    unassignedUsage = RealtimeUsage.Merge(unassignedUsage, sample);
                    row.Metadata!["providerMetadata"] = JsonSerializer.SerializeToElement(RealtimeUsage.ProviderMetadata("google", unassignedUsage, "turn", final: false));
                    updates.Report(new() { Message = unassigned });
                }
                else usage = RealtimeUsage.Merge(usage, sample);
                var parts = Field(Field(content, "modelTurn"), "parts");
                if (!interrupted && ReadString(Field(content, "outputTranscription"), "text") is { Length: > 0 } output)
                    updates.Report(new(Text: output));
                else if (!interrupted && parts.ValueKind == JsonValueKind.Array)
                    foreach (var part in parts.EnumerateArray())
                        if (Field(part, "thought").ValueKind != JsonValueKind.True && ReadString(part, "text") is { Length: > 0 } delta)
                            updates.Report(new(Text: delta));
                if (interrupted || completed)
                {
                    Volatile.Write(ref waiting, 0);
                    // Interrupted output is followed by turnComplete. Keep the same billing boundary.
                    if (!completed)
                    {
                        updates.Report(new(TurnComplete: true));
                        continue;
                    }
                    UIMessage? billing = null;
                    if (RealtimeUsage.Has(usage))
                    {
                        billing = PortableConversations.Message(Role.assistant, [], timestamp: DateTimeOffset.UtcNow);
                        RealtimeUsage.Apply(billing, usage, "google-live", "turn", RealtimeUsage.TextCost(usage, Pricing, google: true));
                    }
                    updates.Report(new(TurnComplete: true) { Message = billing });
                    usage = default;
                    betweenTurns = true;
                }
            }
        }
        catch (Exception error) when (error is JsonException or WebSocketException)
        { throw new ClientFailure("The Gemini Live session disconnected."); }
        finally
        {
            if (RealtimeUsage.Has(usage))
            {
                var row = PortableConversations.Message(Role.assistant, [], timestamp: DateTimeOffset.UtcNow);
                row.Metadata!["providerMetadata"] = JsonSerializer.SerializeToElement(RealtimeUsage.ProviderMetadata("google", usage, "turn", final: false));
                updates.Report(new() { Message = row });
            }
        }
    }

    private async Task<JsonDocument?> ReceiveAsync(CancellationToken token)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        ValueWebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            if (message.Length + result.Count > 512_000) throw new JsonException("Oversized Live message.");
            message.Write(buffer, 0, result.Count);
        } while (!result.EndOfMessage);
        return JsonDocument.Parse(message.GetBuffer().AsMemory(0, (int)message.Length));
    }

    public async ValueTask DisposeAsync()
    {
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
        finally { socket.Dispose(); }
    }
}

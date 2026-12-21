using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Streaik.Client.RealtimeTranscriptionRequest;

namespace Streaik.Client;

internal static class AddisRealtime
{
    internal const string VoiceSocket = "wss://api.addisassistant.com/api/v1/realtime/voice";
    internal const string ScribeSocket = "wss://api.addisassistant.com/api/v1/scribe/stream";
    internal static readonly Regex VoiceModel = new(@"\Aaddisai/tts/(am|om|ti|sw|ha|sid|wal)\z", RegexOptions.CultureInvariant);
    internal static readonly Regex ScribeModel = new(@"\Aaddisai/stt/(am|om|ti|sw|ha|sid|wal|en|fr)\z", RegexOptions.CultureInvariant);

    internal static string RequestId(string? value)
    {
        value ??= Guid.NewGuid().ToString("N");
        return Regex.IsMatch(value, @"\A[A-Za-z0-9_-]{1,128}\z", RegexOptions.CultureInvariant)
            ? value : throw new ClientFailure("Invalid AddisAI request ID.");
    }

    internal static RealtimeSocketTarget Target(JsonElement payload, string url, DateTimeOffset now)
    {
        var expiry = Field(payload, "expiresAt");
        if (ReadString(payload, "url") != url || ReadString(payload, "token") is not { Length: > 0 and <= 4096 } secret
            || secret.Any(c => c is < '!' or > '~') || expiry.ValueKind != JsonValueKind.Number || !expiry.TryGetInt64(out var expires)
            || expires <= now.ToUnixTimeSeconds() || expires > now.ToUnixTimeSeconds() + 65)
            throw new ClientFailure("The gateway returned an invalid or expired AddisAI ticket.");
        return new(new(url), []) { InputToken = secret };
    }

    internal static JsonObject Authenticate(string? token) => new() { ["type"] = "session.authenticate",
        ["token"] = token ?? throw new ClientFailure("Missing AddisAI ticket.") };

    internal static TranscriptSegment[] Segments(JsonElement json) => json.ValueKind == JsonValueKind.Array
        ? json.EnumerateArray().Where(s => ReadString(s, "text") is not null && Field(s, "start").ValueKind == JsonValueKind.Number
            && Field(s, "end").ValueKind == JsonValueKind.Number).Select(s => new TranscriptSegment(ReadString(s, "text")!,
            Field(s, "start").GetDouble(), Field(s, "end").GetDouble(), Field(s, "speaker").ValueKind == JsonValueKind.Number ? Field(s, "speaker").GetRawText() : null)).ToArray() : [];

    internal static Transcript ScribeResult(JsonElement data, string language, string requestId)
    {
        var usage = Field(data, "usage");
        if (ReadString(data, "text") is not { } text || Field(usage, "settled").ValueKind != JsonValueKind.True)
            throw new ClientFailure($"Addis Scribe did not confirm completion. Recover with request ID {requestId}.");
        var seconds = Field(data, "seconds");
        return new(text, Segments(Field(data, "segments")), seconds.ValueKind == JsonValueKind.Number ? seconds.GetDouble() : null,
            ReadString(data, "language") ?? language)
        {
            Words = Field(data, "words") is { ValueKind: JsonValueKind.Array } words ? words.Clone() : null,
            ProviderMetadata = JsonSerializer.SerializeToElement(new { addisai = new { request_id = requestId, response = data, usage } })
        };
    }
}

internal sealed partial class RealtimeSpeechRequest
{
    private readonly string? _addisId;
    private readonly JsonObject? _addisOptions;

    private async Task<SpeechAudio> RunAddisAsync(WebSocket socket, Action<SpeechChunk>? preview, string? ticket,
        Func<string, string, CancellationToken, Task<SpeechAudio>>? recover, CancellationToken token)
    {
        var id = _addisId!;
        using var audio = new MemoryStream();
        using var message = new MemoryStream();
        var buffer = new byte[16384];
        var submitted = false;
        ValueTask Send(JsonObject json, CancellationToken ct) => socket.SendAsync((ReadOnlyMemory<byte>)JsonSerializer.SerializeToUtf8Bytes(json),
            WebSocketMessageType.Text, true, ct);
        try
        {
            await Send(AddisRealtime.Authenticate(ticket), token).ConfigureAwait(false);
            while (true)
            {
                var part = await socket.ReceiveAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                if (part.MessageType != WebSocketMessageType.Text || message.Length + part.Count > FrameLimit)
                    throw new ClientFailure($"Addis Voices 2 did not confirm speech. Recover with request ID {id}.");
                message.Write(buffer, 0, part.Count);
                if (!part.EndOfMessage) continue;
                message.Position = 0;
                using var packet = await JsonDocument.ParseAsync(message, cancellationToken: token).ConfigureAwait(false);
                message.SetLength(0);
                var root = packet.RootElement;
                var type = ReadString(root, "type");
                if (type == "session.created" && !submitted && ReadString(root, "audio_format") == "mp3")
                {
                    submitted = true;
                    await Send(new() { ["type"] = "speech.create", ["text"] = _text, ["request_id"] = id }, token).ConfigureAwait(false);
                }
                else if (type == "error") throw new ClientFailure($"Addis Voices 2 rejected the request. Request ID: {id}.");
                else if (submitted && ReadString(root, "request_id") == id)
                {
                    if (type == "audio.delta")
                    {
                        if (ReadString(root, "format") != "mp3" || Field(root, "audio") is not { ValueKind: JsonValueKind.String } encoded
                            || !encoded.TryGetBytesFromBase64(out var bytes) || bytes.Length == 0 || audio.Length + bytes.Length > 16 * 1024 * 1024)
                            throw new ClientFailure("Addis Voices 2 returned invalid MP3 audio.");
                        audio.Write(bytes);
                        preview?.Invoke(new(bytes, "audio/mpeg", null));
                    }
                    if (type == "speech.completed")
                    {
                        var data = Field(root, "data");
                        if (audio.Length == 0 && Field(root, "idempotent_replay").ValueKind == JsonValueKind.True && recover is not null
                            && ReadString(data, "id") is { } clip)
                            return await recover(clip, id, token).ConfigureAwait(false);
                        if (audio.Length == 0 || data.ValueKind != JsonValueKind.Object)
                            throw new ClientFailure($"Addis Voices 2 did not deliver audio. Recover the saved clip with request ID {id}.");
                        return new(audio.ToArray(), "audio/mpeg", "mp3", DateTimeOffset.UtcNow, [])
                        {
                            SpeechResponse = JsonSerializer.SerializeToElement(new { providerMetadata = new { addisai = new { client_request_id = id, response = root } } })
                        };
                    }
                    if (type == "speech.cancelled") throw new ClientFailure($"Addis Voices 2 cancelled delivery. Request ID: {id}.");
                }
            }
        }
        catch (Exception error) when (submitted && error is WebSocketException or IOException or JsonException)
        {
            throw new ClientFailure($"Addis Voices 2 playback was interrupted. Recover with request ID {id}.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested && submitted && socket.State == WebSocketState.Open)
        {
            using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
            try { await Send(new() { ["type"] = "speech.cancel" }, cancel.Token).ConfigureAwait(false); }
            catch (Exception error) when (error is OperationCanceledException or WebSocketException or InvalidOperationException) { }
            throw;
        }
    }
}

using System.Buffers;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using MessagePack;
using static Streaik.Client.RealtimeTranscriptionRequest;

namespace Streaik.Client;

internal static class FishAudioWire
{
    private static readonly MessagePackSerializerOptions Options = MessagePackSerializerOptions.Standard.WithSecurity(MessagePackSecurity.UntrustedData);

    internal static RealtimeSocketTarget Target(JsonElement payload, string path, string model, DateTimeOffset now)
    {
        var expected = $"wss://api.fish.audio/{path}?model={model}";
        var token = ReadString(payload, "token");
        if (ReadString(payload, "url") != expected || token is not { Length: > 8 } || !token.StartsWith("ek-fish-", StringComparison.Ordinal)
            || !IsProtocolToken(token) || Field(payload, "expiresAt") is not { ValueKind: JsonValueKind.Number } expires
            || !expires.TryGetInt64(out var seconds) || seconds <= now.ToUnixTimeSeconds())
            throw new ClientFailure("The gateway returned an invalid or expired Fish Audio credential.");
        return new(new(expected), ["bearer", token]);
    }

    internal static ValueTask SendAsync(WebSocket socket, JsonObject message, CancellationToken token)
    {
        try
        {
            if (message["request"] is JsonObject request && request["references"] is not null)
            {
                var buffer = new ArrayBufferWriter<byte>();
                var writer = new MessagePackWriter(buffer);
                Write(ref writer, JsonSerializer.SerializeToElement(message));
                writer.Flush();
                return socket.SendAsync(buffer.WrittenMemory, WebSocketMessageType.Binary, true, token);
            }
            return socket.SendAsync(MessagePackSerializer.ConvertFromJson(message.ToJsonString(), Options).AsMemory(), WebSocketMessageType.Binary, true, token);
        }
        catch (MessagePackSerializationException) { throw new ClientFailure("Could not encode the Fish Audio configuration."); }
        catch (FormatException) { throw new ClientFailure("Fish Audio reference audio must be base64."); }
    }

    internal static ValueTask SendPcmAsync(WebSocket socket, ReadOnlyMemory<byte> pcm, CancellationToken token)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        writer.WriteMapHeader(2);
        writer.Write("type"); writer.Write("audio");
        writer.Write("data"); writer.Write(pcm.Span);
        writer.Flush();
        return socket.SendAsync(buffer.WrittenMemory, WebSocketMessageType.Binary, true, token);
    }

    internal static JsonDocument Decode(ReadOnlyMemory<byte> bytes)
    {
        try { return JsonDocument.Parse(MessagePackSerializer.ConvertToJson(bytes, Options)); }
        catch (MessagePackSerializationException) { throw new ClientFailure("Fish Audio returned an unreadable binary message."); }
    }

    private static void Write(ref MessagePackWriter writer, JsonElement value, bool referenceAudio = false)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteMapHeader(value.EnumerateObject().Count());
                foreach (var field in value.EnumerateObject())
                {
                    writer.Write(field.Name);
                    if (referenceAudio && field.Name == "audio") writer.Write(field.Value.GetBytesFromBase64());
                    else Write(ref writer, field.Value, referenceAudio || field.Name == "references");
                }
                break;
            case JsonValueKind.Array:
                writer.WriteArrayHeader(value.GetArrayLength());
                foreach (var item in value.EnumerateArray()) Write(ref writer, item, referenceAudio);
                break;
            case JsonValueKind.String: writer.Write(value.GetString()); break;
            case JsonValueKind.True: writer.Write(true); break;
            case JsonValueKind.False: writer.Write(false); break;
            case JsonValueKind.Number:
                if (value.TryGetInt64(out var number)) writer.Write(number);
                else writer.Write(value.GetDouble());
                break;
            default: writer.WriteNil(); break;
        }
    }
}

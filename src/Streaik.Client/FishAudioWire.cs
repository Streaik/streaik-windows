using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using MessagePack;
using static Streaik.Client.RealtimeTranscriptionRequest;

namespace Streaik.Client;

internal static class FishAudioWire
{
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
                var writer = new MessagePackWriter();
                try
                {
                    Write(ref writer, JsonSerializer.SerializeToElement(message));
                    return socket.SendAsync(writer.ToArray().AsMemory(), WebSocketMessageType.Binary, true, token);
                }
                finally
                {
                    writer.Dispose();
                }
            }

            return socket.SendAsync(
                MessagePackSerializer.ConvertFromJson(message.ToJsonString()).AsMemory(),
                WebSocketMessageType.Binary, true, token);
        }
        catch (MessagePackSerializationException)
        {
            throw new ClientFailure("Could not encode the Fish Audio configuration.");
        }
        catch (JsonException)
        {
            throw new ClientFailure("Could not encode the Fish Audio configuration.");
        }
        catch (FormatException)
        {
            throw new ClientFailure("Fish Audio reference audio must be base64.");
        }
    }

    internal static ValueTask SendPcmAsync(WebSocket socket, ReadOnlyMemory<byte> pcm, CancellationToken token)
    {
        using var writer = new MessagePackWriter();

        writer.WriteMapHeader(2);
        writer.WriteString("type");
        writer.WriteString("audio");
        writer.WriteString("data");
        writer.WriteBinary(pcm.Span);

        return socket.SendAsync(writer.ToArray().AsMemory(), WebSocketMessageType.Binary, true, token);
    }

    internal static JsonDocument Decode(ReadOnlyMemory<byte> bytes)
    {
        try
        {
            return JsonDocument.Parse(
                MessagePackSerializer.ConvertToJson(bytes.Span));
        }
        catch (MessagePackSerializationException)
        {
            throw new ClientFailure("Fish Audio returned an unreadable binary message.");
        }
        catch (JsonException)
        {
            throw new ClientFailure("Fish Audio returned an unreadable binary message.");
        }
    }

    private static void Write(ref MessagePackWriter writer, JsonElement value, bool referenceAudio = false)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteMapHeader(value.EnumerateObject().Count());

                foreach (var field in value.EnumerateObject())
                {
                    writer.WriteString(field.Name);

                    if (referenceAudio && field.Name == "audio")
                        writer.WriteBinary(field.Value.GetBytesFromBase64());
                    else
                        Write(ref writer, field.Value, referenceAudio || field.Name == "references");
                }

                break;

            case JsonValueKind.Array:
                writer.WriteArrayHeader(value.GetArrayLength());

                foreach (var item in value.EnumerateArray())
                    Write(ref writer, item, referenceAudio);

                break;

            case JsonValueKind.String:
                writer.WriteString(value.GetString());
                break;

            case JsonValueKind.True:
                writer.WriteBoolean(true);
                break;

            case JsonValueKind.False:
                writer.WriteBoolean(false);
                break;

            case JsonValueKind.Number:
                if (value.TryGetInt64(out var number))
                    writer.WriteInt64(number);
                else
                    writer.WriteDouble(value.GetDouble());

                break;

            default:
                writer.WriteNil();
                break;
        }
    }
}

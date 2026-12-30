using System.Net.WebSockets;
using System.Text.Json;
using static Streaik.Client.RealtimeTranscriptionRequest;

namespace Streaik.Client;

internal static class VoiceLabSocket
{
    internal static Uri Target(JsonElement lease, string service, DateTimeOffset now)
    {
        var url = "wss://api.voicelab.uz/v1/" + service;
        if (ReadString(lease, "url") != url || ReadString(lease, "token") is not { Length: > 0 and <= 8192 } token
            || token.StartsWith("vlk_", StringComparison.Ordinal) || token.Any(c => c is < '!' or > '~')
            || Field(lease, "expiresAt") is not { ValueKind: JsonValueKind.Number } expiry || !expiry.TryGetInt64(out var seconds)
            || seconds <= now.ToUnixTimeSeconds()) throw new ClientFailure("Invalid or expired VoiceLab ticket.");
        return new(url + "?ticket=" + Uri.EscapeDataString(token));
    }

    internal static async Task<JsonElement> ReadAsync(WebSocket socket, CancellationToken token, Action<byte[]>? audio = null)
    {
        var buffer = new byte[8192];
        using var frame = new MemoryStream();
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            if (part.MessageType == WebSocketMessageType.Close || frame.Length + part.Count > 4_000_000) throw new ClientFailure("Unexpected end of voice session.");
            frame.Write(buffer, 0, part.Count);
            if (!part.EndOfMessage) continue;
            if (part.MessageType == WebSocketMessageType.Text) return JsonSerializer.Deserialize<JsonElement>(frame.GetBuffer().AsSpan(0, (int)frame.Length));
            if (audio == null || frame.Length == 0 || frame.Length % 2 != 0) throw new ClientFailure("Invalid voice audio.");
            audio(frame.ToArray());
            frame.SetLength(0);
        }
    }
}

using System.Text.Json;
using static Streaik.Client.RealtimeTranscriptionRequest;

namespace Streaik.Client;

internal static class VoiceMakerWire
{
    private const string Base = "wss://api.myvoicemaker.ai/dev/v1/";

    internal static RealtimeSocketTarget Target(JsonElement lease, string module, string query, DateTimeOffset now)
    {
        var url = Base + module + "/stream";
        var issued = now.ToUnixTimeSeconds();
        if (ReadString(lease, "url") != url || ReadString(lease, "token") is not { Length: > 5 and <= 4096 } token
            || !token.StartsWith("vmst_", StringComparison.Ordinal) || token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.'))
            || Field(lease, "expiresAt") is not { ValueKind: JsonValueKind.Number } expiry || !expiry.TryGetInt64(out var end)
            || end <= issued || end > issued + 305)
            throw new ClientFailure("The gateway returned an invalid or expired VoiceMaker credential.");
        return new(new(url + "?" + query), ["vmk.v1", $"vmk.key.{token}"]);
    }
}

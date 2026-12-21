using System.Text.Json;
using static Streaik.Client.RealtimeTranscriptionRequest;

namespace Streaik.Client;

public sealed partial class StreaikApi
{
    internal async Task<RealtimeSocketTarget> OpenAIRealtimeTargetAsync(CatalogItem model, object credential, ApiAccess access, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var native = RealtimeChatModels.OpenAIRealtimeIdentity(model.Id)?.Model ?? throw new ClientFailure("Choose an OpenAI Realtime model.");
        if (openAIRealtimeKey is not null) return OpenAIRealtimeSocket.FromKey(native, openAIRealtimeKey());
        var lease = await ReadRealtimeCredentialAsync("v1/realtime/client_secrets", credential, access, token).ConfigureAwait(false);
        return OpenAIRealtimeSocket.FromLease(native, lease, DateTimeOffset.UtcNow);
    }
}

internal static class OpenAIRealtimeSocket
{
    internal static RealtimeSocketTarget FromKey(string model, string? key) => key is not null && IsProtocolToken(key)
        ? Target(model, key) : throw new ClientFailure("Add an OpenAI API key in Settings to use Realtime.");

    internal static RealtimeSocketTarget FromLease(string model, JsonElement lease, DateTimeOffset now)
    {
        if (ReadString(lease, "value") is not { Length: > 3 } secret || !secret.StartsWith("ek_", StringComparison.Ordinal) || !IsProtocolToken(secret)
            || Field(lease, "expires_at") is not { ValueKind: JsonValueKind.Number } expires || !expires.TryGetInt64(out var end)
            || end <= now.ToUnixTimeSeconds()) throw new ClientFailure("The gateway did not return a valid OpenAI Realtime credential.");
        return Target(model, secret);
    }

    private static RealtimeSocketTarget Target(string model, string credential) => new(
        new("wss://api.openai.com/v1/realtime?model=" + Uri.EscapeDataString(model)), []) { Bearer = credential };
}

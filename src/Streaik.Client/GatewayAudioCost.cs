using System.Text.Json;

namespace Streaik.Client;

internal static class GatewayAudioCost
{
    public static decimal? Read(JsonElement providerMetadata) => providerMetadata.ValueKind == JsonValueKind.Object
        && providerMetadata.TryGetProperty("gateway", out var gateway) && gateway.ValueKind == JsonValueKind.Object
        && gateway.TryGetProperty("cost", out var value) && value.ValueKind == JsonValueKind.Number
        && value.TryGetDecimal(out var cost) && cost >= 0 ? cost : null;
}

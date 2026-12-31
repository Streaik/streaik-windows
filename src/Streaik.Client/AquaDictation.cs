using System.Text.Json;
using static Streaik.Client.RealtimeTranscriptionRequest;

namespace Streaik.Client;

internal sealed class AquaDictation
{
    private JsonElement started;
    private readonly List<JsonElement> boundaries = [];
    private Transcript? result;
    internal Transcript Result => result ?? throw new ClientFailure("Aqua Voice did not finish dictation.");

    internal void Start(JsonElement packet)
    {
        if (ReadString(packet, "type") != "dictation.started") throw Failure(packet);
        started = packet.Clone();
    }

    internal bool Receive(JsonElement packet, IProgress<RealtimeTranscriptionUpdate>? preview)
    {
        switch (ReadString(packet, "type"))
        {
            case "dictation.error": throw Failure(packet);
            case "dictation.speech_started": case "dictation.speech_ended": boundaries.Add(packet.Clone()); break;
            case "dictation.partial": preview?.Report(new(new("", []), ReadString(packet, "text") ?? "")); break;
            case "dictation.done":
                var elapsed = Field(packet, "audio_duration_ms");
                var ms = elapsed.ValueKind == JsonValueKind.Number && elapsed.TryGetInt64(out var value) && value >= 0 ? value : (long?)null;
                var cost = ms is null ? (decimal?)null : ms == 0 ? 0m : Math.Max(10m, ms.Value / 1000m) * 0.49m / 3600m;
                result = new(ReadString(packet, "text") ?? throw Failure(packet), [], ms / 1000d, ReadString(packet, "language"))
                {
                    Usage = ms.HasValue ? JsonSerializer.SerializeToElement(new { audio_duration_ms = ms }) : null,
                    ProviderMetadata = JsonSerializer.SerializeToElement(new { aquavoice = new { started, boundaries, done = packet },
                        gateway = cost.HasValue ? new { cost } : null })
                };
                preview?.Report(new(result, ""));
                return true;
        }
        return false;
    }

    private static ClientFailure Failure(JsonElement packet)
    {
        var error = Field(packet, "error");
        var code = error.ValueKind == JsonValueKind.Object ? ReadString(error, "code") : null;
        return new(code is { Length: > 0 and < 80 } && code.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')
            ? $"Aqua Voice dictation failed: {code}." : "Aqua Voice dictation failed.");
    }
}

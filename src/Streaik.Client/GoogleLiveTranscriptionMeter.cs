using System.Text.Json;
using static Streaik.Client.RealtimeTranscriptionRequest;

namespace Streaik.Client;

internal sealed class GoogleLiveTranscriptionMeter(decimal? inputRate, decimal? outputRate)
{
    internal const string Model = "google/gemini-transcribe-live-1";
    private JsonElement usage;
    private bool pending, complete = true, drained;
    private int turns;
    private decimal cost;
    private readonly List<JsonElement> measurements = [];

    internal static GoogleLiveTranscriptionMeter? Create(CatalogItem model)
        => model.Id == Model && model.Pricing is { } pricing
            ? new(RealtimeUsage.Rate(Field(pricing, "input")), RealtimeUsage.Rate(Field(pricing, "output")))
            : RealtimeTranscriptionModels.IsGoogleLive(model.Id) ? new(null, null) : null;

    internal JsonElement Observe(JsonElement frame, JsonElement content, bool ending)
    {
        if (Field(content, "inputTranscription").ValueKind == JsonValueKind.Object || Field(content, "interimInputTranscription").ValueKind == JsonValueKind.Object)
            pending = true;
        if (Field(frame, "usageMetadata") is { ValueKind: JsonValueKind.Object } sample)
        {
            pending = true;
            usage = RealtimeUsage.Merge(usage, sample);
        }
        if (Field(content, "turnComplete").ValueKind != JsonValueKind.True) return default;

        var measured = usage;
        if (RealtimeUsage.Has(measured)) measurements.Add(measured);
        if (inputRate is not { } inRate || outputRate is not { } outRate ||
            Count(usage, "promptTokenCount") is not { } input || Count(usage, "responseTokenCount") is not { } output
            || Count(usage, "totalTokenCount") != (long)input + output
            || !AbsentOrZero(usage, "cachedContentTokenCount") || !AbsentOrZero(usage, "toolUsePromptTokenCount") || !AbsentOrZero(usage, "thoughtsTokenCount")
            || !Matches(Field(usage, "promptTokensDetails"), "AUDIO", input) || !Matches(Field(usage, "responseTokensDetails"), "TEXT", output)) complete = false;
        else
        {
            try { cost += input * inRate + output * outRate; turns++; }
            catch (OverflowException) { complete = false; }
        }
        usage = default;
        pending = false;
        drained |= ending;
        return measured;
    }

    // The last turn before audioStreamEnd cannot account for remaining audio or silence.
    internal decimal? Finish() => drained && complete && !pending && turns > 0 ? cost : null;

    internal JsonElement? Metadata()
    {
        if (measurements.Count == 0 && !RealtimeUsage.Has(usage)) return null;
        var details = new Dictionary<string, object> { ["turns"] = measurements, ["usage"] = RealtimeUsage.Sum(measurements, "google-live") };
        if (RealtimeUsage.Has(usage)) details["pendingUsage"] = usage;
        var metadata = new Dictionary<string, object> { ["google"] = details };
        if (Finish() is { } cost) metadata["gateway"] = new { cost };
        return JsonSerializer.SerializeToElement(metadata);
    }

    private static bool Matches(JsonElement details, string modality, int total)
    {
        if (details.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return true;
        if (details.ValueKind != JsonValueKind.Array) return false;
        long sum = 0;
        foreach (var item in details.EnumerateArray())
        {
            if (Count(item, "tokenCount") is not { } count || count > 0 && ReadString(item, "modality") != modality) return false;
            sum += count;
        }
        return sum == total;
    }

    private static int? Count(JsonElement source, string name) => Field(source, name) is { ValueKind: JsonValueKind.Number } number
        && number.TryGetInt32(out var count) && count >= 0 ? count : null;

    private static bool AbsentOrZero(JsonElement source, string name) => Field(source, name).ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
        || Count(source, name) == 0;

}

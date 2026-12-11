using System.Globalization;
using System.Text.Json;
using static Streaik.Client.RealtimeTranscriptionRequest;

namespace Streaik.Client;

internal sealed class GoogleLiveTranscriptionMeter(decimal inputRate, decimal outputRate)
{
    internal const string Model = "google/gemini-transcribe-live-1";
    private JsonElement usage;
    private bool pending, complete = true, drained;
    private int turns;
    private decimal cost;

    internal static GoogleLiveTranscriptionMeter? Create(CatalogItem model)
        => model.Id == Model && model.Pricing is { } pricing && Rate(Field(pricing, "input")) is { } input && Rate(Field(pricing, "output")) is { } output
            ? new(input, output) : null;

    internal void Observe(JsonElement frame, JsonElement content, bool ending)
    {
        if (Field(content, "inputTranscription").ValueKind == JsonValueKind.Object || Field(content, "interimInputTranscription").ValueKind == JsonValueKind.Object)
            pending = true;
        if (Field(frame, "usageMetadata") is { ValueKind: JsonValueKind.Object } sample)
        {
            pending = true;
            usage = sample.Clone();
        }
        if (Field(content, "turnComplete").ValueKind != JsonValueKind.True) return;

        if (Count(usage, "promptTokenCount") is not { } input || Count(usage, "responseTokenCount") is not { } output
            || Count(usage, "totalTokenCount") != (long)input + output
            || !AbsentOrZero(usage, "cachedContentTokenCount") || !AbsentOrZero(usage, "toolUsePromptTokenCount") || !AbsentOrZero(usage, "thoughtsTokenCount")
            || !Matches(Field(usage, "promptTokensDetails"), "AUDIO", input) || !Matches(Field(usage, "responseTokensDetails"), "TEXT", output)) complete = false;
        else
        {
            try { cost += input * inputRate + output * outputRate; turns++; }
            catch (OverflowException) { complete = false; }
        }
        usage = default;
        pending = false;
        drained |= ending;
    }

    // The last turn before audioStreamEnd cannot account for remaining audio or silence.
    internal decimal? Finish() => drained && complete && !pending && turns > 0 ? cost : null;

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

    private static decimal? Rate(JsonElement value) => (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var rate)
        || value.ValueKind == JsonValueKind.String && decimal.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out rate)) && rate >= 0
        ? rate : null;
}

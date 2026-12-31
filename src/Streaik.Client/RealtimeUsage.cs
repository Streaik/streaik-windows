using System.Globalization;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Client.PortableConversations;

namespace Streaik.Client;

internal static class RealtimeUsage
{
    internal static long? Count(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n) && n >= 0 ? n : null;
    internal static double? Seconds(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var n) && double.IsFinite(n) && n >= 0 ? n : null;
    internal static bool Has(JsonElement value) => value.ValueKind == JsonValueKind.Object && value.EnumerateObject().Any();

    internal static JsonElement Merge(JsonElement previous, JsonElement next)
    {
        if (!Has(next)) return previous;
        if (!Has(previous)) return next.Clone();
        var merged = previous.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
        foreach (var field in next.EnumerateObject()) if (field.Value.ValueKind != JsonValueKind.Null) merged[field.Name] = field.Value;
        return JsonSerializer.SerializeToElement(merged);
    }

    internal static Dictionary<string, object> Tokens(JsonElement native, string shape)
    {
        var fields = new Dictionary<string, object>();
        var (inputKey, outputKey, totalKey) = shape switch
        {
            "google-live" => ("promptTokenCount", "responseTokenCount", "totalTokenCount"),
            "google-interaction" => ("total_input_tokens", "total_output_tokens", "total_tokens"),
            _ => ("input_tokens", "output_tokens", "total_tokens")
        };
        var input = Count(Value(native, inputKey));
        var output = Count(Value(native, outputKey));
        var total = Count(Value(native, totalKey));
        if (shape == "google-live")
        {
            var tools = Count(Value(native, "toolUsePromptTokenCount")) ?? 0;
            var thoughts = Count(Value(native, "thoughtsTokenCount")) ?? 0;
            if (total is null || input.HasValue && output.HasValue && total == (decimal)input.Value + output.Value + tools + thoughts)
            {
                if (input.HasValue && tools <= long.MaxValue - input.Value) input += tools;
                if (output.HasValue && thoughts <= long.MaxValue - output.Value) output += thoughts;
            }
        }
        if (input is { } i) fields["promptTokens"] = i;
        if (output is { } o) fields["completionTokens"] = o;
        if (total is { } t) fields["totalTokens"] = t;
        var duration = Seconds(Value(native, shape switch { "fourhz" => "audio_duration_seconds", "shihab" => "audio_seconds", _ => "seconds" }));
        if (shape == "google-interaction")
        {
            var durations = new[] { "total_audio_seconds", "total_audio_video_seconds", "total_standby_seconds" }.Select(key => Seconds(Value(native, key))).ToArray();
            if (durations.Any(n => n.HasValue)) duration = durations.Sum() ?? 0;
        }
        if (duration is { } seconds && double.IsFinite(seconds)) fields["durationInSeconds"] = seconds;
        return fields;
    }

    internal static Dictionary<string, object> Sum(IEnumerable<JsonElement> samples, string shape) => samples.Select(sample => Tokens(sample, shape))
        .SelectMany(fields => fields).GroupBy(field => field.Key, StringComparer.Ordinal).ToDictionary(group => group.Key,
            group => group.Key == "durationInSeconds" ? (object)group.Sum(pair => (double)pair.Value) : group.Sum(pair => (decimal)(long)pair.Value));

    internal static Dictionary<string, object> ProviderMetadata(string provider, object native, string scope, decimal? cost = null,
        bool? final = null, IReadOnlyDictionary<int, JsonElement>? steps = null)
    {
        var details = new Dictionary<string, object> { ["usage"] = native, ["usageScope"] = scope };
        if (final is { } finished) details["usageFinal"] = finished;
        if (steps is { Count: > 0 }) details["stepUsage"] = steps;
        var metadata = new Dictionary<string, object> { [provider] = details };
        if (cost is { } price) metadata["gateway"] = new { cost = price };
        return metadata;
    }

    internal static void Apply(UIMessage row, JsonElement native, string shape, string scope, decimal? cost = null,
        bool? final = null, IReadOnlyDictionary<int, JsonElement>? steps = null)
    {
        var tokens = Tokens(native, shape);
        if (tokens.Count > 0) row.Metadata!["usage"] = JsonSerializer.SerializeToElement(tokens);
        if (shape == "shihab") { cost = Rate(Value(native, "cost_usd")); final = true; }
        if (shape == "fourhz") final = true;
        row.Metadata!["providerMetadata"] = JsonSerializer.SerializeToElement(ProviderMetadata(shape is "openai" or "shihab" or "fourhz" ? shape : "google",
            Has(native) ? native : new Dictionary<string, object>(), scope, cost, final, steps));
    }

    internal static decimal? Rate(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number when value.TryGetDecimal(out var n) && n >= 0 => n,
        JsonValueKind.String when decimal.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && n >= 0 => n,
        _ => null
    };

    internal static decimal? TextCost(JsonElement native, JsonElement? pricing, bool google = false)
    {
        if (pricing is not { } rates || Rate(Value(rates, "input")) is not { } inputRate || Rate(Value(rates, "output")) is not { } outputRate) return null;
        var input = Count(Value(native, google ? "promptTokenCount" : "input_tokens"));
        var output = Count(Value(native, google ? "responseTokenCount" : "output_tokens"));
        var inputDetails = Value(native, google ? "promptTokensDetails" : "input_token_details");
        var outputDetails = Value(native, google ? "responseTokensDetails" : "output_token_details");
        if (input is not { } i || output is not { } o || !TextOnly(inputDetails, i, google) || !TextOnly(outputDetails, o, google)) return null;
        var cached = Count(google ? Value(native, "cachedContentTokenCount") : Value(inputDetails, "cached_tokens")) ?? (google ? 0 : (long?)null);
        var cacheRate = Rate(Value(rates, "input_cache_read"));
        if (cached is not { } c || c > i || c > 0 && cacheRate is null) return null;
        var tools = google ? Count(Value(native, "toolUsePromptTokenCount")) ?? 0 : 0;
        var thoughts = google ? Count(Value(native, "thoughtsTokenCount")) ?? 0 : 0;
        if (google && (!TextOnly(Value(native, "toolUsePromptTokensDetails"), tools, true) ||
            Count(Value(native, "totalTokenCount")) is { } t && t != (decimal)i + o + tools + thoughts)) return null;
        try { return ((decimal)i - c + tools) * inputRate + c * (cacheRate ?? 0) + ((decimal)o + thoughts) * outputRate; }
        catch (OverflowException) { return null; }
    }

    private static bool TextOnly(JsonElement details, long total, bool google)
    {
        if (total == 0) return true;
        if (!google) return Count(Value(details, "text_tokens")) == total &&
            new[] { "audio_tokens", "image_tokens", "video_tokens" }.All(key => (Count(Value(details, key)) ?? 0) == 0);
        if (details.ValueKind != JsonValueKind.Array) return false;
        decimal sum = 0;
        foreach (var entry in details.EnumerateArray())
        {
            if (String(entry, "modality") != "TEXT" || Count(Value(entry, "tokenCount")) is not { } n) return false;
            sum += n;
        }
        return sum == total;
    }
}

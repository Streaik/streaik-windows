using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Streaik.Client;

internal static class GiggyRealtime
{
    internal const string Speech = "giggy/giggyspeech", Stt = "giggy/giggy-stt", SttSocket = "wss://api.giggy.ai/v1/audio/transcriptions";
    internal static string? Uuid(string? value) => Guid.TryParseExact(value, "D", out var id) ? id.ToString("D") : null;
    internal static string? Voice(string model) => model.StartsWith(Speech + "/", StringComparison.Ordinal) ? Uuid(model[(Speech.Length + 1)..]) : null;
    internal static string TtsSocket(string voice) => $"wss://api.giggy.ai/v1/text-to-speech/{voice}/stream-input";
    internal static bool ValidToken(string? token, long expires, DateTimeOffset now) => token is { Length: > 0 and <= 4096 }
        && !token.StartsWith("giggy_sk_", StringComparison.Ordinal) && token.All(c => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c))
        && expires > now.ToUnixTimeSeconds() && expires <= now.ToUnixTimeSeconds() + 65;
    internal static RealtimeSocketTarget Target(string url, string token) => new(new(url), ["giggy-auth", "giggy-token." + token]);
}

internal sealed class GiggyLiveTranscript
{
    private string? generation, final;
    private long attempt, sequence = -1, sent, bytes;
    private bool acknowledged;
    internal Transcript? Result { get; private set; }
    private static ClientFailure Invalid() => new("Giggy did not confirm the microphone session. No audio was replayed.");

    internal static JsonObject Setup(string? language, JsonObject? options)
    {
        var selected = options?["language"] is JsonValue value && value.TryGetValue<string>(out var name) ? name : language;
        if (selected is not null && !Regex.IsMatch(selected, @"\A(?:autodetect|[a-z]{2,3})\z", RegexOptions.CultureInvariant))
            throw new ClientFailure("Invalid Giggy transcription language.");
        var native = options?["options"]?.DeepClone() as JsonObject ?? new();
        native["endpointing"] ??= "external";
        var setup = new JsonObject { ["type"] = "start", ["format"] = "raw", ["encoding"] = "LINEAR16",
            ["sampleRateHz"] = 16000, ["interimResults"] = true, ["options"] = native };
        if (selected is not null) setup["language"] = selected;
        if (options?["privacy"] is { } privacy) setup["privacy"] = privacy.DeepClone();
        return setup;
    }

    internal void SendingFrame(int length)
    {
        if (attempt == 0 || length == 0 || length > 32000 || length % 2 != 0) throw Invalid();
        Interlocked.Add(ref bytes, length);
        Interlocked.Increment(ref sent);
    }

    internal bool Ready(JsonElement frame)
    {
        var kind = Text(frame, "type");
        if (kind == "generation_created" && generation is null)
        {
            generation = Text(frame, "generation_uuid") ?? Text(Field(frame, "generation"), "generation_uuid");
            if (GiggyRealtime.Uuid(generation) is null) throw Invalid();
            return false;
        }
        if (kind != "ready" || generation is null || Text(frame, "generation_uuid") != generation || Number(frame, "sampleRateHz") != 16000
            || Number(frame, "attempt") is not > 0 or > 9_007_199_254_740_991L) throw Invalid();
        attempt = Number(frame, "attempt")!.Value;
        return true;
    }

    internal bool Receive(JsonElement frame, bool stopping, IProgress<RealtimeTranscriptionUpdate>? preview)
    {
        var kind = Text(frame, "type");
        if (kind is "credits_low" or "credits_exhausted") return false;
        if (generation is null || Text(frame, "generation_uuid") != generation || attempt == 0) throw Invalid();
        switch (kind)
        {
            case "input_complete":
                if (!stopping || acknowledged || Number(frame, "sequence") != Interlocked.Read(ref sent)) throw Invalid();
                acknowledged = true;
                return false;
            case "transcription":
                var alternatives = Field(frame, "alternatives");
                var text = alternatives.ValueKind == JsonValueKind.Array && alternatives.GetArrayLength() > 0 ? Text(alternatives[0], "transcript") : null;
                var part = Number(frame, "sequence");
                var isFinal = Field(frame, "is_final").ValueKind;
                if (text is null || text.Length > 2_000_000 || part is null or > 9_007_199_254_740_991L || part <= sequence || Number(frame, "attempt") != attempt
                    || Field(frame, "replace").ValueKind != JsonValueKind.True || isFinal is not (JsonValueKind.True or JsonValueKind.False) || final is not null)
                    throw Invalid();
                sequence = part.Value;
                if (isFinal == JsonValueKind.True)
                {
                    if (!stopping || !acknowledged) throw Invalid();
                    final = text;
                }
                else preview?.Report(new(new("", []), text));
                return false;
            case "generation_updated":
                var generationBody = Field(frame, "generation");
                var status = Text(frame, "status") ?? Text(generationBody, "status");
                if (status is "failed" or "cancelled" or "admission_failed") throw Invalid();
                if (status != "completed") return false;
                if (!acknowledged || final is null) throw Invalid();
                var milliseconds = (Interlocked.Read(ref bytes) + 31) / 32;
                var usage = new Dictionary<string, object> { ["generation_uuid"] = generation, ["audio_duration_ms"] = milliseconds };
                if (Number(generationBody, "credits_deducted") is >= 0 and var credits && Field(generationBody, "credit_refund_issued").ValueKind != JsonValueKind.True)
                    usage["credits_deducted"] = credits;
                Result = new(final, [], milliseconds / 1000d) { ProviderMetadata = JsonSerializer.SerializeToElement(new { giggy = usage }) };
                preview?.Report(new(Result, ""));
                return true;
            default: throw Invalid();
        }
    }

    private static JsonElement Field(JsonElement item, string key) => item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) ? value : default;
    private static string? Text(JsonElement item, string key) => Field(item, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    private static long? Number(JsonElement item, string key) => Field(item, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var number) ? number : null;
}

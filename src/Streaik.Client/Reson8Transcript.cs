using System.Text.Json;
using System.Text.Json.Nodes;

namespace Streaik.Client;

internal sealed class Reson8Transcript(bool turnMode)
{
    private readonly List<JsonElement> transcripts = [];
    private readonly List<TranscriptSegment> segments = [];
    private JsonElement? candidate;
    private string text = "";
    private string? language;
    private bool active;
    internal bool IdleTurn => turnMode && !active;
    internal JsonObject Flush => turnMode ? new() { ["type"] = "flush_request" } : new() { ["type"] = "flush_request", ["id"] = "stop" };

    internal static Uri Target(string model, bool turns, string? language, JsonObject options)
    {
        var path = turns ? "turns" : "realtime";
        var url = $"wss://api.reson8.dev/v1/speech-to-text/{path}?model={model}&encoding=pcm_s16le&sample_rate=16000&channels=1";
        if (!string.IsNullOrWhiteSpace(language) && language != "auto") url += "&language=" + Uri.EscapeDataString(language);
        options["include_timestamps"] ??= true;
        options["include_language"] ??= true;
        if (turns)
        {
            double Threshold(string name, double fallback) => options[name] is { } value ? value.Deserialize<double>() : fallback;
            var eager = Threshold("eager_turn_probability", model == "rumble-2" ? .3 : .5);
            var final = Threshold("final_turn_probability", model == "rumble-2" ? .5 : .92);
            if (!(0 <= eager && eager < final && final <= 1)) throw new ClientFailure("Invalid Reson8 thresholds.");
        }
        else url += "&include_interim=true";
        foreach (var (name, value) in options)
        {
            if (value is null || !(name switch
            {
                "include_language" or "include_timestamps" or "include_words" or "include_confidence" or "phrases" or "custom_model_id" or "bias_strength" or "filler_mode" => true,
                "eager_turn_probability" or "final_turn_probability" => turns,
                "diarize" => !turns,
                "max_speakers" => !turns && options["diarize"]?.GetValue<bool>() == true,
                "number_format" => model == "rumble-2",
                _ => false
            })) continue;
            var param = value is JsonArray list ? string.Join(',', list.Select(v => v?.GetValue<string>()))
                : value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : value.ToJsonString();
            url += "&" + name + "=" + Uri.EscapeDataString(param);
        }
        return new(url);
    }

    internal Transcript Snapshot() => new(text, segments.ToArray(), null, language)
    {
        ProviderMetadata = JsonSerializer.SerializeToElement(new { reson8 = new { transcripts } })
    };

    internal bool Receive(JsonElement packet, bool stopping, IProgress<RealtimeTranscriptionUpdate>? preview, IProgress<string>? turns, Action? started)
    {
        var kind = packet.GetProperty("type").GetString();
        if (turnMode)
        {
            if (kind == "turn_start")
            {
                active = true;
                candidate = null;
                preview?.Report(new(Snapshot(), ""));
                if (!stopping) started?.Invoke();
                return false;
            }
            if (kind == "turn_end_candidate")
            {
                active = true;
                candidate = packet.Clone();
                preview?.Report(new(Snapshot(), packet.GetProperty("text").GetString() ?? ""));
                return false;
            }
            if (kind != "turn_end") return false;
            active = false;
            if (candidate is not { } last) return false;
            packet = last;
            candidate = null;
        }
        else
        {
            if (kind == "flush_confirmation") return stopping && packet.TryGetProperty("id", out var id) && id.ValueEquals("stop");
            if (kind != "transcript") return false;
            if (packet.TryGetProperty("is_final", out var final) && !final.GetBoolean())
            {
                preview?.Report(new(Snapshot(), packet.GetProperty("text").GetString() ?? ""));
                return false;
            }
        }
        var next = packet.GetProperty("text").GetString()?.Trim() ?? throw new ClientFailure("Invalid Reson8 transcript.");
        if (text.Length + next.Length > 2_000_000) throw new ClientFailure("Transcription text limit exceeded.");
        if (next.Length > 0)
        {
            text += text.Length == 0 ? next : " " + next;
            transcripts.Add(packet.Clone());
            if (packet.TryGetProperty("language", out var lang) && lang.GetString() is { Length: > 0 } detected) language = detected;
            if (packet.TryGetProperty("start_ms", out var start) && packet.TryGetProperty("duration_ms", out var duration)
                && start.TryGetDouble(out var from) && duration.TryGetDouble(out var length) && from >= 0 && length >= 0 && double.IsFinite(from + length))
                segments.Add(new(next, from / 1000, (from + length) / 1000,
                    packet.TryGetProperty("speaker_id", out var speaker) && speaker.ValueKind == JsonValueKind.Number ? speaker.GetRawText() : null));
        }
        preview?.Report(new(Snapshot(), ""));
        if (!stopping && next.Length > 0) turns?.Report(next);
        return turnMode && stopping;
    }
}

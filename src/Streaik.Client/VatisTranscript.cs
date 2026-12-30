using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Streaik.Client.RealtimeTranscriptionRequest;

namespace Streaik.Client;

internal sealed class VatisTranscript(string model, string commit)
{
    private readonly Dictionary<int, JsonObject> finals = [];
    private readonly List<string> heard = [];
    private string partial = "";
    private int size;
    private double? duration;
    private static ClientFailure Invalid() => new("Invalid or interrupted Vatis Tech session.");

    internal static RealtimeSocketTarget Target(string model, string commit, JsonObject options, string? url, string? token)
    {
        if (!Regex.IsMatch(model, @"\Avatis_[a-z0-9_]+_realtime\z") || url != $"wss://api.eu.vatis.tech/v1/speech-to-text/realtime?model_id={model}"
            || token is null || !Regex.IsMatch(token, @"\Avatis_tk_[A-Za-z0-9._~-]{1,4096}\z") || commit is not ("vad" or "manual" or "turn")
            || options["multichannel"]?.ToString() == "true" || options["speaker_updates"]?.ToString() == "true" && options["diarize"]?.ToString() != "true") throw Invalid();
        var target = $"{url}&token={Uri.EscapeDataString(token)}&encoding=pcm_s16le&sample_rate=16000&commit={commit}&store=false&improve_model=false";
        void Number(string name, double min, double max, double fallback)
        {
            var value = fallback;
            if (options[name] is { } node && (!double.TryParse(node.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value)
                || !double.IsFinite(value) || value < min || value > max)) throw Invalid();
            target += $"&{name}={value.ToString(CultureInfo.InvariantCulture)}";
        }
        if (commit == "turn")
        {
            if (!model.StartsWith("vatis_ro_", StringComparison.Ordinal)) throw Invalid();
            Number("turn_sensitivity", 0, 1, 0.5);
        }
        if (commit != "manual") Number("vad_silence_s", 0.2, 3, 1.5);
        foreach (var name in new[] { "timestamps", "diarize", "num_speakers", "speaker_updates", "numbers", "punctuation", "remove_fillers", "vocabulary_id", "vocabulary_strength" })
            if (options[name] is JsonValue value && !string.IsNullOrWhiteSpace(value.ToString()))
                target += $"&{name}={Uri.EscapeDataString(value.ToString())}";
        return new(new(target), []);
    }

    internal void Start(JsonElement packet)
    {
        var config = Field(packet, "config");
        if (ReadString(packet, "type") != "session.started" || ReadString(packet, "model_id") != model || ReadString(config, "commit") != commit
            || Field(config, "store").ValueKind == JsonValueKind.True || Field(config, "improve_model").ValueKind == JsonValueKind.True) throw Invalid();
    }

    internal bool Receive(JsonElement packet, bool stopping, IProgress<RealtimeTranscriptionUpdate>? preview, IProgress<string>? turns, Action? interrupt)
    {
        var type = ReadString(packet, "type");
        if (type is "error" or "session.started") throw Invalid();
        if (type == "session.ended")
        {
            if (Field(packet, "duration_s") is { ValueKind: JsonValueKind.Number } seconds) duration = seconds.GetDouble();
            preview?.Report(new(Snapshot(), ""));
            return true;
        }
        if (type is not ("partial" or "final" or "final.speakers")) return false;
        if (Field(packet, "segment_id") is not { ValueKind: JsonValueKind.Number } segment || !segment.TryGetInt32(out var id)) throw Invalid();
        if (type == "final.speakers")
        {
            if (!finals.TryGetValue(id, out var existing)) return false;
            existing["speaker"] = ReadString(packet, "speaker");
            var words = Field(packet, "words");
            if (existing["words"] is JsonArray prior && words.ValueKind == JsonValueKind.Array)
                for (var i = 0; i < Math.Min(prior.Count, words.GetArrayLength()); i++)
                    if (prior[i] is JsonObject word) word["speaker"] = ReadString(words[i], "speaker");
        }
        else if (!finals.ContainsKey(id))
        {
            var text = ReadString(packet, "text") ?? throw Invalid();
            if (size + text.Length > 2_000_000) throw Invalid();
            partial = type == "partial" ? text.Trim() : "";
            if (!stopping && partial.Length > 0) interrupt?.Invoke();
            if (type == "final" && !string.IsNullOrWhiteSpace(text))
            {
                if (Field(packet, "start") is not { ValueKind: JsonValueKind.Number } start || Field(packet, "end") is not { ValueKind: JsonValueKind.Number } end
                    || start.GetDouble() < 0 || end.GetDouble() < start.GetDouble()) throw Invalid();
                size += text.Length;
                finals[id] = JsonNode.Parse(packet.GetRawText())!.AsObject();
                var reason = ReadString(packet, "end_reason");
                if (!stopping && turns != null && reason != "end")
                {
                    heard.Add(text.Trim());
                    if (reason is "turn" or "pause")
                    {
                        turns.Report(string.Join(' ', heard));
                        heard.Clear();
                    }
                }
            }
        }
        preview?.Report(new(Snapshot(), partial));
        return false;
    }

    internal Transcript Snapshot()
    {
        var rows = finals.Values.Select(x => new TranscriptSegment(x["text"]!.GetValue<string>(), x["start"]!.GetValue<double>(),
            x["end"]!.GetValue<double>(), x["speaker"]?.GetValue<string>())).ToArray();
        return new(string.Join(' ', rows.Select(x => x.Text)), rows, duration)
        {
            Words = JsonSerializer.SerializeToElement(finals.Values.SelectMany(x => x["words"] as JsonArray ?? [])),
            ProviderMetadata = JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["vatistech"] = new { segments = finals.Values } })
        };
    }
}

using System.Text.Json;
using System.Text.Json.Nodes;

namespace Streaik.Client;

internal sealed class PlotWeaverTranscript
{
    private readonly Dictionary<long, string> pending = [];
    private readonly HashSet<long> finalized = [];
    private readonly List<TranscriptSegment> segments = [];
    private readonly List<object> utterances = [];
    private string text = "";
    private string? language;
    private decimal? seconds;
    internal bool Pending => pending.Count > 0;

    internal static JsonObject? Setup(JsonObject options)
    {
        var frame = new JsonObject { ["event"] = "configure" };
        if (options["keyterms"] is { } terms && (terms is not JsonArray list || list.Count > 500 || list.Any(term => term?.GetValueKind() != JsonValueKind.String)))
            throw new ClientFailure("Invalid PlotWeaver keyterms.");
        foreach (var name in new[] { "keyterms", "domain", "format" })
            if (options[name] is { } value) frame[name] = value.DeepClone();
        return frame.Count == 1 ? null : frame;
    }

    internal Transcript Snapshot()
    {
        var native = new JsonObject { ["utterances"] = JsonSerializer.SerializeToNode(utterances) };
        var metadata = new JsonObject { ["plotweaver"] = native };
        if (seconds is { } duration)
        {
            native["audio_seconds"] = duration;
            metadata["gateway"] = new JsonObject { ["cost"] = duration * 0.003m / 60m };
        }
        return new(text, segments.ToArray(), (double?)seconds, language)
        {
            Usage = seconds is null ? null : JsonSerializer.SerializeToElement(new { audio_seconds = seconds }),
            ProviderMetadata = JsonSerializer.SerializeToElement(metadata)
        };
    }

    internal bool Receive(JsonElement packet, bool stopping, IProgress<RealtimeTranscriptionUpdate>? preview, IProgress<string>? turns, Action? started)
    {
        JsonElement Field(string key) => packet.TryGetProperty(key, out var value) ? value : default;
        string? Text(string key) => Field(key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
        var kind = Text("event");
        if (kind == "error")
        {
            var retry = Field("retry_after_s");
            throw new ClientFailure(retry.ValueKind == JsonValueKind.Number && retry.TryGetInt32(out var delay) && delay >= 0
                ? $"PlotWeaver rejected transcription. Retry after {delay}s." : "PlotWeaver rejected transcription.");
        }
        if (kind == "closed")
        {
            if (Field("audio_seconds") is { ValueKind: JsonValueKind.Number } usage && usage.TryGetDecimal(out var count) && count >= 0) seconds = count;
            preview?.Report(new(Snapshot(), ""));
            return true;
        }
        if (kind is not ("speech_started" or "partial" or "final")) return false;
        if (Field("utterance_id") is not { ValueKind: JsonValueKind.Number } number || !number.TryGetInt64(out var id) || id < 0)
            throw new ClientFailure("Invalid PlotWeaver utterance.");
        if (finalized.Contains(id)) return false;
        if (kind == "speech_started")
        {
            if (pending.TryAdd(id, "") && !stopping) started?.Invoke();
            return false;
        }
        var next = Text("text")?.Trim() ?? throw new ClientFailure("Invalid PlotWeaver transcript.");
        if (text.Length + next.Length > 2_000_000) throw new ClientFailure("Transcription text limit exceeded.");
        if (kind == "partial") pending[id] = next;
        else
        {
            pending.Remove(id);
            finalized.Add(id);
            language = Text("language") ?? language;
            if (next.Length > 0)
            {
                text += text.Length == 0 ? next : " " + next;
                var start = Field("start_s"); var end = Field("end_s");
                if (start.ValueKind == JsonValueKind.Number && end.ValueKind == JsonValueKind.Number && start.TryGetDouble(out var from)
                    && end.TryGetDouble(out var to) && from >= 0 && to >= from && double.IsFinite(to)) segments.Add(new(next, from, to));
                var languages = Field("languages") is { ValueKind: JsonValueKind.Array } values ? values.Clone() : (JsonElement?)null;
                utterances.Add(new { utterance_id = id, text = next, language, languages });
            }
        }
        preview?.Report(new(Snapshot(), string.Join(' ', pending.Values)));
        if (!stopping && kind == "final" && next.Length > 0) turns?.Report(next);
        return false;
    }
}

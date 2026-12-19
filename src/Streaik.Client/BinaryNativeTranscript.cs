using System.Text;
using System.Text.Json;
using static Streaik.Client.RealtimeTranscriptionRequest;

namespace Streaik.Client;

internal sealed class BinaryNativeTranscript(RealtimeTranscriptionRequest request)
{
    private readonly StringBuilder confirmed = new();
    private readonly List<TranscriptSegment> segments = [];
    private readonly HashSet<(string?, double?, double?, string)> seen = [];
    private readonly Queue<(string?, double?, double?, string)> recentTurns = new();
    private string partial = "";
    private string delimiter = " ";
    private int sent, acknowledged;

    internal int Sent => Volatile.Read(ref sent);
    internal void SendingFrame()
    {
        if (Sent - Volatile.Read(ref acknowledged) >= 1000)
            throw new ClientFailure("Speechmatics could not keep up with microphone audio.");
        Interlocked.Increment(ref sent);
    }

    internal void Recognized(JsonElement root)
    {
        if (ReadString(Field(root, "language_pack_info"), "word_delimiter") is { Length: < 8 } value) delimiter = value;
    }

    internal Transcript Snapshot() => new(confirmed.ToString(), segments.ToArray(), segments.LastOrDefault()?.EndSecond,
        request.Provider == "speechmatics" ? request.SpeechmaticsLocale : request.Provider == "smallestai" ? request.Locale ?? "en" : null);

    internal void Publish(IProgress<RealtimeTranscriptionUpdate>? preview) => preview?.Report(new(Snapshot(), partial));

    internal void Finish(IProgress<RealtimeTranscriptionUpdate>? preview) { partial = ""; Publish(preview); }

    internal void Receive(JsonElement root, IProgress<RealtimeTranscriptionUpdate>? preview, IProgress<string>? turns)
    {
        if (request.Provider == "speechmatics")
        {
            var message = ReadString(root, "message");
            if (message == "AudioAdded")
            {
                if (Field(root, "seq_no") is not { ValueKind: JsonValueKind.Number } sequence || !sequence.TryGetInt32(out var value)
                    || value < acknowledged || value > Sent) throw Invalid();
                Volatile.Write(ref acknowledged, value);
                return;
            }
            var agent = request.NativeModel == "linden-1";
            var final = message == (agent ? "AddSegment" : "AddTranscript");
            if (!final && message != (agent ? "AddPartialSegment" : "AddPartialTranscript")) return;
            var metadata = Field(root, "metadata");
            var valueText = ReadString(agent ? Field(root, "segment") : metadata, "transcript") ?? throw Invalid();
            if (Number(metadata, "start_time") is not { } start || Number(metadata, "end_time") is not { } end || end < start) throw Invalid();
            var separator = agent && confirmed.Length > 0 && valueText.Length > 0 && !char.IsWhiteSpace(confirmed[^1])
                && !char.IsWhiteSpace(valueText[0]) && !".,!?;:".Contains(valueText[0]) ? delimiter : "";
            Apply(valueText, final, separator, start, end);
        }
        else if (request.Provider == "smallestai")
        {
            if (ReadString(root, "type") != "transcription") return;
            var value = (ReadString(root, "transcript") ?? ReadString(root, "transcription") ?? "").Trim();
            var (start, end) = Timing(root);
            Apply(value, Field(root, "is_final").ValueKind == JsonValueKind.True, " ", start, end);
        }
        else
        {
            var kind = ReadString(root, "type");
            var auto = request.IsCartesiaAuto;
            var final = auto ? kind == "turn.end" : kind == "transcript" && Field(root, "is_final").ValueKind == JsonValueKind.True;
            if (!final && !(auto ? kind is "turn.update" or "turn.eager_end" : kind == "transcript")) return;
            var value = ReadString(root, auto ? "transcript" : "text") ?? "";
            var (start, end) = Timing(root);
            var id = ReadString(root, "turn_id") is { Length: > 0 and <= 256 } turnId ? turnId : null;
            if (turns is not null)
            {
                if (!final || value.Trim() is not { Length: > 0 and <= 16_000 } turn) return;
                if (id is not null || start.HasValue && end.HasValue)
                {
                    (string?, double?, double?, string) key = id is null ? (null, start, end, turn) : (id, null, null, "");
                    if (!seen.Add(key)) return;
                    recentTurns.Enqueue(key);
                    if (recentTurns.Count > 256) seen.Remove(recentTurns.Dequeue());
                }
                turns.Report(turn);
                return;
            }
            Apply(value, final, auto ? " " : "", start, end, id);
        }
        Publish(preview);
    }

    private void Apply(string value, bool final, string separator, double? start, double? end, string? id = null)
    {
        if (value.Length > 2_000_000) throw Invalid();
        partial = final ? "" : value;
        if (!final || value.Length == 0) return;
        var timed = start.HasValue && end.HasValue && end >= start;
        if ((id is not null || timed) && !seen.Add(id is not null ? (id, null, null, "") : (null, start, end, value))) return;
        if (confirmed.Length + separator.Length + value.Length > 2_000_000 || segments.Count >= 100_000 || seen.Count > 100_000)
            throw Invalid();
        if (confirmed.Length > 0) confirmed.Append(separator);
        confirmed.Append(value);
        if (timed) segments.Add(new(value, start!.Value, end!.Value));
    }

    private static double? Number(JsonElement root, string name) => Field(root, name) is { ValueKind: JsonValueKind.Number } number
        && number.TryGetDouble(out var value) && double.IsFinite(value) && value >= 0 ? value : null;

    private static (double?, double?) Timing(JsonElement root)
    {
        double? first = null, last = null;
        if (Field(root, "words") is { ValueKind: JsonValueKind.Array } words)
            foreach (var word in words.EnumerateArray())
                if (Number(word, "start") is { } start && Number(word, "end") is { } end && end >= start)
                {
                    first = Math.Min(first ?? start, start);
                    last = Math.Max(last ?? end, end);
                }
        return (Number(root, "start") ?? first, Number(root, "end") ?? last);
    }

    private static ClientFailure Invalid() => new("The provider returned an invalid microphone session event.");
}

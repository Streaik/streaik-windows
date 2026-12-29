using System.Text;
using System.Text.Json;
using static Streaik.Client.RealtimeTranscriptionRequest;

namespace Streaik.Client;

internal sealed class NovaDeepLTranscript(RealtimeTranscriptionRequest request)
{
    private const int TextLimit = 2_000_000;
    private readonly List<TranscriptSegment> segments = [];
    private readonly HashSet<(double? Time, string Text)> seen = [];
    private readonly StringBuilder text = new(), turn = new();
    private string? language = request.TranslationTarget;
    private double? duration;
    private double novaThrough = -1, novaPending = -1;
    private readonly bool shihab = request.Provider == "shihab";
    private JsonElement? metadata, usage;

    internal Transcript Snapshot()
    {
        var result = new Transcript(text.ToString(), segments.ToArray(), duration ?? (segments.Count == 0 ? null : segments.Max(x => x.EndSecond)), language);
        if (usage is not { } billed) return result;
        var details = RealtimeUsage.ProviderMetadata("shihab", billed, "transcription", RealtimeUsage.Rate(Field(billed, "cost_usd")), final: true);
        return result with { Usage = billed, ProviderMetadata = JsonSerializer.SerializeToElement(details), TranscriptionResponse = metadata };
    }

    internal bool Receive(JsonElement packet, bool stopping, IProgress<RealtimeTranscriptionUpdate>? preview, IProgress<string>? turns)
    {
        var done = false;
        string? partial = null;
        if (request.Provider == "deepgram" || shihab)
        {
            switch (ReadString(packet, "type"))
            {
                case "Error" when shihab: throw new ClientFailure("Shihab microphone transcription failed.");
                case "Metadata" when shihab:
                    metadata = packet.Clone();
                    break;
                case "Finished" when shihab:
                    if (!stopping) throw Invalid();
                    duration = Seconds(packet, "audio_seconds");
                    usage = packet.Clone();
                    done = true;
                    break;
                case "Metadata":
                    done = true;
                    duration = Seconds(packet, "duration");
                    break;
                case "UtteranceEnd" when Seconds(packet, "last_word_end") is { } end && end > novaThrough && end >= novaPending:
                    CommitTurn(stopping, turns);
                    novaThrough = end;
                    novaPending = -1;
                    break;
                case "Results":
                    var alternatives = Field(Field(packet, "channel"), "alternatives");
                    if (!shihab && (alternatives.ValueKind != JsonValueKind.Array || alternatives.GetArrayLength() == 0)) break;
                    var best = shihab ? packet : alternatives[0];
                    var value = ReadString(best, "transcript")?.Trim() ?? "";
                    if (Field(packet, "is_final").ValueKind != JsonValueKind.True && !(shihab && Field(packet, "speech_final").ValueKind == JsonValueKind.True))
                    { partial = value; break; }
                    partial = "";
                    var start = Seconds(packet, "start");
                    var finish = Seconds(packet, "duration") is { } length ? start + length : null;
                    var words = Field(best, "words");
                    if (words.ValueKind == JsonValueKind.Array && words.GetArrayLength() > 0)
                    {
                        start = Seconds(words[0], "start") ?? start;
                        finish = Seconds(words[words.GetArrayLength() - 1], "end") ?? finish;
                    }
                    var languages = Field(best, "languages");
                    if (languages.ValueKind == JsonValueKind.Array && languages.GetArrayLength() > 0 && languages[0].ValueKind == JsonValueKind.String)
                        language = languages[0].GetString() ?? language;
                    var added = Add(value, Seconds(packet, "start") ?? start, start, finish, " ");
                    if (added && turns is not null && (finish is null || finish > novaThrough))
                    {
                        Append(turn, value, " ");
                        if ((shihab ? start : finish) is { } to) novaPending = Math.Max(novaPending, to);
                    }
                    if (Field(packet, "speech_final").ValueKind == JsonValueKind.True && (finish is null || finish > novaThrough)
                        && (finish is null || finish >= novaPending))
                    {
                        CommitTurn(stopping, turns);
                        novaThrough = Math.Max(novaThrough, finish ?? novaPending);
                        novaPending = -1;
                    }
                    break;
            }
        }
        else
        {
            var target = request.TranslationTarget;
            var update = Field(packet, target is null ? "source_transcript_update" : "target_transcript_update");
            if (update.ValueKind == JsonValueKind.Object && (target is null || string.Equals(target, ReadString(update, "language"), StringComparison.OrdinalIgnoreCase)))
            {
                var concluded = Field(update, "concluded");
                var tentative = Field(update, "tentative");
                if (concluded.ValueKind != JsonValueKind.Array || tentative.ValueKind != JsonValueKind.Array || concluded.GetArrayLength() + tentative.GetArrayLength() > 2048)
                    throw Invalid();
                foreach (var segment in concluded.EnumerateArray())
                {
                    var value = DeepLSegment(segment, out var start, out var end);
                    if (target is null) language = ReadString(segment, "language") ?? language;
                    if (Add(value, start, start, end, " ", preserveSpace: true) && turns is not null) Append(turn, value, "");
                }
                var draft = new StringBuilder();
                foreach (var segment in tentative.EnumerateArray()) Append(draft, DeepLSegment(segment, out _, out _), "");
                partial = draft.ToString();
                if (partial.Length == 0) CommitTurn(stopping, turns);
            }
            done = Field(packet, "end_of_stream").ValueKind is JsonValueKind.Object or JsonValueKind.True;
        }
        if (done && !stopping) throw new ClientFailure("The microphone session disconnected before finishing.");
        if (done || partial is not null)
        {
            if (partial?.Length > TextLimit) throw Invalid();
            preview?.Report(new(Snapshot(), done ? "" : partial ?? ""));
        }
        return done;
    }

    private void CommitTurn(bool stopping, IProgress<string>? turns)
    {
        if (!stopping && turns is not null && turn.ToString().Trim() is { Length: > 0 } value) turns.Report(value);
        turn.Clear();
    }

    private bool Add(string value, double? key, double? start, double? end, string separator, bool preserveSpace = false)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        if (key is not null && !seen.Add((key, value))) return false;
        if (seen.Count > 20_000 || segments.Count >= 20_000) throw Invalid();
        Append(text, value, preserveSpace ? "" : separator);
        if (start is { } from && end is { } to && to >= from && double.IsFinite(to)) segments.Add(new(value, from, to));
        return true;
    }

    private static void Append(StringBuilder builder, string value, string separator)
    {
        if (builder.Length + value.Length + separator.Length > TextLimit) throw Invalid();
        if (builder.Length > 0) builder.Append(separator);
        builder.Append(value);
    }

    private static double? Seconds(JsonElement value, string name) => Field(value, name) is { ValueKind: JsonValueKind.Number } number
        && number.TryGetDouble(out var time) && double.IsFinite(time) && time >= 0 ? time : null;

    private static string DeepLSegment(JsonElement item, out double start, out double end)
    {
        if (ReadString(item, "text") is not { Length: <= 128_000 } value || Seconds(item, "start_time") is not { } from
            || Seconds(item, "end_time") is not { } to || to < from) throw Invalid();
        start = from / 1000;
        end = to / 1000;
        return value;
    }

    private static ClientFailure Invalid() => new("The provider returned an invalid microphone transcript.");
}

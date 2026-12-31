using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using static Streaik.Client.RealtimeTranscriptionRequest;

namespace Streaik.Client;

internal sealed class StreamingSttTranscript(RealtimeTranscriptionRequest request)
{
    private const int TranscriptLimit = 2_000_000;
    private readonly StringBuilder committed = new();
    private readonly StringBuilder sonioxTurn = new();
    private readonly List<TranscriptSegment> segments = [];
    private readonly HashSet<string> segmentIds = new(StringComparer.Ordinal);
    private readonly SortedDictionary<long, (TranscriptSegment Segment, bool Formatted)> assemblyTurns = new();
    private long assemblyOrder = -1, assemblyDraftOrder = -1, sonioxSequence;
    private string assemblyDraft = "";
    private int assemblyLength;
    private readonly SortedDictionary<long, JsonElement> fourHzFinal = [];
    private readonly SortedDictionary<long, string> fourHzDraft = [];
    private readonly List<JsonElement> fourHzEvents = [];
    private double? finalAudioMs, totalAudioMs, duration;
    private string? language;

    internal static JsonObject ScribeAudio(ReadOnlyMemory<byte> frame, bool commit = false) => new()
    {
        ["message_type"] = "input_audio_chunk", ["audio_base_64"] = Convert.ToBase64String(frame.Span),
        ["sample_rate"] = 16000, ["commit"] = commit
    };

    internal bool IsReady(JsonElement root)
    {
        CheckError(root);
        if (request.Provider == "fourhz" && ReadString(root, "type") == "Begin")
        {
            if (ReadString(root, "model") is { } actual && actual != request.NativeModel) throw new ClientFailure("Unexpected 4Hz model.");
            fourHzEvents.Add(root.Clone());
            return true;
        }
        if (request.Provider == "assemblyai" && ReadString(root, "type") == "Begin")
        {
            if (ReadString(Field(root, "configuration"), "model") is { } model && model != request.NativeModel)
                throw new ClientFailure("AssemblyAI opened a different transcription model.");
            return true;
        }
        return request.Provider == "elevenlabs" ? ReadString(root, "message_type") == "session_started"
            : request.Provider == "gladia" && ReadString(root, "type") == "start_recording";
    }

    internal bool Receive(JsonElement root, bool stopping, IProgress<RealtimeTranscriptionUpdate>? preview, IProgress<string>? turns, Action? speechStarted = null)
    {
        CheckError(root);
        var type = ReadString(root, "type");
        var partial = "";
        var done = false;
        switch (request.Provider)
        {
            case "fourhz":
                if (type is "Termination" or "FourHzPostprocessing" or "emotion.bucket")
                {
                    fourHzEvents.Add(root.Clone());
                    done = type == "Termination";
                    if (done) duration = Number(root, "audio_duration_seconds");
                }
                else if (type == "Turn" && Field(root, "turn_order") is { ValueKind: JsonValueKind.Number } number && number.TryGetInt64(out var turnOrder)
                    && turnOrder >= 0 && !fourHzFinal.ContainsKey(turnOrder) && ReadString(root, "transcript") is { } snapshot)
                {
                    if (!stopping && !fourHzDraft.ContainsKey(turnOrder) && snapshot.Length > 0) speechStarted?.Invoke();
                    if (True(root, "end_of_turn"))
                    {
                        fourHzDraft.Remove(turnOrder);
                        fourHzFinal[turnOrder] = root.Clone();
                        if (!stopping && !string.IsNullOrWhiteSpace(snapshot)) turns?.Report(snapshot.Trim());
                    }
                    else fourHzDraft[turnOrder] = snapshot;
                }
                else return false;
                partial = string.Join(' ', fourHzDraft.Values);
                break;
            case "assemblyai":
                if (type == "Termination")
                {
                    duration = Number(root, "audio_duration_seconds") ?? duration;
                    done = true;
                    break;
                }
                if (type != "Turn" || Field(root, "turn_order") is not { ValueKind: JsonValueKind.Number } order
                    || !order.TryGetInt64(out var index) || index < 0) return false;
                var speech = ReadString(root, "transcript")?.Trim() ?? "";
                if (!True(root, "end_of_turn"))
                {
                    if (index <= assemblyOrder || index < assemblyDraftOrder) return false;
                    assemblyDraftOrder = index;
                    partial = assemblyDraft = speech;
                    break;
                }
                if (turns is not null)
                {
                    if (index <= assemblyOrder) return false;
                    assemblyOrder = index;
                    Commit(speech, null, null, stopping, turns);
                    break;
                }
                var formatted = True(root, "turn_is_formatted");
                var previous = assemblyTurns.TryGetValue(index, out var saved) ? saved.Segment : null;
                if (speech.Length == 0 || (previous is not null && saved.Formatted && !formatted)) return false;
                var words = Field(root, "words");
                double? start = null, end = null;
                if (words.ValueKind == JsonValueKind.Array)
                    foreach (var word in words.EnumerateArray())
                    { start ??= Number(word, "start") / 1000; end = Number(word, "end") / 1000 ?? end; }
                language = ReadString(root, "language_code") ?? language;
                assemblyLength += speech.Length + 1 - (previous is null ? 0 : previous.Text.Length + 1);
                if (assemblyLength > TranscriptLimit) throw new ClientFailure("The microphone transcript is too large.");
                assemblyTurns[index] = (new(speech, start ?? previous?.StartSecond ?? 0, end ?? previous?.EndSecond ?? start ?? 0), formatted);
                assemblyOrder = Math.Max(assemblyOrder, index);
                if (index >= assemblyDraftOrder) assemblyDraft = "";
                partial = assemblyDraft;
                break;
            case "elevenlabs":
                switch (ReadString(root, "message_type"))
                {
                    case "partial_transcript": partial = ReadString(root, "text")?.Trim() ?? ""; break;
                    // This session requests plain commits, not the separate timestamps/entities events.
                    case "committed_transcript":
                        if ((Identity(root, "segment_index") ?? Identity(root, "id")) is { } id && !segmentIds.Add(id)) return false;
                        Commit(ReadString(root, "text")?.Trim() ?? "", null, null, stopping, turns);
                        done = stopping;
                        break;
                    case "insufficient_audio_activity" when stopping: done = true; break;
                    case "commit_throttled" when stopping: throw new ClientFailure("Scribe could not complete the final commit.");
                    default: return false;
                }
                break;
            case "soniox":
                var tokens = Field(root, "tokens");
                done = True(root, "finished");
                if (tokens.ValueKind != JsonValueKind.Array && !done) return false;
                if (Field(root, "seq") is { ValueKind: JsonValueKind.Number } seq && seq.TryGetInt64(out var sequence))
                {
                    if (sequence <= sonioxSequence) return false;
                    sonioxSequence = sequence;
                }
                var interim = new StringBuilder();
                if (tokens.ValueKind == JsonValueKind.Array)
                    foreach (var token in tokens.EnumerateArray())
                    {
                        var text = ReadString(token, "text") ?? "";
                        if (text is "<end>" or "<fin>")
                        {
                            if (text == "<end>" && True(token, "is_final") && turns is not null)
                            {
                                var confirmed = sonioxTurn.ToString().Trim();
                                sonioxTurn.Clear();
                                if (!stopping && confirmed.Length > 0) turns.Report(confirmed);
                            }
                        }
                        else if (True(token, "is_final"))
                        {
                            Append(turns is null ? committed : sonioxTurn, text);
                            language = ReadString(token, "language") ?? language;
                        }
                        else Append(interim, text);
                    }
                partial = interim.ToString().Trim();
                finalAudioMs = Number(root, "final_audio_proc_ms") ?? finalAudioMs;
                totalAudioMs = Number(root, "total_audio_proc_ms") ?? totalAudioMs;
                break;
            case "gladia":
                if (type == "end_session") { done = true; break; }
                if (type != "transcript") return false;
                var data = Field(root, "data");
                var utterance = Field(data, "utterance");
                var value = ReadString(utterance, "text")?.Trim() ?? "";
                if (!True(data, "is_final")) { partial = value; break; }
                var begin = Number(utterance, "start");
                var key = Identity(data, "id") ?? (begin is { } at ? FormattableString.Invariant($"start:{at}") : null);
                if (key is not null && !segmentIds.Add(key)) return false;
                language = ReadString(utterance, "language") ?? language;
                Commit(value, begin, Number(utterance, "end"), stopping, turns);
                break;
        }

        if (done && !stopping) throw new ClientFailure("The microphone session ended before Stop.");
        preview?.Report(new(Snapshot(), done ? "" : partial));
        return done;
    }

    internal Transcript Snapshot()
    {
        if (request.Provider == "fourhz")
            return new(string.Join(' ', fourHzFinal.Values.Select(e => ReadString(e, "transcript"))).Trim(), [], duration, language)
            { ProviderMetadata = JsonSerializer.SerializeToElement(new { fourhz = new { turns = fourHzFinal.Values, events = fourHzEvents } }) };
        if (request.Provider == "assemblyai")
        {
            var ordered = assemblyTurns.Values.Select(turn => turn.Segment).ToArray();
            return new(string.Join(' ', ordered.Select(segment => segment.Text)), ordered, duration, language);
        }
        return new(committed.ToString().Trim(), segments.ToArray(), duration ?? totalAudioMs / 1000, language)
        {
            ProviderMetadata = finalAudioMs is not null || totalAudioMs is not null
                ? JsonSerializer.SerializeToElement(new { soniox = new { final_audio_proc_ms = finalAudioMs, total_audio_proc_ms = totalAudioMs } }) : null
        };
    }

    private void Commit(string text, double? start, double? end, bool stopping, IProgress<string>? turns)
    {
        if (text.Length == 0) return;
        if (turns is not null) { if (!stopping) turns.Report(text); return; }
        if (committed.Length > 0) Append(committed, " ");
        Append(committed, text);
        if (start is { } from && end is { } until && until >= from) segments.Add(new(text, from, until));
    }

    private void CheckError(JsonElement root)
    {
        var type = ReadString(root, "type");
        var message = ReadString(root, "message_type");
        if (type is "Error" or "error" or "session.error" || request.Provider == "assemblyai" && Field(root, "error").ValueKind == JsonValueKind.String
            || request.Provider == "soniox" && (Field(root, "error_code").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
                || ReadString(root, "error_type") is not null)
            || request.Provider == "elevenlabs" && message is "error" or "auth_error" or "quota_exceeded" or "throttled"
                or "unaccepted_terms" or "rate_limited" or "queue_overflow" or "resource_exhausted" or "session_time_limit_exceeded"
                or "input_error" or "invalid_request" or "chunk_size_exceeded" or "transcriber_error")
            throw new ClientFailure("The provider rejected the microphone session.");
    }

    private static void Append(StringBuilder buffer, string value)
    {
        if (value.Length > TranscriptLimit - buffer.Length) throw new ClientFailure("The microphone transcript is too large.");
        buffer.Append(value);
    }

    private static string? Identity(JsonElement root, string name) => Field(root, name) switch
    {
        { ValueKind: JsonValueKind.String } value => value.GetString(),
        { ValueKind: JsonValueKind.Number } value => value.GetRawText(),
        _ => null
    };

    private static bool True(JsonElement root, string name) => Field(root, name).ValueKind == JsonValueKind.True;
    private static double? Number(JsonElement root, string name) => Field(root, name) is { ValueKind: JsonValueKind.Number } value
        && value.TryGetDouble(out var number) && double.IsFinite(number) && number >= 0 ? number : null;
}

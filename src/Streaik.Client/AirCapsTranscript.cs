using System.Text.Json;
using System.Text.Json.Nodes;

namespace Streaik.Client;

internal sealed class AirCapsTranscript(string model)
{
    private static readonly string[] Fields = ["language", "smart_format", "transcript_text", "word_timestamps", "end_of_turn",
        "end_of_turn_mode", "end_of_turn_threshold", "min_turn_silence_ms", "max_turn_silence_ms", "vad_threshold", "keyterms",
        "background_suppression", "diarization", "custom_vocabulary", "custom_vocabulary_enabled"];
    private readonly List<JsonElement> words = [], settled = [], tokenLanguages = [];
    private JsonElement[] pending = [];
    private JsonElement ready, finished;
    private readonly Dictionary<string, JsonElement> last = [];
    private string text = "";
    private int final, turnOffset;

    internal static JsonObject Setup(string model, string? language, bool chat, JsonObject native)
    {
        var frame = new JsonObject { ["type"] = "start", ["client"] = "direct", ["model"] = model,
            ["encoding"] = "pcm_s16le", ["sample_rate"] = 16000, ["channels"] = 1, ["transcript_text"] = "incremental" };
        if (language is not null) frame["language"] = language;
        if (model == "a5s-streaming-v1") frame["diarization"] = true;
        else if (chat) frame["end_of_turn"] = true;
        foreach (var name in Fields)
            if (native.TryGetPropertyValue(name, out var value)) frame[name] = value?.DeepClone();
        return frame;
    }

    internal bool Ready(JsonElement frame)
    {
        CheckError(frame);
        if (Text(frame, "type") != "ready") return false;
        if (Text(frame, "model") != model || Text(frame, "encoding") != "pcm_s16le" || Count(frame, "sample_rate") != 16000)
            throw new ClientFailure("AirCaps AI returned incompatible microphone settings.");
        ready = frame.Clone();
        return true;
    }

    internal bool Receive(JsonElement frame, bool stopping, IProgress<RealtimeTranscriptionUpdate>? preview, IProgress<string>? turns)
    {
        if (finished.ValueKind != JsonValueKind.Undefined) return true;
        CheckError(frame);
        switch (Text(frame, "type"))
        {
            case "transcript":
                if (Text(frame, "text") is { } full) text = full;
                else if (Count(frame, "text_delete") is not null || Field(frame, "text_append").ValueKind != JsonValueKind.Undefined)
                    text = text[..LengthWithout(text, Count(frame, "text_delete") ?? 0)] + Text(frame, "text_append");
                if (text.Length > 2_000_000) throw new ClientFailure("AirCaps AI transcript exceeded the text limit.");
                var isFinal = Field(frame, "is_final").ValueKind == JsonValueKind.True;
                final = isFinal && model == "aircaps-live-1" ? text.Length : Count(frame, "final_chars") is { } chars
                    ? PrefixLength(text, chars) : isFinal ? text.Length : Math.Min(final, text.Length);
                if (Count(frame, "word_offset") is { } offset && offset <= words.Count && Field(frame, "words") is { ValueKind: JsonValueKind.Array } timings)
                {
                    words.RemoveRange(offset, words.Count - offset);
                    words.AddRange(timings.EnumerateArray().Select(word => word.Clone()));
                }
                if (Field(frame, "utterances") is { ValueKind: JsonValueKind.Array } utterances)
                {
                    var current = utterances.EnumerateArray().Select(utterance => utterance.Clone()).ToArray();
                    settled.AddRange(current.Where(item => Field(item, "is_final").ValueKind == JsonValueKind.True));
                    pending = current.Where(item => Field(item, "is_final").ValueKind != JsonValueKind.True).ToArray();
                }
                if (isFinal && Field(frame, "token_languages") is { ValueKind: JsonValueKind.Array } labels)
                    tokenLanguages.AddRange(labels.EnumerateArray().Select(label => label.Clone()));
                foreach (var item in frame.EnumerateObject())
                    if (item.Name is not ("text" or "text_delete" or "text_append" or "words" or "utterances" or "token_languages"))
                        last[item.Name] = item.Value.Clone();
                preview?.Report(new(Snapshot(), text[final..].Trim()));
                if (isFinal)
                {
                    if (!stopping && final > turnOffset && text[turnOffset..final].Trim() is { Length: > 0 } turn && !turn.All(char.IsPunctuation)) turns?.Report(turn);
                    turnOffset = final;
                }
                return false;
            case "finished":
                finished = frame.Clone();
                final = text.Length;
                pending = [];
                preview?.Report(new(Snapshot(), ""));
                return true;
            default: return false;
        }
    }

    internal Transcript Snapshot() => new(text[..final].Trim(), (settled.Count > 0 ? settled : words).Select(item =>
        Number(item, "start") is { } start && Number(item, "end") is { } end
            ? new TranscriptSegment(Text(item, "text") ?? Text(item, "word") ?? "", start, end, Text(item, "speaker")) : null)
        .OfType<TranscriptSegment>().ToArray(), Number(finished, "audio_ms") / 1000, Text(ready, "language"))
    {
        Words = words.Count == 0 ? null : JsonSerializer.SerializeToElement(words),
        ProviderMetadata = JsonSerializer.SerializeToElement(new
        {
            aircapsai = new { ready = Optional(ready), transcript = last, finished = Optional(finished),
                utterances = settled.Concat(pending), token_languages = tokenLanguages, audio_ms = Count(finished, "audio_ms"), billed_ms = Count(finished, "billed_ms") }
        })
    };

    private static int LengthWithout(string value, int characters)
    {
        var length = value.Length;
        while (characters-- > 0)
        {
            if (length == 0) throw new ClientFailure("Invalid AirCaps AI transcript edit.");
            if (char.IsLowSurrogate(value[--length]) && length > 0 && char.IsHighSurrogate(value[length - 1])) length--;
        }
        return length;
    }

    private static int PrefixLength(string value, int characters)
    {
        var length = 0;
        while (characters-- > 0 && length < value.Length)
            length += char.IsHighSurrogate(value[length]) && length + 1 < value.Length && char.IsLowSurrogate(value[length + 1]) ? 2 : 1;
        return length;
    }
    private static void CheckError(JsonElement frame)
    {
        if (Text(frame, "type") == "error") throw new ClientFailure("AirCaps AI rejected the microphone session.");
    }
    private static JsonElement? Optional(JsonElement value) => value.ValueKind == JsonValueKind.Undefined ? null : value;
    private static JsonElement Field(JsonElement frame, string name) => frame.ValueKind == JsonValueKind.Object && frame.TryGetProperty(name, out var field) ? field : default;
    private static string? Text(JsonElement frame, string name) => Field(frame, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    private static int? Count(JsonElement frame, string name) => Field(frame, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var count) && count >= 0 ? count : null;
    private static double? Number(JsonElement frame, string name) => Field(frame, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var number) && double.IsFinite(number) ? number : null;
}

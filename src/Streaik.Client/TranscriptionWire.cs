using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Streaik.Client;

public sealed record TranscriptSegment(string Text, double StartSecond, double EndSecond, string? Speaker = null);
public sealed record TranscriptionSource(double Offset, double End, JsonElement Result);
public sealed record Transcript(string Text, TranscriptSegment[] Segments, double? DurationInSeconds = null, string? Language = null)
{
    public string? SubtitleFormat { get; init; }
    public string? SubtitleText { get; init; }
    public JsonElement? Words { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Usage { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? ProviderMetadata { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? TranscriptionResponse { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TranscriptionSource>? SourceResponses { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public decimal? GatewayCost => GatewayAudioCost.Read(ProviderMetadata ?? default)
        ?? GatewayAudioCost.Read(TranscriptionWire.Property(TranscriptionResponse ?? default, "providerMetadata"));

    // Older entries may have the fields only in their retained response.
    public (JsonElement? Words, JsonElement? Usage) Details()
    {
        var result = TranscriptionResponse ?? default;
        var body = TranscriptionWire.Property(TranscriptionWire.Property(result, "response"), "body");
        return (Find("words", Words, JsonValueKind.Array), Find("usage", Usage, JsonValueKind.Object));

        JsonElement? Find(string field, JsonElement? saved, JsonValueKind kind)
        {
            if (saved is { } current && Matches(current)) return current;
            var value = TranscriptionWire.Property(result, field);
            if (Matches(value)) return value;
            value = TranscriptionWire.Property(body, field);
            return Matches(value) ? value : null;

            bool Matches(JsonElement element) => element.ValueKind == kind && (kind != JsonValueKind.Array || element.GetArrayLength() > 0);
        }
    }
}

internal static partial class TranscriptionWire
{
    private const int ResponseLimit = 8 * 1024 * 1024;

    internal static async Task<Transcript> ReadAsync(HttpResponseMessage response, TranscriptionRoute route, string? format,
        IProgress<string>? preview, CancellationToken token, string? model = null)
    {
        var mediaType = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
        var native = route == TranscriptionRoute.AudioTranscriptions;
        if (mediaType == "text/event-stream" && (native || route == TranscriptionRoute.ApiStream))
            return await ReadStreamAsync(await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false), native, preview, token, model).ConfigureAwait(false);
        if (route == TranscriptionRoute.ApiStream) throw new ClientFailure("The gateway did not return a transcription event stream.");
        await response.Content.LoadIntoBufferAsync(ResponseLimit, token).ConfigureAwait(false);
        if (mediaType == "application/json")
        {
            using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false), cancellationToken: token).ConfigureAwait(false);
            var item = document.RootElement;
            var transcript = Read(item, native, model);
            if (native) return transcript with { TranscriptionResponse = Result(transcript, model, DateTimeOffset.UtcNow, item) };
            var result = item.Deserialize<JsonObject>()!;
            if (result["response"] is JsonObject details) MediaResponseHeaders.RetainSafe(details);
            return transcript with { TranscriptionResponse = JsonSerializer.SerializeToElement(result) };
        }
        if (native && format is ("text" or "srt" or "vtt") && mediaType is ("text/plain" or "text/vtt" or "application/x-subrip" or "application/octet-stream"))
        {
            var raw = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            var transcript = format == "text" ? new Transcript(raw, []) : ReadSubtitles(raw, format);
            return transcript with { TranscriptionResponse = Result(transcript, model, DateTimeOffset.UtcNow, JsonSerializer.SerializeToElement(raw)) };
        }
        throw new ClientFailure("The gateway did not return a transcript.");
    }

    private static async Task<Transcript> ReadStreamAsync(Stream stream, bool native, IProgress<string>? preview, CancellationToken token, string? model)
    {
        var text = new StringBuilder();
        var metadata = new JsonObject { ["modelId"] = model, ["timestamp"] = DateTimeOffset.UtcNow };
        JsonNode warnings = new JsonArray();
        Transcript? kittenFinal = null;
        await foreach (var (name, data) in ServerEvents.ReadAsync(stream, "A transcription stream event is too large.", token).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            if (data.Trim() == "[DONE]" && kittenFinal is not null) return kittenFinal;
            if (data.Trim() == "[DONE]") break;
            if (name == "error") throw new ClientFailure("The transcription stream failed.");
            using var document = JsonDocument.Parse(data);
            var item = document.RootElement;
            var type = Text(item, "type") ?? name;
            switch (type)
            {
                case "error": throw new ClientFailure("The transcription stream failed.");
                case "stream-start" when Property(item, "warnings") is { ValueKind: JsonValueKind.Array } values:
                    warnings = values.Deserialize<JsonNode>()!;
                    break;
                case "response-metadata":
                    foreach (var field in item.EnumerateObject())
                        if (field.Name != "type") metadata[field.Name] = field.Value.Deserialize<JsonNode>();
                    break;
                case "finish" when !native:
                case "transcript.text.done" when native:
                    var fields = item.Deserialize<JsonObject>()!;
                    fields.Remove("type");
                    fields["segments"] ??= new JsonArray();
                    fields["warnings"] ??= warnings;
                    fields["response"] ??= metadata;
                    if (fields["response"] is JsonObject details) MediaResponseHeaders.RetainSafe(details);
                    var result = Read(item, native, model) with { TranscriptionResponse = JsonSerializer.SerializeToElement(fields) };
                    if (!native || model != "kittenml/kitten-asr-pro-enhanced") return result;
                    kittenFinal = result;
                    break;
                case "transcript-delta" or "transcript.text.delta" when Text(item, "delta") is { } delta:
                    Append(delta, separate: false);
                    break;
                case "transcript-final" when Text(item, "text") is { } final:
                    Append(final, separate: true);
                    break;
                case "transcript-partial" when preview is not null && Text(item, "text") is { } partial:
                    if (partial.Length > ResponseLimit - text.Length - 1) throw new ClientFailure("The transcript is too large.");
                    preview.Report(text.Length == 0 ? partial : $"{text} {partial}");
                    break;
            }
        }
        token.ThrowIfCancellationRequested();
        throw new ClientFailure("The transcription stream ended before a final transcript arrived.");

        void Append(string value, bool separate)
        {
            if (value.Length > ResponseLimit - text.Length - 1) throw new ClientFailure("The transcript is too large.");
            if (separate && text.Length > 0) text.Append(' ');
            text.Append(value);
            preview?.Report(text.ToString());
        }
    }

    private static Transcript Read(JsonElement item, bool native, string? model = null)
    {
        var provider = model?.Split('/', 2)[0];
        var text = Text(item, "text") ?? (provider == "kittenml" ? Text(item, "clean_text") : null)
            ?? throw new ClientFailure("The gateway returned an unreadable transcript.");
        var metadata = Property(item, "providerMetadata");
        var addis = Property(metadata, "addisai");
        var readAloud = native && model == "readaloudai/speech-to-text" ? item : Property(metadata, "readaloudai");
        var moses = Property(metadata, "moses");
        var pyai = native && model == "pyai/pyai-hear" ? item : Property(metadata, "pyai");
        var nativeWhissle = native && model?.StartsWith("whissle/", StringComparison.Ordinal) == true;
        var whissle = nativeWhissle ? item : Property(metadata, "whissle");
        var diarized = Property(whissle, "diarized").ValueKind == JsonValueKind.True;
        var scribe = Property(Property(addis, "response"), "data");
        var meetwave = Property(Property(metadata, "meetwave"), "transcript");
        var voiceLab = Property(metadata, "voicelab");
        var reson8 = Property(metadata, "reson8");
        var returnZero = Property(metadata, "returnzero");
        var aqua = native && provider == "aquavoice" ? item : Property(metadata, "aquavoice");
        var turns = Property(aqua, "turns");
        var providerSegments = turns.ValueKind == JsonValueKind.Array ? Segments(turns, true)
            : reson8.ValueKind == JsonValueKind.Object ? MillisecondSegments(Property(reson8, "segments"), "text", "start_ms", "duration_ms", "speaker_id")
            : returnZero.ValueKind == JsonValueKind.Object ? MillisecondSegments(Property(Property(returnZero, "results"), "utterances"), "msg", "start_at", "duration", "spk")
            : Property(voiceLab, "segments") is { ValueKind: JsonValueKind.Array } captions
            ? captions.EnumerateArray().Where(x => Number(x, "start_ms") != null && Number(x, "end_ms") != null)
                .Select(x => new TranscriptSegment(Text(x, "text") ?? "", Number(x, "start_ms")!.Value / 1000,
                    Number(x, "end_ms")!.Value / 1000, Text(x, "speaker"))).ToArray()
            : meetwave.ValueKind == JsonValueKind.Object ? Segments(Property(meetwave, "segments"), true)
            : whissle.ValueKind == JsonValueKind.Object ? Segments(Property(whissle, "segments"), diarized)
            : addis.ValueKind == JsonValueKind.Object ? AddisRealtime.Segments(Property(scribe, "segments"))
            : readAloud.ValueKind == JsonValueKind.Object && Property(readAloud, "speakers") is { ValueKind: JsonValueKind.Object } speakers
                ? Segments(Property(speakers, "utterances"), true)
            : readAloud.ValueKind == JsonValueKind.Object ? Segments(Property(readAloud, "segments"), true)
            : moses.ValueKind == JsonValueKind.Object ? Segments(Property(moses, "segments"), true)
            : native ? [] : Segments(Property(Property(metadata, "gladia"), "utterances"), true);
        if (!native && providerSegments.Length == 0) providerSegments = Segments(Property(Property(metadata, "openai"), "segments"), true);
        var google = Property(metadata, "google");
        if (!native && providerSegments.Length == 0) providerSegments = GoogleSegments(Property(google, "annotations"));
        return new(text, providerSegments.Length > 0 ? providerSegments : Segments(Property(item, "segments"), native && (!nativeWhissle || diarized)),
            Number(item, "duration") ?? Number(item, "durationInSeconds") ?? Number(whissle, "duration_seconds") ?? Number(readAloud, "audio_duration_secs")
                ?? Number(pyai, "duration_seconds"),
            Text(item, "language") ?? Text(readAloud, "language_code"))
        { Words = turns.ValueKind == JsonValueKind.Array ? JsonSerializer.SerializeToElement(turns.EnumerateArray()
              .Where(t => Property(t, "words").ValueKind == JsonValueKind.Array).SelectMany(t => Property(t, "words").EnumerateArray().Select(w =>
              {
                  var word = JsonNode.Parse(w.GetRawText())!.AsObject();
                  word["speaker"] = Text(t, "speaker");
                  return word;
              }))) : Property(item, "words") is { ValueKind: JsonValueKind.Array } words ? words.Clone() :
              Property(scribe, "words") is { ValueKind: JsonValueKind.Array } scribeWords ? scribeWords.Clone() :
              Property(readAloud, "words") is { ValueKind: JsonValueKind.Array } readAloudWords ? readAloudWords.Clone() :
              Property(moses, "words") is { ValueKind: JsonValueKind.Array } mosesWords ? mosesWords.Clone() :
              Property(pyai, "words") is { ValueKind: JsonValueKind.Array } pyaiWords ? pyaiWords.Clone() : null,
          Usage = Property(item, "usage") is { ValueKind: JsonValueKind.Object } usage ? usage.Clone() : null,
          ProviderMetadata = native && provider == "fourhz" ? JsonSerializer.SerializeToElement(new { fourhz = item }) :
              native && provider == "kittenml" ? JsonSerializer.SerializeToElement(new { kittenml = item }) :
              native && provider == "aquavoice" ? JsonSerializer.SerializeToElement(new { aquavoice = item }) :
              aqua.ValueKind == JsonValueKind.Object || reson8.ValueKind == JsonValueKind.Object || returnZero.ValueKind == JsonValueKind.Object ||
              Property(metadata, "fourhz").ValueKind == JsonValueKind.Object || Property(metadata, "kittenml").ValueKind == JsonValueKind.Object || voiceLab.ValueKind == JsonValueKind.Object || Property(metadata, "duudlaga").ValueKind == JsonValueKind.Object
              || meetwave.ValueKind == JsonValueKind.Object || addis.ValueKind == JsonValueKind.Object || Property(google, "annotations").ValueKind == JsonValueKind.Array
              || !native && (whissle.ValueKind == JsonValueKind.Object || readAloud.ValueKind == JsonValueKind.Object || moses.ValueKind == JsonValueKind.Object
                  || pyai.ValueKind == JsonValueKind.Object) ? metadata.Clone() :
              CostMetadata(GatewayAudioCost.Read(metadata) ?? (native && provider is not ("aiand" or "qevron" or "kittenml") && Property(item, "cost") is { ValueKind: JsonValueKind.Number } price
                  && price.TryGetDecimal(out var cost) && cost >= 0 ? cost : null)) };
    }

    internal static JsonElement? CostMetadata(decimal? cost) => cost is { } value ? JsonSerializer.SerializeToElement(new { gateway = new { cost = value } }) : null;

    private static readonly JsonSerializerOptions ResultJson = new(JsonSerializerDefaults.Web)
        { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    internal static JsonElement Result(Transcript transcript, string? model, DateTimeOffset timestamp, JsonElement? body = null) =>
        JsonSerializer.SerializeToElement(new { transcript.Text, transcript.Segments, transcript.Words, transcript.Usage, transcript.DurationInSeconds, transcript.Language,
            transcript.ProviderMetadata, warnings = Array.Empty<object>(), response = new { modelId = model, timestamp, body } }, ResultJson);

    private static TranscriptSegment[] GoogleSegments(JsonElement annotations)
    {
        if (annotations.ValueKind != JsonValueKind.Array) return [];
        return [.. annotations.EnumerateArray().Where(word => Text(word, "type") == "word_info")
            .Select(word => (Value: Text(word, "text"), Start: Offset(Text(word, "start_offset")), End: Offset(Text(word, "end_offset")), Speaker: Text(word, "speaker")))
            .Where(word => word.Value is not null && word.Start is not null && word.End >= word.Start)
            .Select(word => new TranscriptSegment(word.Value!, word.Start!.Value, word.End!.Value, word.Speaker))];

        static double? Offset(string? value) => value is not null && value.EndsWith('s') && double.TryParse(value.AsSpan(0, value.Length - 1),
            NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds) && double.IsFinite(seconds) ? seconds : null;
    }

    private static TranscriptSegment[] MillisecondSegments(JsonElement items, string text, string start, string duration, string speaker)
    {
        if (items.ValueKind != JsonValueKind.Array) return [];
        var segments = new List<TranscriptSegment>();
        foreach (var item in items.EnumerateArray())
            if (Text(item, text) is { } content && Number(item, start) is { } from && Number(item, duration) is { } length && from >= 0 && length >= 0)
                segments.Add(new(content, from / 1000, (from + length) / 1000, Number(item, speaker) is null ? null : Property(item, speaker).GetRawText()));
        return segments.ToArray();
    }

    private static TranscriptSegment[] Segments(JsonElement value, bool speaker)
    {
        if (value.ValueKind != JsonValueKind.Array) return [];
        var result = new List<TranscriptSegment>();
        foreach (var item in value.EnumerateArray())
            if (Text(item, "text") is { } text && (Number(item, "start") ?? Number(item, "startSecond")) is { } start
                && (Number(item, "end") ?? Number(item, "endSecond")) is { } end)
                result.Add(new(text, start, end, speaker ? Text(item, "speaker") ?? (Number(item, "speaker") is not null ? Property(item, "speaker").GetRawText() : null) : null));
        return result.ToArray();
    }

    private static Transcript ReadSubtitles(string raw, string format)
    {
        var segments = new List<TranscriptSegment>();
        using var lines = new StringReader(raw);
        while (lines.ReadLine() is { } line)
        {
            var match = Cue().Match(line);
            if (!match.Success || Seconds(match.Groups[1].Value) is not { } start || Seconds(match.Groups[2].Value) is not { } end) continue;
            var cue = new List<string>();
            while (lines.ReadLine() is { } content && !string.IsNullOrWhiteSpace(content)) cue.Add(content);
            segments.Add(new(string.Join(' ', cue), start, end));
        }
        return new(string.Join(' ', segments.Select(segment => segment.Text)), segments.ToArray()) { SubtitleFormat = format, SubtitleText = raw };
    }

    [GeneratedRegex(@"^([0-9:]+[.,][0-9]+)\s+-->\s+([0-9:]+[.,][0-9]+)", RegexOptions.CultureInvariant)]
    private static partial Regex Cue();

    private static double? Seconds(string time)
    {
        double seconds = 0;
        foreach (var part in time.Replace(',', '.').Split(':'))
        {
            if (!double.TryParse(part, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)) return null;
            seconds = seconds * 60 + value;
        }
        return double.IsFinite(seconds) ? seconds : null;
    }

    internal static JsonElement Property(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;
    private static string? Text(JsonElement value, string name) => Property(value, name) is { ValueKind: JsonValueKind.String } property ? property.GetString() : null;
    private static double? Number(JsonElement value, string name) => Property(value, name) is { ValueKind: JsonValueKind.Number } property
        && property.TryGetDouble(out var number) && double.IsFinite(number) ? number : null;
}

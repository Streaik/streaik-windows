using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Streaik.Client;

public sealed record TranscriptSegment(string Text, double StartSecond, double EndSecond, string? Speaker = null);
public sealed record Transcript(string Text, TranscriptSegment[] Segments, double? DurationInSeconds = null, string? Language = null)
{
    public string? SubtitleFormat { get; init; }
    public string? SubtitleText { get; init; }
    public JsonElement? Words { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? ProviderMetadata { get; init; }
}

internal static partial class TranscriptionWire
{
    private const int ResponseLimit = 8 * 1024 * 1024;

    internal static async Task<Transcript> ReadAsync(HttpResponseMessage response, TranscriptionRoute route, string? format,
        IProgress<string>? preview, CancellationToken token)
    {
        var mediaType = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
        var native = route == TranscriptionRoute.AudioTranscriptions;
        if (mediaType == "text/event-stream" && (native || route == TranscriptionRoute.ApiStream))
            return await ReadStreamAsync(await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false), native, preview, token).ConfigureAwait(false);
        if (route == TranscriptionRoute.ApiStream) throw new ClientFailure("The gateway did not return a transcription event stream.");
        await response.Content.LoadIntoBufferAsync(ResponseLimit, token).ConfigureAwait(false);
        if (mediaType == "application/json")
        {
            using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false), cancellationToken: token).ConfigureAwait(false);
            return Read(document.RootElement, native);
        }
        if (native && format is ("text" or "srt" or "vtt") && mediaType is ("text/plain" or "text/vtt" or "application/octet-stream"))
        {
            var raw = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            return format == "text" ? new(raw, []) : ReadSubtitles(raw, format);
        }
        throw new ClientFailure("The gateway did not return a transcript.");
    }

    private static async Task<Transcript> ReadStreamAsync(Stream stream, bool native, IProgress<string>? preview, CancellationToken token)
    {
        var text = new StringBuilder();
        await foreach (var (name, data) in ServerEvents.ReadAsync(stream, "A transcription stream event is too large.", token).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            if (data.Trim() == "[DONE]") break;
            if (name == "error") throw new ClientFailure("The transcription stream failed.");
            using var document = JsonDocument.Parse(data);
            var item = document.RootElement;
            var type = Text(item, "type") ?? name;
            switch (type)
            {
                case "error": throw new ClientFailure("The transcription stream failed.");
                case "finish" when !native:
                case "transcript.text.done" when native:
                    return Read(item, native);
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

    private static Transcript Read(JsonElement item, bool native)
    {
        var text = Text(item, "text") ?? throw new ClientFailure("The gateway returned an unreadable transcript.");
        var metadata = Property(item, "providerMetadata");
        var providerSegments = native ? [] : Segments(Property(Property(metadata, "gladia"), "utterances"), true);
        if (!native && providerSegments.Length == 0) providerSegments = Segments(Property(Property(metadata, "openai"), "segments"), true);
        var google = Property(metadata, "google");
        if (!native && providerSegments.Length == 0) providerSegments = GoogleSegments(Property(google, "annotations"));
        return new(text, providerSegments.Length > 0 ? providerSegments : Segments(Property(item, "segments"), native),
            Number(item, "duration") ?? Number(item, "durationInSeconds"), Text(item, "language"))
        { Words = Property(item, "words") is { ValueKind: JsonValueKind.Array } words ? words.Clone() : null,
          ProviderMetadata = Property(google, "annotations").ValueKind == JsonValueKind.Array ? metadata.Clone() : CostMetadata(Cost(metadata)) };
    }

    internal static decimal? Cost(JsonElement metadata) => Property(Property(metadata, "gateway"), "cost") is { ValueKind: JsonValueKind.Number } value
        && value.TryGetDecimal(out var cost) && cost >= 0 ? cost : null;

    internal static JsonElement? CostMetadata(decimal? cost) => cost is { } value ? JsonSerializer.SerializeToElement(new { gateway = new { cost = value } }) : null;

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

    private static JsonElement Property(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;
    private static string? Text(JsonElement value, string name) => Property(value, name) is { ValueKind: JsonValueKind.String } property ? property.GetString() : null;
    private static double? Number(JsonElement value, string name) => Property(value, name) is { ValueKind: JsonValueKind.Number } property
        && property.TryGetDouble(out var number) && double.IsFinite(number) ? number : null;
}

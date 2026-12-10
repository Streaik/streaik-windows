using System.Text.Json;
using System.Text.Json.Serialization;

namespace Streaik.Client;

[JsonConverter(typeof(DictationModeConverter))]
public enum DictationMode { Windows, Transcriptions, Off }

internal sealed class DictationModeConverter : JsonConverter<DictationMode>
{
    public override DictationMode Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        // Existing Windows profiles stored a boolean under the same key.
        if (reader.TokenType == JsonTokenType.False) return DictationMode.Off;
        if (reader.TokenType == JsonTokenType.String)
            return reader.GetString()?.ToLowerInvariant() switch
            {
                "transcriptions" => DictationMode.Transcriptions,
                "off" => DictationMode.Off,
                _ => DictationMode.Windows
            };
        reader.Skip();
        return DictationMode.Windows;
    }

    public override void Write(Utf8JsonWriter writer, DictationMode value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}

public static class Dictation
{
    public const TranscriptionRoute ComposerFileRoute = TranscriptionRoute.ApiStream;

    public static CatalogItem? ComposerModel(AppAgentEntry? agent, IEnumerable<CatalogItem> catalog)
    {
        if (agent is null) return null;
        var eligible = catalog.Where(model => model.SupportsRealtime() || ComposerFileRoute.SupportsFile(model)).ToArray();
        return AppAgentCatalog.PickModel(agent, eligible.Where(model => model.SupportsRealtime()))
            ?? AppAgentCatalog.PickModel(agent, eligible);
    }

    public static TranscriptionRoute RecordingRoute(TranscriptionRoute route) => route == TranscriptionRoute.ApiStream
        ? TranscriptionRoute.ApiTranscriptions : route;

    public static bool CanRecordFile(TranscriptionRoute route, CatalogItem? model) => model is not null
        && !model.SupportsRealtime() && RecordingRoute(route).SupportsFile(model);

    public static string Insert(string draft, int start, int length, string transcript, out int caret)
    {
        var text = transcript.Trim();
        caret = start;
        if (text.Length == 0) return draft;
        var end = start + length;
        var before = start > 0 && !char.IsWhiteSpace(draft[start - 1]) ? " " : "";
        var after = end < draft.Length && !char.IsWhiteSpace(draft[end]) && !char.IsPunctuation(draft[end]) ? " " : "";
        caret = start + before.Length + text.Length;
        return string.Concat(draft.AsSpan(0, start), before, text, (after + draft[end..]).AsSpan());
    }
}

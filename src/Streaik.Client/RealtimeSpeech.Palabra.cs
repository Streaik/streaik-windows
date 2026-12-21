using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Streaik.Client.RealtimeTranscriptionRequest;

namespace Streaik.Client;

internal sealed partial class RealtimeSpeechRequest
{
    private const string PalabraSocket = "wss://stream.palabra.ai/tts-api/v1/text-to-speech/stream";

    private JsonObject PalabraInit(JsonObject? options, JsonObject? voice)
    {
        if (_options.Speed is not (null or 1)) throw Unsupported("Speed");
        if (options?.Any(field => field.Key is not ("language" or "voice_options" or "deaccent_strength")) == true)
            throw Unsupported("A provider speech setting");
        var language = (ProviderText(options, "language") ?? _options.Language ?? "en").Trim().ToLowerInvariant();
        if (!Regex.IsMatch(language, @"\A(?:ar(?:-egyptian|-gulf|-levantine|-maghrebi)?|zh|cs|da|nl|en(?:-us|-gb)?|fi|fr(?:-ca|-eu)?|de|el|he|hi|hu|id|it|ja|ko|pl|pt(?:-eu|-la)?|ro|ru|sk|es(?:-eu|-la)?|sv|tr|uk|vi)\z"))
            throw Unsupported("Language");
        if (_voice.Trim().Length is 0 or > 256) throw Unsupported("Voice");
        var nativeVoice = (JsonObject?)voice?.DeepClone() ?? new();
        nativeVoice["voice_id"] = _voice.Trim();
        if ((voice?["deaccent_strength"] ?? options?["deaccent_strength"]) is { } deaccent)
        {
            if (deaccent is not JsonValue json || !TryProviderNumber(json, out var strength) || !double.IsFinite(strength) || strength is < 0 or > 1)
                throw Unsupported("Deaccent strength");
            nativeVoice["deaccent_strength"] = strength;
        }
        return new() { ["type"] = "init", ["language"] = language, ["voice_options"] = nativeVoice,
            ["output"] = new JsonObject { ["format"] = "pcm", ["sample_rate"] = _rate } };
    }

    private IEnumerable<JsonObject> PalabraInput()
    {
        for (var start = 0; start < _text.Length;)
        {
            var end = Math.Min(start + 4096, _text.Length);
            if (end < _text.Length && char.IsHighSurrogate(_text[end - 1]) && char.IsLowSurrogate(_text[end])) end--;
            yield return new() { ["type"] = "text", ["text"] = _text[start..end], ["generation_id"] = _context, ["is_eos"] = end == _text.Length };
            start = end;
        }
    }

    private bool ReadPalabraAudio(JsonElement data, Action<byte[]> append)
    {
        if (ReadString(data, "generation_id") != _context) return false;
        if (Field(data, "audio") is { ValueKind: JsonValueKind.String } encoded && !encoded.ValueEquals(""))
        {
            if (!encoded.TryGetBytesFromBase64(out var bytes) || bytes.Length % 2 != 0
                || Field(data, "size").ValueKind != JsonValueKind.Undefined && !IsInteger(data, "size", bytes.Length)) throw InvalidAudio();
            append(bytes);
        }
        return Field(data, "last_chunk").ValueKind == JsonValueKind.True;
    }
}

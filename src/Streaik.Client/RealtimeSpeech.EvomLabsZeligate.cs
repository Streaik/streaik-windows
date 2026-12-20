using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Streaik.Client.RealtimeTranscriptionRequest;

namespace Streaik.Client;

internal sealed partial class RealtimeSpeechRequest
{
    private const string EvomSocket = "wss://studio.evomlabs.com/ws/tts/stream";
    private string ZeliSocket => $"wss://voice.zeligate.com/v1/text-to-speech/{_voice}/stream-input";
    private readonly JsonObject? _evomStart;
    private readonly JsonObject? _zeliOpening;

    private JsonObject TokenOptions(JsonObject fields) => new()
    {
        ["sessionConfig"] = new JsonObject { ["providerOptions"] = new JsonObject { [Provider] = fields } }
    };

    private JsonObject EvomTokenOptions()
    {
        var fields = new JsonObject { ["text_length"] = _text.Length };
        if (_voice.Length > 0) fields["voice_id"] = _voice;
        return fields;
    }

    private JsonObject ConfigureEvom(JsonObject? options)
    {
        if (_text.Length > 10000) throw Unsupported("Text over 10,000 characters");
        if (_options.StreamFormat is not null || options?.Any(field => field.Key is not ("voice_id" or "language" or "speed")) == true)
            throw Unsupported("A provider speech setting");
        if (_voice.Length > 256 || _voice.Any(char.IsControl) || _voice.Length > 0 && string.IsNullOrWhiteSpace(_voice)) throw Unsupported("The selected voice");
        var language = ProviderText(options, "language") ?? _options.Language;
        if (language is { Length: > 128 } || language is not null && string.IsNullOrWhiteSpace(language)) throw Unsupported("Language");
        double? speed = _options.Speed;
        if (options?["speed"] is { } rawSpeed)
        {
            if (rawSpeed is not JsonValue json || !TryProviderNumber(json, out var value)) throw Unsupported("Speed");
            speed = value;
        }
        if (speed is { } pace && (!double.IsFinite(pace) || pace is < 0.5 or > 1.5)) throw Unsupported("Speed");
        var start = new JsonObject { ["type"] = "start", ["text"] = _text };
        if (language is not null) start["language"] = language;
        if (speed is not null) start["speed"] = speed;
        return start;
    }

    private JsonObject ConfigureZeligate(JsonObject? options)
    {
        if (_options.Language is not null || _options.StreamFormat is not null) throw Unsupported("The selected Zeligate settings");
        if (!Regex.IsMatch(_voice, @"\A[A-Za-z0-9_-]{1,128}\z", RegexOptions.CultureInvariant)) throw Unsupported("The selected voice");
        if (options?.Any(field => field.Key is not ("voice_id" or "voice_settings" or "generation_config")) == true
            || options?["voice_settings"] is not (null or JsonObject) || options?["generation_config"] is not (null or JsonObject))
            throw Unsupported("A provider speech setting");
        var settings = options?["voice_settings"]?.DeepClone() as JsonObject;
        if (_options.Speed is { } speed)
        {
            if (!double.IsFinite(speed) || speed <= 0) throw Unsupported("Speed");
            (settings ??= new())["speed"] ??= speed;
        }
        var opening = new JsonObject { ["text"] = " " };
        if (settings is not null) opening["voice_settings"] = settings;
        if (options?["generation_config"] is { } config) opening["generation_config"] = config.DeepClone();
        return opening;
    }

    private static bool ReadZeliFrame(JsonElement data, ref byte? pending, Action<byte[]> append)
    {
        var final = Field(data, "isFinal").ValueKind == JsonValueKind.True;
        var encoded = Field(data, "audio");
        if (Field(data, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
            || Field(data, "detail").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)) throw InvalidAudio();
        if (encoded.ValueKind == JsonValueKind.String && encoded.TryGetBytesFromBase64(out var audio) && audio.Length > 0)
        {
            if (pending is { } previous)
            {
                var joined = new byte[audio.Length + 1];
                joined[0] = previous;
                audio.CopyTo(joined, 1);
                audio = joined;
            }
            pending = audio.Length % 2 == 0 ? null : audio[^1];
            append(pending is null ? audio : audio[..^1]);
        }
        else if (!final || encoded.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)) throw InvalidAudio();
        if (final && pending is not null) throw InvalidAudio();
        return final;
    }

    private static bool IsInteger(JsonElement data, string name, int expected)
        => Field(data, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) && number == expected;

    private static bool TryProviderNumber(JsonValue value, out double result)
    {
        if (value.TryGetValue(out result)) return true;
        if (!value.TryGetValue<int>(out var integer)) return false;
        result = integer;
        return true;
    }

    private static string? ProviderText(JsonObject? options, string name) => options?[name] is not { } entry ? null
        : entry is JsonValue value && value.TryGetValue<string>(out var text) ? text : throw Unsupported(name);
}

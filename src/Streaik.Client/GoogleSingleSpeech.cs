using System.Text.Json.Nodes;

namespace Streaik.Client;

public sealed record GoogleSingleSpeech(string? Voice = null, string? Language = null)
{
    public GoogleSingleSpeech Normalized() => new(SpeechOptions.Limit(Voice, 200), SpeechOptions.Limit(Language, 35));

    internal JsonArray? SpeechConfig(string? fallbackVoice = null)
    {
        var (voice, language) = Normalized();
        if (voice is null && language is null) return null;
        var options = new JsonObject();
        if ((voice ?? fallbackVoice) is { } selected) options["voice"] = selected;
        if (language is not null) options["language"] = language;
        return new(options);
    }
}

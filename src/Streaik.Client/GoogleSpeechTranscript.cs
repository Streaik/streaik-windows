using System.Text.Json;
using System.Text.Json.Nodes;

namespace Streaik.Client;

public sealed record GoogleSpeechSpeaker(string Speaker, string Voice);

public sealed record GoogleSpeechTranscript(IReadOnlyList<string> Speakers, string? FirstTurn)
{
    public string? SpokenText { get; init; }

    public static IReadOnlyList<string> Voices { get; } = Array.AsReadOnly(new[] {
        "Zephyr", "Puck", "Charon", "Kore", "Fenrir", "Leda", "Orus", "Aoede", "Callirrhoe", "Autonoe",
        "Enceladus", "Iapetus", "Umbriel", "Algieba", "Despina", "Erinome", "Algenib", "Rasalgethi", "Laomedeia", "Achernar",
        "Alnilam", "Schedar", "Gacrux", "Pulcherrima", "Achird", "Zubenelgenubi", "Vindemiatrix", "Sadachbia", "Sadaltager", "Sulafat"
    });

    public static GoogleSpeechTranscript? Parse(string text)
    {
        if (!text.AsSpan().TrimStart().StartsWith("[", StringComparison.Ordinal)) return null;
        try
        {
            using var document = JsonDocument.Parse(text);
            var input = document.RootElement;
            if (input.ValueKind != JsonValueKind.Array || input.GetArrayLength() != 1 ||
                !HasOnly(input[0], "type", "content") || Text(input[0], "type") != "user_input" ||
                Property(input[0], "content") is not { ValueKind: JsonValueKind.Array } turns) return null;
            var names = new List<string>(2);
            var spokenTurns = new List<string>();
            foreach (var turn in turns.EnumerateArray())
            {
                if (!HasOnly(turn, "type", "text", "annotations") || Text(turn, "type") != "text" || Text(turn, "text") is not { } spoken ||
                    Property(turn, "annotations") is not { ValueKind: JsonValueKind.Array } annotations || annotations.GetArrayLength() != 1) return null;
                var annotation = annotations[0];
                if (!HasOnly(annotation, "type", "speaker", "style") || Text(annotation, "type") != "speech_metadata" ||
                    Text(annotation, "speaker") is not { } speaker || Property(annotation, "style").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.String)) return null;
                if (!names.Contains(speaker, StringComparer.Ordinal)) names.Add(speaker);
                if (names.Count > 2) return null;
                spokenTurns.Add(spoken);
            }
            return new(names, spokenTurns.FirstOrDefault()) { SpokenText = string.Join('\n', spokenTurns) };
        }
        catch (JsonException) { return null; }
    }

    internal JsonObject Options(string provider, IReadOnlyList<GoogleSpeechSpeaker> speakers)
    {
        if (provider != "google") throw new ClientFailure("Choose a Google speech model for this transcript.");
        if (Speakers.Count != 2) throw new ClientFailure("The transcript must contain turns for two speakers.");
        if (speakers.Count != 2 || !Speakers.All(name => speakers.Any(row => row.Speaker == name)))
            throw new ClientFailure("In Google speech settings, assign a voice to each speaker using the exact names in the transcript.");
        return new() { ["generation_config"] = new JsonObject { ["speech_config"] = new JsonObject {
            ["speakers"] = new JsonArray(speakers.Select(row => (JsonNode)new JsonObject { ["speaker"] = row.Speaker, ["voice"] = row.Voice }).ToArray())
        } } };
    }

    private static bool HasOnly(JsonElement value, params string[] keys) => value.ValueKind == JsonValueKind.Object &&
        value.EnumerateObject().All(property => keys.Contains(property.Name));
    private static JsonElement Property(JsonElement value, string key) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var found) ? found : default;
    private static string? Text(JsonElement value, string key) => Property(value, key) is { ValueKind: JsonValueKind.String } found &&
        !string.IsNullOrWhiteSpace(found.GetString()) ? found.GetString() : null;
}

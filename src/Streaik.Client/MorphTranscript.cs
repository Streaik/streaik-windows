using System.Text.Json;
using static Streaik.Client.RealtimeTranscriptionRequest;

namespace Streaik.Client;

// Morph's OpenAI-compatible events allow multiple in-flight dictation results.
internal sealed class MorphTranscript(bool manual)
{
    private sealed record Turn(string Partial = "", string? Final = null, JsonElement? Usage = null);
    private readonly object gate = new();
    private readonly OrderedDictionary<string, Turn> turns = new(StringComparer.Ordinal);
    private readonly HashSet<string> pending = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool ending, awaitingCommit, failed;
    internal Task Drained => drained.Task;

    internal void BeginDrain()
    {
        lock (gate)
        {
            ending = true;
            awaitingCommit = manual;
            CompleteDrain();
        }
    }

    internal static bool IsTurnError(JsonElement root) => ReadString(root, "type") switch
    {
        "conversation.item.input_audio_transcription.failed" => ReadString(root, "item_id") is { Length: > 0 },
        "error" => ReadString(Field(root, "error"), "code") is "input_audio_buffer_commit_empty" or "rate_limit_exceeded" or "audio_too_long",
        _ => false
    };

    internal void Receive(JsonElement root, IProgress<RealtimeTranscriptionUpdate>? preview)
    {
        var type = ReadString(root, "type");
        lock (gate)
        {
            if (type == "error")
            {
                awaitingCommit = false;
                failed |= ReadString(Field(root, "error"), "code") != "input_audio_buffer_commit_empty";
            }
            else if (ReadString(root, "item_id") is { Length: > 0 } id)
            {
                var turn = turns.TryGetValue(id, out var previous) ? previous : new();
                switch (type)
                {
                    case "input_audio_buffer.committed":
                        awaitingCommit = false;
                        if (turn.Final is null) pending.Add(id);
                        turns.TryAdd(id, turn);
                        break;
                    case "conversation.item.input_audio_transcription.delta" when turn.Final is null:
                        var delta = ReadString(root, "delta") ?? "";
                        if (turn.Partial.Length + delta.Length > 2_000_000) throw new ClientFailure("The transcript is too large.");
                        turns[id] = turn with { Partial = turn.Partial + delta };
                        break;
                    case "conversation.item.input_audio_transcription.completed":
                        turns[id] = new(Final: ReadString(root, "transcript") ?? "",
                            Usage: Field(root, "usage") is { ValueKind: JsonValueKind.Object } usage ? usage.Clone() : null);
                        pending.Remove(id);
                        break;
                    case "conversation.item.input_audio_transcription.failed":
                        turns.Remove(id);
                        pending.Remove(id);
                        failed = true;
                        break;
                    default: return;
                }
            }
            else return;
            if (preview is not null) preview.Report(new(Snapshot(), string.Join(' ', turns.Values.Select(turn => turn.Partial.Trim()).Where(text => text.Length > 0))));
            CompleteDrain();
        }
    }

    internal Transcript Result()
    {
        lock (gate)
        {
            if (failed && !turns.Values.Any(turn => turn.Final is not null)) throw new ClientFailure("Morph could not transcribe the microphone segment.");
            return Snapshot();
        }
    }

    private void CompleteDrain()
    {
        if (ending && !awaitingCommit && pending.Count == 0) drained.TrySetResult();
    }

    private Transcript Snapshot()
    {
        var usage = turns.Where(pair => pair.Value.Usage is not null)
            .Select(pair => new { item_id = pair.Key, usage = pair.Value.Usage }).ToArray();
        return new(string.Join(' ', turns.Values.Select(turn => turn.Final?.Trim()).Where(text => !string.IsNullOrEmpty(text))), [])
        {
            ProviderMetadata = usage.Length > 0 ? JsonSerializer.SerializeToElement(new { morph = new { turns = usage } }) : null
        };
    }
}

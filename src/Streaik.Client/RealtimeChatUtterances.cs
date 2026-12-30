using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using static Streaik.Client.RealtimeTranscriptionRequest;

namespace Streaik.Client;

internal sealed class RealtimeChatUtterances(string provider, IProgress<string> turns)
{
    private readonly Queue<string> committed = new();
    private readonly HashSet<string> pending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> finals = new(StringComparer.Ordinal);
    private readonly Queue<string> recent = new();
    private readonly HashSet<string> completed = new(StringComparer.Ordinal);
    private readonly StringBuilder google = new();
    private const int MaxUtterance = 16_000;

    internal void Receive(JsonElement root)
    {
        if (provider == "google")
        {
            var content = Field(root, "serverContent");
            if (ReadString(Field(content, "inputTranscription"), "text")?.Trim() is { Length: > 0 } fragment && google.Length < MaxUtterance)
            {
                if (google.Length > 0) google.Append(' ');
                google.Append(fragment.AsSpan(0, Math.Min(fragment.Length, MaxUtterance - google.Length)));
            }
            if (Field(content, "turnComplete").ValueKind == JsonValueKind.True)
            {
                Publish(google.ToString());
                google.Clear();
            }
            return;
        }

        if (ReadString(root, "item_id") is not { Length: > 0 } id) return;
        if (ReadString(root, "type") == "input_audio_buffer.committed")
        {
            if (pending.Contains(id) || completed.Contains(id)) return;
            if (pending.Count >= 64) throw new ClientFailure("The transcriber could not keep up with speech.");
            pending.Add(id);
            committed.Enqueue(id);
        }
        else if ((ReadString(root, "type") == "conversation.item.input_audio_transcription.completed"
            || provider == "morph" && ReadString(root, "type") == "conversation.item.input_audio_transcription.failed") && pending.Contains(id))
        {
            var text = ReadString(root, "transcript") ?? "";
            finals.TryAdd(id, text[..Math.Min(text.Length, MaxUtterance)]);
            while (committed.TryPeek(out var next) && finals.Remove(next, out var final))
            {
                committed.Dequeue();
                pending.Remove(next);
                completed.Add(next);
                recent.Enqueue(next);
                if (recent.Count > 256) completed.Remove(recent.Dequeue());
                Publish(final);
            }
        }
    }

    private void Publish(string value)
    {
        if (value.Trim() is { Length: > 0 } text) turns.Report(text);
    }
}

// OpenAI's transcription socket uses explicit commits. The standalone dictation
// flow commits on stop; chat needs a silence boundary while capture stays open.
internal sealed class OpenAIChatAudio(int sampleRate = 24000, int quietMs = 650, int? maxMs = 20000, Action? onSpeech = null)
{
    private readonly int bytesPerMillisecond = sampleRate * 2 / 1000;
    private readonly Queue<byte[]> preroll = new();
    private int bytes, buffered, loud, quiet;

    internal async Task PushAsync(ReadOnlyMemory<byte> frame, Func<ReadOnlyMemory<byte>, ValueTask> send, Func<ValueTask> commit)
    {
        var speaking = IsSpeech(frame.Span);
        if (speaking) onSpeech?.Invoke();
        if (bytes == 0)
        {
            preroll.Enqueue(frame.ToArray());
            buffered += frame.Length;
            while (buffered > 320 * bytesPerMillisecond && preroll.Count > 1) buffered -= preroll.Dequeue().Length;
            loud = speaking ? loud + frame.Length : 0;
            if (loud < 100 * bytesPerMillisecond) return;
            bytes = buffered;
            while (preroll.TryDequeue(out var chunk)) await send(chunk).ConfigureAwait(false);
            buffered = loud = 0;
        }
        else
        {
            await send(frame).ConfigureAwait(false);
            bytes += frame.Length;
            quiet = speaking ? 0 : quiet + frame.Length;
            if (quiet < quietMs * bytesPerMillisecond && (maxMs == null || bytes < maxMs * bytesPerMillisecond)) return;
            await commit().ConfigureAwait(false);
            bytes = quiet = 0;
        }
    }

    private static bool IsSpeech(ReadOnlySpan<byte> frame)
    {
        double power = 0;
        for (var i = 0; i < frame.Length; i += 2)
        {
            var sample = BinaryPrimitives.ReadInt16LittleEndian(frame[i..]) / 32768.0;
            power += sample * sample;
        }
        return power > 0.025 * 0.025 * (frame.Length / 2);
    }
}

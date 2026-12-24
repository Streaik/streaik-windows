using System.Buffers.Binary;

namespace Streaik.Client;

public sealed class OmnioAudio(int sampleRate)
{
    private readonly object gate = new();
    private readonly SortedDictionary<int, Output> outputs = [];
    private readonly Queue<Position> final = new();
    private int queued;

    internal record struct Position(int Index, double Seconds, bool Done, bool Cancelled);
    private sealed class Output
    {
        public Queue<byte[]> Chunks { get; } = new();
        public int Offset, Played, Reported, Fade;
        public bool Ended, Cancelled;
    }

    public int SampleRate { get; } = sampleRate;

    internal void Start(int index)
    {
        lock (gate)
        {
            if (outputs.Count >= 64) throw new ClientFailure("Too many queued Omnio outputs.");
            outputs.Add(index, new());
        }
    }

    internal void Add(int index, byte[] pcm)
    {
        if ((pcm.Length & 1) != 0) throw new ClientFailure("Omnio returned invalid PCM audio.");
        lock (gate)
        {
            if (pcm.Length == 0 || !outputs.TryGetValue(index, out var output) || output.Ended || output.Cancelled) return;
            if (queued + pcm.Length > 30 * SampleRate) throw new ClientFailure("Omnio playback could not keep up.");
            output.Chunks.Enqueue(pcm);
            queued += pcm.Length;
        }
    }

    internal void End(int index)
    {
        lock (gate)
        {
            if (!outputs.TryGetValue(index, out var output)) return;
            output.Ended = true;
            if (output.Chunks.Count == 0) Complete(index, output);
        }
    }

    // Full-duplex streams have no explicit interruption event. Prefer current audio to stale queued speech.
    internal void AddLatest(int index, byte[] pcm, int bytes)
    {
        if ((pcm.Length & 1) != 0) throw new ClientFailure("The provider returned invalid PCM audio.");
        lock (gate)
        {
            if (pcm.Length == 0 || !outputs.TryGetValue(index, out var output) || output.Ended || output.Cancelled) return;
            if (pcm.Length > bytes) pcm = pcm[^bytes..];
            while (queued + pcm.Length > bytes && output.Chunks.TryDequeue(out var old))
            {
                queued -= old.Length - output.Offset;
                output.Offset = 0;
            }
            output.Chunks.Enqueue(pcm);
            queued += pcm.Length;
        }
    }

    internal void Cancel(int index)
    {
        lock (gate) if (outputs.TryGetValue(index, out var output)) Cancel(index, output);
    }

    internal void Clear(int index)
    {
        lock (gate) if (outputs.TryGetValue(index, out var output))
        {
            queued -= output.Chunks.Sum(chunk => chunk.Length) - output.Offset;
            output.Chunks.Clear();
            output.Offset = 0;
        }
    }

    internal void Drop(int index)
    {
        lock (gate) if (outputs.TryGetValue(index, out var output))
        {
            output.Cancelled = true;
            Complete(index, output);
        }
    }

    internal void Stop()
    {
        lock (gate) foreach (var (index, output) in outputs.ToArray()) Cancel(index, output);
    }

    private void Cancel(int index, Output output)
    {
        if (output.Cancelled) return;
        output.Cancelled = true;
        if (output.Played > 0 && output.Chunks.Count != 0) output.Fade = SampleRate / 50;
        else Complete(index, output);
    }

    private void Complete(int index, Output output)
    {
        queued -= output.Chunks.Sum(chunk => chunk.Length) - output.Offset;
        outputs.Remove(index);
        final.Enqueue(new(index, (double)output.Played / SampleRate, true, output.Cancelled));
    }

    /// <summary>Supplies one quantum to the audio device and advances only samples actually consumed for each output.</summary>
    public void Render(Span<float> destination)
    {
        destination.Clear();
        lock (gate)
        {
            while (!destination.IsEmpty && outputs.Count > 0)
            {
                var (index, output) = outputs.First();
                if (!output.Chunks.TryPeek(out var bytes)) break;
                var samples = Math.Min(destination.Length, (bytes.Length - output.Offset) / 2);
                if (output.Cancelled) samples = Math.Min(samples, output.Fade);
                for (var i = 0; i < samples; i++)
                {
                    var sample = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(output.Offset + 2 * i, 2)) / 32768f;
                    destination[i] = output.Cancelled ? sample * ((float)--output.Fade / (SampleRate / 50)) : sample;
                }
                output.Played += samples;
                output.Offset += 2 * samples;
                queued -= 2 * samples;
                destination = destination[samples..];
                if (output.Offset == bytes.Length) { output.Chunks.Dequeue(); output.Offset = 0; }
                if (output.Cancelled && (output.Fade == 0 || output.Chunks.Count == 0) || output.Ended && output.Chunks.Count == 0)
                    Complete(index, output);
            }
        }
    }

    internal (Position[] Updates, bool Idle) Drain(bool progress)
    {
        lock (gate)
        {
            var updates = final.ToList(); final.Clear();
            if (progress)
                foreach (var (index, output) in outputs)
                    if (output.Played != output.Reported)
                    {
                        output.Reported = output.Played;
                        updates.Add(new(index, (double)output.Played / SampleRate, false, output.Cancelled));
                    }
            return ([.. updates], outputs.Count == 0);
        }
    }
}

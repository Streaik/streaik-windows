using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Streaik.Client;
using Windows.Media;
using Windows.Media.Audio;
using Windows.Media.Capture;
using Windows.Media.MediaProperties;
using Windows.Media.Render;
using WinRT;

namespace Streaik.Windows;

internal sealed class WindowsMicrophone : IPcmAudioSource
{
    // Parity is the mute state. A change also invalidates audio already queued by the capture callback.
    private int muteVersion;
    private int playbackMuteVersion;
    internal int CaptureVersion => Volatile.Read(ref muteVersion) + Volatile.Read(ref playbackMuteVersion);
    internal bool PlaybackMuted
    {
        get => (Volatile.Read(ref playbackMuteVersion) & 1) != 0;
        set { if (value != PlaybackMuted) Interlocked.Increment(ref playbackMuteVersion); }
    }

    internal bool IsMuted
    {
        get => (Volatile.Read(ref muteVersion) & 1) != 0;
        set { if (value != IsMuted) Interlocked.Increment(ref muteVersion); }
    }

    internal void SilenceStaleFrame(int version, Span<byte> pcm)
    {
        if (version != CaptureVersion) pcm.Clear();
    }

    public async ValueTask<IPcmAudioCapture> StartAsync(int sampleRate, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        cancellationToken.ThrowIfCancellationRequested();
        AudioGraph? graph = null;
        AudioDeviceInputNode? input = null;
        AudioFrameOutputNode? output = null;
        try
        {
            var created = await AudioGraph.CreateAsync(GraphSettings(sampleRate)).AsTask(cancellationToken).ConfigureAwait(false);
            if (created.Status != AudioGraphCreationStatus.Success) throw new IOException("Could not create the microphone audio graph.");
            graph = created.Graph;
            if (graph.EncodingProperties.SampleRate != (uint)sampleRate || graph.EncodingProperties.ChannelCount != 1)
                throw new IOException("The microphone audio graph could not provide the requested mono sample rate.");
            var device = await graph.CreateDeviceInputNodeAsync(MediaCategory.Speech, graph.EncodingProperties).AsTask(cancellationToken).ConfigureAwait(false);
            if (device.Status != AudioDeviceNodeCreationStatus.Success) throw new IOException("Could not open the microphone.");
            input = device.DeviceInputNode;
            // Connected nodes use the graph's mono float format. Convert to PCM16 when reading each frame.
            output = graph.CreateFrameOutputNode();
            input.AddOutgoingConnection(output);
            cancellationToken.ThrowIfCancellationRequested();
            var capture = new Capture(this, graph, input, output);
            try { graph.Start(); }
            catch { await capture.DisposeAsync().ConfigureAwait(false); graph = null; input = null; output = null; throw; }
            graph = null;
            input = null;
            output = null;
            return capture;
        }
        finally
        {
            output?.Dispose();
            input?.Dispose();
            graph?.Dispose();
        }
    }

    internal static AudioGraphSettings GraphSettings(int sampleRate)
    {
        var format = AudioEncodingProperties.CreatePcm((uint)sampleRate, 1, 32);
        format.Subtype = MediaEncodingSubtypes.Float;
        return new(AudioRenderCategory.Speech) { EncodingProperties = format };
    }

    private sealed class Capture : IPcmAudioCapture
    {
        private static readonly Guid MemoryBufferByteAccess = new("5B0D3235-4DBA-4D44-865E-8F1D0E4FD04D");
        private readonly WindowsMicrophone owner;
        private readonly AudioGraph graph;
        private readonly AudioDeviceInputNode input;
        private readonly AudioFrameOutputNode output;
        private readonly object gate = new();
        private readonly Channel<(int Version, byte[] Bytes)> frames = Channel.CreateBounded<(int, byte[])>(new BoundedChannelOptions(64) { SingleReader = true });
        private int stopped;
        private bool disposed;

        internal Capture(WindowsMicrophone owner, AudioGraph graph, AudioDeviceInputNode input, AudioFrameOutputNode output)
        {
            this.owner = owner;
            this.graph = graph;
            this.input = input;
            this.output = output;
            graph.QuantumStarted += OnQuantum;
            graph.UnrecoverableErrorOccurred += OnError;
        }

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (var (version, bytes) in frames.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                owner.SilenceStaleFrame(version, bytes);
                yield return bytes;
            }
        }

        public void Stop()
        {
            lock (gate)
            {
                if (disposed || Interlocked.Exchange(ref stopped, 1) != 0) return;
                try { graph.Stop(); }
                catch (Exception error) when (error is COMException or InvalidOperationException)
                { frames.Writer.TryComplete(new IOException("The microphone could not stop cleanly.")); }
                frames.Writer.TryComplete();
            }
        }

        public ValueTask DisposeAsync()
        {
            lock (gate)
            {
                if (disposed) return ValueTask.CompletedTask;
                Stop();
                disposed = true;
                graph.QuantumStarted -= OnQuantum;
                graph.UnrecoverableErrorOccurred -= OnError;
                output.Dispose();
                input.Dispose();
                graph.Dispose();
            }
            return ValueTask.CompletedTask;
        }

        private void OnQuantum(AudioGraph _, object args)
        {
            if (Volatile.Read(ref stopped) != 0) return;
            var version = owner.CaptureVersion;
            try
            {
                using var frame = output.GetFrame();
                using var buffer = frame.LockBuffer(AudioBufferAccessMode.Read);
                if (buffer.Length == 0) return;
                if (buffer.Length > 256_000 || buffer.Length % sizeof(float) != 0) throw new IOException("Invalid microphone frame.");
                byte[] bytes;
                // Keep the PCM clock and the provider connection running, without encoding muted samples.
                if (owner.IsMuted || owner.PlaybackMuted) bytes = new byte[buffer.Length / 2];
                else
                {
                    using var reference = buffer.CreateReference();
                    bytes = EncodePcm16(reference, buffer.Length);
                }
                if (!frames.Writer.TryWrite((version, bytes)) && Volatile.Read(ref stopped) == 0)
                    frames.Writer.TryComplete(new IOException("The microphone stream could not keep up."));
            }
            catch (Exception error) when (error is COMException or InvalidOperationException or IOException)
            {
                frames.Writer.TryComplete(new IOException("The microphone stopped unexpectedly."));
            }
        }

        private void OnError(AudioGraph _, AudioGraphUnrecoverableErrorOccurredEventArgs args) =>
            frames.Writer.TryComplete(new IOException("The microphone stopped unexpectedly."));

        private static unsafe byte[] EncodePcm16(global::Windows.Foundation.IMemoryBufferReference reference, uint length)
        {
            // IMemoryBufferByteAccess is the native IUnknown interface behind the WinRT buffer reference.
            using var access = ((IWinRTObject)reference).NativeObject.As(MemoryBufferByteAccess);
            var self = access.ThisPtr;
            var getBuffer = (delegate* unmanaged[Stdcall]<nint, out nint, out uint, int>)(*(nint**)self)[3];
            Marshal.ThrowExceptionForHR(getBuffer(self, out var data, out var capacity));
            if (data == 0 || length > capacity || length > 256_000 || length % sizeof(float) != 0) throw new IOException("Invalid microphone frame.");
            var samples = new ReadOnlySpan<float>((void*)data, (int)(length / sizeof(float)));
            var bytes = new byte[samples.Length * sizeof(short)];
            for (var i = 0; i < samples.Length; i++)
            {
                var sample = float.IsFinite(samples[i]) ? Math.Clamp(samples[i], -1f, 1f) : 0;
                var pcm = (short)Math.Clamp((int)MathF.Round(sample * 32768), short.MinValue, short.MaxValue);
                BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * sizeof(short)), pcm);
            }
            return bytes;
        }
    }
}

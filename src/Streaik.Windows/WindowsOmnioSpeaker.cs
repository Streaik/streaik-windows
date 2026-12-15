using System.Runtime.InteropServices;
using Streaik.Client;
using Windows.Media;
using Windows.Media.Audio;
using WinRT;

namespace Streaik.Windows;

internal sealed class WindowsOmnioSpeaker(AudioGraph graph, AudioFrameInputNode input, AudioDeviceOutputNode output, OmnioAudio audio) : IDisposable
{
    private static readonly Guid MemoryBufferByteAccess = new("5B0D3235-4DBA-4D44-865E-8F1D0E4FD04D");
    private readonly TaskCompletionSource failed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task Failed => failed.Task;

    internal static async Task<WindowsOmnioSpeaker> StartAsync(OmnioAudio audio, CancellationToken token)
    {
        var created = await AudioGraph.CreateAsync(WindowsMicrophone.GraphSettings(audio.SampleRate)).AsTask(token);
        if (created.Status != AudioGraphCreationStatus.Success) throw new IOException("Could not create the Omnio audio graph.");
        var graph = created.Graph;
        AudioDeviceOutputNode? device = null;
        AudioFrameInputNode? input = null;
        try
        {
            var opened = await graph.CreateDeviceOutputNodeAsync().AsTask(token);
            if (opened.Status != AudioDeviceNodeCreationStatus.Success) throw new IOException("Could not open Omnio audio output.");
            device = opened.DeviceOutputNode;
            input = graph.CreateFrameInputNode(graph.EncodingProperties);
            input.AddOutgoingConnection(device);
            var speaker = new WindowsOmnioSpeaker(graph, input, device, audio);
            input.QuantumStarted += speaker.Write;
            input.AudioFrameCompleted += OnFrameCompleted;
            graph.UnrecoverableErrorOccurred += speaker.OnError;
            graph.Start();
            return speaker;
        }
        catch { input?.Dispose(); device?.Dispose(); graph.Dispose(); throw; }
    }

    private void OnError(AudioGraph sender, AudioGraphUnrecoverableErrorOccurredEventArgs args) => failed.TrySetResult();
    private static void OnFrameCompleted(AudioFrameInputNode sender, AudioFrameCompletedEventArgs args) => args.Frame.Dispose();

    private unsafe void Write(AudioFrameInputNode sender, FrameInputNodeQuantumStartedEventArgs args)
    {
        if (args.RequiredSamples <= 0 || args.RequiredSamples > 32_000 || failed.Task.IsCompleted) return;
        var length = (uint)args.RequiredSamples * sizeof(float);
        AudioFrame? frame = null;
        try
        {
            frame = new AudioFrame(length);
            using (var buffer = frame.LockBuffer(AudioBufferAccessMode.Write))
            using (var reference = buffer.CreateReference())
            using (var access = ((IWinRTObject)reference).NativeObject.As(MemoryBufferByteAccess))
            {
                var self = access.ThisPtr;
                var getBuffer = (delegate* unmanaged[Stdcall]<nint, out nint, out uint, int>)(*(nint**)self)[3];
                Marshal.ThrowExceptionForHR(getBuffer(self, out var data, out var capacity));
                if (data == 0 || capacity < length) throw new IOException("Invalid audio output buffer.");
                audio.Render(new Span<float>((void*)data, args.RequiredSamples));
                buffer.Length = length;
            }
            sender.AddFrame(frame);
            frame = null; // The input node owns the frame until AudioFrameCompleted.
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or IOException) { failed.TrySetResult(); }
        finally { frame?.Dispose(); }
    }

    public void Dispose()
    {
        input.QuantumStarted -= Write;
        graph.UnrecoverableErrorOccurred -= OnError;
        try { graph.Stop(); }
        finally { input.AudioFrameCompleted -= OnFrameCompleted; input.Dispose(); output.Dispose(); graph.Dispose(); }
    }
}

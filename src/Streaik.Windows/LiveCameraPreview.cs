using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;
using Windows.Storage.Streams;

namespace Streaik.Windows;

internal static class LiveCameraPreview
{
    internal static async Task CaptureAsync(SoftwareBitmapSource preview, Func<SoftwareBitmap, CancellationToken, Task> frame, CancellationToken token)
    {
        using var camera = new MediaCapture();
        await camera.InitializeAsync(new MediaCaptureInitializationSettings
        {
            StreamingCaptureMode = StreamingCaptureMode.Video, MemoryPreference = MediaCaptureMemoryPreference.Cpu,
            SharingMode = MediaCaptureSharingMode.SharedReadOnly,
        });
        token.ThrowIfCancellationRequested();
        var source = camera.FrameSources.Values.FirstOrDefault(s => s.Info.SourceKind == MediaFrameSourceKind.Color)
            ?? throw new InvalidOperationException("No camera was found.");
        using var reader = await camera.CreateFrameReaderAsync(source, MediaEncodingSubtypes.Bgra8);
        if (await reader.StartAsync() != MediaFrameReaderStartStatus.Success) throw new InvalidOperationException("Could not open the camera.");
        try
        {
            TimeSpan? previous = null;
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(125));
            while (await timer.WaitForNextTickAsync(token))
            {
                using var item = reader.TryAcquireLatestFrame();
                using var bitmap = item?.VideoMediaFrame?.SoftwareBitmap;
                if (bitmap is null || item?.SystemRelativeTime is { } stamp && stamp == previous) continue;
                previous = item?.SystemRelativeTime;
                using var pixels = SoftwareBitmap.Convert(bitmap, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
                token.ThrowIfCancellationRequested();
                await preview.SetBitmapAsync(pixels);
                await frame(pixels, token);
            }
        }
        finally { await reader.StopAsync(); }
    }

    internal static Func<SoftwareBitmap, CancellationToken, Task> JpegFrames(Func<byte[], CancellationToken, Task> send)
    {
        long last = 0;
        return async (image, token) =>
        {
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (last != 0 && System.Diagnostics.Stopwatch.GetElapsedTime(last, now) < TimeSpan.FromSeconds(1)) return;
            last = now;
            var scale = Math.Min(1d, 640d / Math.Max(image.PixelWidth, image.PixelHeight));
            using var output = new InMemoryRandomAccessStream();
            var options = new BitmapPropertySet { ["ImageQuality"] = new BitmapTypedValue(0.70f, global::Windows.Foundation.PropertyType.Single) };
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, output, options);
            encoder.SetSoftwareBitmap(image);
            encoder.BitmapTransform.ScaledWidth = (uint)Math.Max(1, Math.Round(image.PixelWidth * scale));
            encoder.BitmapTransform.ScaledHeight = (uint)Math.Max(1, Math.Round(image.PixelHeight * scale));
            await encoder.FlushAsync();
            if (output.Size is 0 or > 180_000) return;
            token.ThrowIfCancellationRequested();
            var bytes = new byte[(int)output.Size];
            using var data = new DataReader(output.GetInputStreamAt(0));
            if (await data.LoadAsync((uint)bytes.Length) == bytes.Length)
            {
                data.ReadBytes(bytes);
                await send(bytes, token);
            }
        };
    }
}

using System.Text.Json;
using Windows.Graphics.Imaging;
using Windows.Media.Editing;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Streaik.Windows;

internal static class WindowsVideoRead
{
    private const string TooLarge = "The read exceeds the inline media budget. Request a shorter interval, lower frame rate, or smaller frames.";
    private static JsonElement Result(object value) => JsonSerializer.SerializeToElement(value);
    private static JsonElement Field(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field) ? field : default;
    private static double Number(JsonElement value, string name, double fallback = -1) => Field(value, name) is { ValueKind: JsonValueKind.Number } field
        && field.TryGetDouble(out var number) && double.IsFinite(number) ? number : fallback;
    private static bool Has(JsonElement modalities, string name) => modalities.ValueKind == JsonValueKind.Array
        && modalities.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.String && item.ValueEquals(name));

    public static async Task<JsonElement> ReadAsync(byte[] bytes, string mediaType, JsonElement call, int budget, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var extension = mediaType.ToLowerInvariant() switch
        {
            "video/quicktime" => ".mov", "video/webm" => ".webm", "video/x-matroska" => ".mkv", "video/x-msvideo" => ".avi", _ => ".mp4"
        };
        var path = Path.Combine(Path.GetTempPath(), $"streaik-video-{Guid.NewGuid():N}{extension}");
        try
        {
            await File.WriteAllBytesAsync(path, bytes, ct).ConfigureAwait(false);
            var file = await StorageFile.GetFileFromPathAsync(path).AsTask(ct).ConfigureAwait(false);
            var clip = await MediaClip.CreateFromFileAsync(file).AsTask(ct).ConfigureAwait(false);
            var duration = clip.OriginalDuration.TotalSeconds;
            var props = clip.GetVideoEncodingProperties();
            var width = props.Width;
            var height = props.Height;
            var hasAudio = clip.EmbeddedAudioTracks.Count != 0;
            if (Field(call, "type").ValueEquals("video_metadata_call"))
            {
                if (props.FrameRate.Denominator == 0 || props.FrameRate.Numerator == 0 || duration <= 0 || width == 0 || height == 0)
                    return Result("Video metadata is unavailable.");
                return Result(new { duration_seconds = duration, width, height,
                    source_fps = props.FrameRate.Numerator / (double)props.FrameRate.Denominator, has_audio = hasAudio });
            }

            var start = Number(call, "start_seconds");
            var end = Math.Min(Number(call, "end_seconds"), duration);
            if (start < 0 || end <= start) return Result("Choose a nonempty interval within the source video.");
            if (budget <= 0) return Result("The conversation has reached its inline media budget. Start a new request with a shorter interval.");
            var modalities = Field(call, "modalities");
            var output = new Dictionary<string, object>();
            if (Has(modalities, "frames"))
            {
                var options = Field(call, "frames");
                var fps = Number(options, "fps");
                var count = Math.Ceiling((end - start) * fps);
                if (count > 120 || (double)width * height > 16_777_216) return Result(TooLarge);
                if (count <= 0 || width == 0 || height == 0) return Result("Choose valid frame sampling settings.");
                var crop = Field(options, "crop");
                var size = Field(options, "size");
                double x = 0, y = 0, w = width, h = height;
                if (crop.ValueKind == JsonValueKind.Object)
                    (x, y, w, h) = (Number(crop, "x"), Number(crop, "y"), Number(crop, "width"), Number(crop, "height"));
                var dw = size.ValueKind == JsonValueKind.Object ? Number(size, "width") : w;
                var dh = size.ValueKind == JsonValueKind.Object ? Number(size, "height") : h;
                if (dw * dh > 4_194_304) return Result(TooLarge);
                if (new[] { x, y, w, h, dw, dh }.Any(value => value != Math.Truncate(value) || value > uint.MaxValue)
                    || x < 0 || y < 0 || w <= 0 || h <= 0 || dw <= 0 || dh <= 0 || x + w > width || y + h > height)
                    return Result("Choose valid frame sampling and crop settings.");
                var composition = new MediaComposition();
                composition.Clips.Add(clip);
                var frames = new List<object>();
                for (var index = 0; index < count; index++)
                {
                    ct.ThrowIfCancellationRequested();
                    var timestamp = start + index / fps;
                    if (timestamp >= end) break;
                    using var image = await composition.GetThumbnailAsync(TimeSpan.FromSeconds(timestamp), (int)width, (int)height,
                        VideoFramePrecision.NearestFrame).AsTask(ct).ConfigureAwait(false);
                    var frame = await EncodeFrameAsync(image, new BitmapBounds { X = (uint)x, Y = (uint)y, Width = (uint)w, Height = (uint)h }, (uint)dw, (uint)dh, budget, ct);
                    if (frame is null) return Result(TooLarge);
                    budget -= frame.Length;
                    frames.Add(new { timestamp_seconds = timestamp, image_url = frame });
                }
                if (frames.Count > 0) output.Add("frames", frames);
            }
            if (Has(modalities, "audio") && hasAudio)
            {
                if (end - start < 0.0125) return Result("Request at least 12.5 milliseconds of audio.");
                if (end - start > 120 || budget < 64) return Result(TooLarge);
                using var source = await file.OpenReadAsync().AsTask(ct).ConfigureAwait(false);
                using var destination = new InMemoryRandomAccessStream();
                var transcoder = new MediaTranscoder { AlwaysReencode = true, TrimStartTime = TimeSpan.FromSeconds(start), TrimStopTime = TimeSpan.FromSeconds(end) };
                var prepared = await transcoder.PrepareStreamTranscodeAsync(source, destination, MediaEncodingProfile.CreateM4a(AudioEncodingQuality.Low))
                    .AsTask(ct).ConfigureAwait(false);
                if (!prepared.CanTranscode) return Result("The audio track cannot be decoded by Windows.");
                await prepared.TranscodeAsync().AsTask(ct).ConfigureAwait(false);
                var audio = await DataUrlAsync(destination, "audio/mp4", budget, ct);
                if (audio is null) return Result(TooLarge);
                output.Add("audio", new { start_seconds = start, audio_url = audio });
            }
            return output.Count > 0 ? Result(output) : Result("No requested media is available for this interval.");
        }
        catch (Exception error) when (!ct.IsCancellationRequested && error is not OutOfMemoryException)
        {
            return Result("The local video could not be read with the available Windows codecs.");
        }
        finally
        {
            try { File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task<string?> EncodeFrameAsync(IRandomAccessStream image, BitmapBounds crop, uint width, uint height, int budget, CancellationToken ct)
    {
        var decoder = await BitmapDecoder.CreateAsync(image).AsTask(ct).ConfigureAwait(false);
        var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, new BitmapTransform { Bounds = crop },
            ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage).AsTask(ct).ConfigureAwait(false);
        using var output = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, output).AsTask(ct).ConfigureAwait(false);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, crop.Width, crop.Height, 96, 96, data.DetachPixelData());
        encoder.BitmapTransform.ScaledWidth = width;
        encoder.BitmapTransform.ScaledHeight = height;
        await encoder.FlushAsync().AsTask(ct).ConfigureAwait(false);
        return await DataUrlAsync(output, "image/jpeg", budget, ct);
    }

    private static async Task<string?> DataUrlAsync(IRandomAccessStream data, string mediaType, int budget, CancellationToken ct)
    {
        if (data.Size == 0 || data.Size > (ulong)budget || ((data.Size + 2) / 3) * 4 + 32 > (ulong)budget) return null;
        var bytes = new byte[(int)data.Size];
        data.Seek(0);
        await data.AsStreamForRead().ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        return $"data:{mediaType};base64,{Convert.ToBase64String(bytes)}";
    }
}

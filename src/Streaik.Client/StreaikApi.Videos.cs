using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Streaik.Client;

public sealed record VideoAsset(Uri? Url = null, string? MediaType = null, byte[]? Bytes = null, string? Path = null);
public sealed record VideoResult(IReadOnlyList<VideoAsset>? Videos = null, string? Error = null)
{
    public bool WaitingForAction { get; init; }
    public TimeSpan? PollAfter { get; init; }
    public bool Pending => Videos is null && Error is null;
}

public sealed partial class StreaikApi
{
    private const string VideoRoute = "api/videos";
    private const long MaxVideoResponse = 256L * 1024 * 1024;
    internal static string? VideoOperationProvider(string operation)
    {
        // A gateway operation is a provider prefix and an opaque protected token, never a URL.
        if (operation.Length > 8300) return null;
        var match = Regex.Match(operation, @"\A([a-z0-9-]+)/[A-Za-z0-9_-]{1,8192}\z");
        return match.Success ? match.Groups[1].Value : null;
    }

    public async Task<string> StartVideoAsync(CatalogItem model, VideoDraft draft, VideoSettings settings, int? count, CancellationToken token)
    {
        if (ChatDecisions.QualifiedProvider(model.Id) is not { } provider || !Regex.IsMatch(provider, @"\A[a-z0-9-]+\z"))
            throw new ClientFailure("Choose a valid video model.");
        var prompt = draft.Prompt.Trim();
        if (prompt.Length == 0) throw new ClientFailure("Enter a video prompt.");
        if (draft.MediaBytes > VideoDraft.ByteLimit) throw new ClientFailure("Add up to 10 MB of files per video request, including frames.");
        if (count is < 1 or > VideoSettings.MaxCount) throw new ClientFailure("Choose between 1 and 10 videos per request.");

        settings = settings.Normalized();
        var frames = new JsonArray();
        AddFrame("first_frame", draft.FirstFrame);
        AddFrame("last_frame", draft.LastFrame);
        var body = new JsonObject { ["model"] = model.Id, ["prompt"] = prompt };
        if (settings.Resolution is { } resolution) body["resolution"] = resolution;
        if (settings.AspectRatio is { } ratio) body["aspectRatio"] = ratio;
        if (settings.Seed is { } seed) body["seed"] = seed;
        if (settings.Duration is { } duration) body["duration"] = duration;
        if (settings.Fps is { } fps) body["fps"] = fps;
        if (count is { } n) body["n"] = n;
        if (settings.GenerateAudio is { } audio) body["generateAudio"] = audio;
        if (settings.ByProvider.TryGetValue(provider, out var options) && options is { Count: > 0 })
            body["providerOptions"] = new JsonObject { [provider] = options.DeepClone() };
        if (draft.References.Count > 0) body["inputReferences"] = new JsonArray(draft.References.Select(VideoInput).ToArray());
        if (frames.Count > 0) body["frameImages"] = frames;

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(root, VideoRoute)) { Content = JsonContent.Create(body) };
        using var json = await ReadVideoReplyAsync(request, new(ApiOperation.Video, model, provider), 64 * 1024, token).ConfigureAwait(false);
        var operation = Text(json.RootElement, "operation");
        return VideoOperationProvider(operation) == provider ? operation : throw new ClientFailure("The gateway returned an invalid video job.");

        void AddFrame(string type, VideoFile? file)
        {
            if (file is null) return;
            if (!file.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) throw new ClientFailure("Video frames must be image files.");
            frames.Add(new JsonObject { ["frameType"] = type, ["image"] = VideoInput(file) });
        }
    }

    public async Task<VideoResult> GetVideoStatusAsync(string operation, CancellationToken token, bool preserveUnrecognizedOperation = false)
    {
        var provider = VideoOperationProvider(operation) ?? throw new ClientFailure("The video job has an invalid operation reference.");
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(root, $"{VideoRoute}/{operation}"));
        try
        {
            using var json = await ReadVideoReplyAsync(request, new(ApiOperation.Video, Provider: provider), MaxVideoResponse, token).ConfigureAwait(false);
            var value = json.RootElement;
            return Text(value, "status") switch
            {
                "pending" => PendingVideo(value),
                "error" => new(Error: Text(value, "error").Trim() is { Length: > 0 } error ? error : "Video generation failed."),
                "completed" => CompletedVideo(value),
                _ => throw new ClientFailure("The gateway returned an invalid video status.")
            };
        }
        catch (ClientFailure error) when (!preserveUnrecognizedOperation && error.StatusCode == HttpStatusCode.NotFound)
        { return new(Error: "This video job is no longer available."); }
        catch (ClientFailure error) when (!preserveUnrecognizedOperation && error.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Gone)
        { return new(Error: "The gateway can no longer check this video job."); }
    }

    private static VideoResult PendingVideo(JsonElement value)
    {
        var task = Property(Property(value, "providerMetadata"), "zebracat");
        var hint = Property(task, "poll_after_s");
        TimeSpan? delay = hint.ValueKind == JsonValueKind.Number && hint.TryGetDouble(out var seconds) && double.IsFinite(seconds) && seconds >= 0
            ? TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 600)) : null;
        var waiting = Text(task, "phase") switch { "needs_input" => true, "plan_ready" => delay is null, _ => false };
        return new() { WaitingForAction = waiting, PollAfter = waiting ? null : delay };
    }

    private async Task<JsonDocument> ReadVideoReplyAsync(HttpRequestMessage request, ApiAccess access, long maxBytes, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.CacheControl = new() { NoStore = true };
        try
        {
            using var response = await SendAsync(request, access, deadline.Token).ConfigureAwait(false);
            await response.Content.LoadIntoBufferAsync(maxBytes, deadline.Token).ConfigureAwait(false);
            return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false), cancellationToken: deadline.Token).ConfigureAwait(false);
        }
        catch (JsonException) { throw new ClientFailure("The gateway returned an unreadable video response."); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new ClientFailure("The video request timed out."); }
    }

    private static JsonNode VideoInput(VideoReference input) => input switch
    {
        VideoLink link when ImageLink.IsValid(link.Url) => new JsonObject { ["type"] = "url", ["url"] = link.Url.AbsoluteUri },
        VideoFile file when file.Bytes.Length > 0 && VideoFile.ValidMediaType(file.MediaType) => new JsonObject
        { ["type"] = "file", ["mediaType"] = file.MediaType, ["data"] = Convert.ToBase64String(file.Bytes) },
        _ => throw new ClientFailure("Choose a supported image, video, or audio file, or an HTTP or HTTPS URL without credentials.")
    };

    private static VideoResult CompletedVideo(JsonElement value)
    {
        var videos = new List<VideoAsset>();
        if (Property(value, "videos") is { ValueKind: JsonValueKind.Array } items)
            foreach (var item in items.EnumerateArray())
            {
                var type = Text(item, "type");
                if (type == "url" && VideoLink.Parse(Text(item, "url")) is { } link) videos.Add(new(Url: link.Url));
                if (type is not ("base64" or "binary")) continue;
                var media = Text(item, "mediaType");
                if (!media.StartsWith("video/", StringComparison.OrdinalIgnoreCase) || !VideoFile.ValidMediaType(media)) continue;
                var data = Property(item, "data");
                byte[]? bytes = null;
                if (data.ValueKind == JsonValueKind.String) data.TryGetBytesFromBase64(out bytes);
                else if (data.ValueKind == JsonValueKind.Array && type == "binary")
                {
                    bytes = new byte[data.GetArrayLength()];
                    var i = 0;
                    foreach (var element in data.EnumerateArray())
                        if (element.ValueKind == JsonValueKind.Number && element.TryGetByte(out var b)) bytes[i++] = b;
                        else { bytes = null; break; }
                }
                if (bytes is { Length: > 0 }) videos.Add(new(MediaType: media, Bytes: bytes));
            }
        return videos.Count > 0 ? new(videos) : new(Error: "The gateway returned no playable video.");
    }
}

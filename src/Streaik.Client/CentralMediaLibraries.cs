using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using static Streaik.Client.ContentCollection;

namespace Streaik.Client;

/// <summary>Disposable files used by native media controls, separate from every Local library.</summary>
public sealed class ContentMediaCache : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "Streaik-Central", Guid.NewGuid().ToString("N"));
    private readonly object _gate = new();
    private bool _disposed;

    internal string Write(string extension, byte[] bytes, CancellationToken token)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (_disposed) throw new OperationCanceledException(token);
            Directory.CreateDirectory(_folder);
            var path = Path.Combine(_folder, Guid.NewGuid().ToString("N") + extension);
            File.WriteAllBytes(path, bytes);
            return path;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            try { if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}

public sealed class CentralImageLibrary(ContentClient content, ContentMediaCache cache, CancellationToken lifetime) : IImageLibrary
{
    private sealed record SavedImageResponse(JsonElement Value);
    private readonly ConditionalWeakTable<LibraryImage, SavedImageResponse> _responses = new();
    public string? LocalFolder => null;

    public Task<JsonElement?> ReadResponseAsync(LibraryImage image, CancellationToken token) =>
        Task.FromResult<JsonElement?>(_responses.TryGetValue(image, out var saved) ? saved.Value : null);

    public async Task<IReadOnlyList<LibraryImage>> ListAsync(CancellationToken token)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime, token);
        var records = await content.ListAsync(Images, record =>
        {
            var response = PortableConversations.Value(record.Document, "imageResponse");
            try { return Render(ImageWire.Read(ImageRoute.ApiImages, response, "", new()), request.Token); }
            catch (ClientFailure error) { throw ContentClient.InvalidDocument(error); }
        }, request.Token).ConfigureAwait(false);
        return records.SelectMany(batch => batch).OrderByDescending(image => image.CreatedAt).ToArray();
    }

    public async Task<IReadOnlyList<LibraryImage>> SaveAsync(ImageBatch batch, string model, ImageRoute route, ImageDraft draft)
    {
        var id = Guid.NewGuid().ToString();
        var response = batch.Response.DeepClone().AsObject();
        response["images"] = new JsonArray(batch.Images.Select(image => (JsonNode?)JsonValue.Create(
            CentralMediaWire.Inline(ImageLibrary.MediaType(image), image.Bytes))).ToArray());
        var document = new JsonObject { ["id"] = id, ["imageResponse"] = response };
        await content.SaveAsync(Images, id, document.ToJsonString(), null, lifetime).ConfigureAwait(false);
        return Render(batch, lifetime);
    }

    private LibraryImage[] Render(ImageBatch batch, CancellationToken token)
    {
        var response = new SavedImageResponse(JsonSerializer.SerializeToElement(batch.Response));
        return batch.Images.Select((image, index) =>
        {
            var item = new LibraryImage(cache.Write(image.Extension, image.Bytes, token), batch.ModelId, batch.Timestamp, ImageLibrary.Cost(batch, index));
            _responses.Add(item, response);
            return item;
        }).ToArray();
    }
}

public sealed class CentralSpeechLibrary(ContentClient content, ContentMediaCache cache, CancellationToken lifetime) : ISpeechLibrary
{
    private sealed record Saved(string Id, string? Revision, string Path);
    private readonly ConditionalWeakTable<SpeechClip, Saved> _saved = new();

    public string AudioPath(SpeechClip clip) => _saved.TryGetValue(clip, out var saved) ? saved.Path : throw ContentClient.InvalidDocument();

    public async Task<IReadOnlyList<SpeechClip>> ListAsync(CancellationToken token)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime, token);
        var clips = await content.ListAsync(Speech, record =>
        {
            var doc = record.Document;
            var id = CentralMediaWire.Required(doc, "id");
            var model = CentralMediaWire.Required(doc, "model");
            var format = PortableConversations.String(doc, "format");
            var result = PortableConversations.Value(doc, "speechResponse");
            var (mediaType, audio) = result.ValueKind == JsonValueKind.Object
                ? SpeechWire.RestoreAudio(result, model, format)
                : CentralMediaWire.ReadInline(doc, "audio", SpeechRoutes.MaxAudioBytes + 44);
            if (PortableConversations.Value(doc, "timestamp") is not { ValueKind: JsonValueKind.String } when
                || !when.TryGetDateTimeOffset(out var timestamp)) throw ContentClient.InvalidDocument();
            var clip = new SpeechClip(CentralMediaWire.UiId(id), CentralMediaWire.Required(doc, "title"), model,
                timestamp, mediaType, format)
            {
                TextPreview = PortableConversations.String(doc, "textPreview"),
                Text = PortableConversations.String(doc, "text"),
                GatewayCost = PortableConversations.Value(doc, "gatewayCost") is { ValueKind: JsonValueKind.Number } cost && cost.TryGetDecimal(out var price) ? price : null,
                SpeechResponse = result.ValueKind == JsonValueKind.Object ? result.Clone() : null
            };
            _saved.Add(clip, new(id, record.Revision, cache.Write(clip.Extension, audio, request.Token)));
            return clip;
        }, request.Token).ConfigureAwait(false);
        return clips.OrderByDescending(clip => clip.Timestamp).ToArray();
    }

    public async Task SaveAsync(SpeechClip clip, byte[] audio, CancellationToken token)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime, token);
        var id = clip.Id.ToString();
        var doc = new JsonObject { ["id"] = id, ["title"] = clip.Title, ["model"] = clip.Model, ["timestamp"] = PortableConversations.Timestamp(clip.Timestamp),
            ["speechResponse"] = clip.CompleteResult(audio) };
        if (clip.Format is not null) doc["format"] = clip.Format;
        if (clip.TextPreview is not null) doc["textPreview"] = clip.TextPreview;
        if (clip.Text is not null) doc["text"] = clip.Text;
        if (clip.GatewayCost is { } cost) doc["gatewayCost"] = cost;
        var revision = await content.SaveAsync(Speech, id, doc.ToJsonString(), null, request.Token).ConfigureAwait(false);
        _saved.Add(clip, new(id, revision, cache.Write(clip.Extension, audio, request.Token)));
    }

    public async Task RemoveAsync(SpeechClip clip, CancellationToken token)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime, token);
        if (!_saved.TryGetValue(clip, out var saved)) throw ContentClient.MissingRevision();
        await content.DeleteAsync(Speech, saved.Id, saved.Revision, request.Token).ConfigureAwait(false);
        _saved.Remove(clip);
        try { File.Delete(saved.Path); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}

public sealed class CentralTranscriptionLibrary(ContentClient content, CancellationToken lifetime) : ITranscriptionLibrary
{
    private sealed record Saved(string Id, string? Revision);
    private readonly ConditionalWeakTable<CompletedTranscription, Saved> _saved = new();

    public async Task<IReadOnlyList<CompletedTranscription>> ListAsync(CancellationToken token)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime, token);
        var entries = await content.ListAsync(Transcriptions, record =>
        {
            var doc = record.Document;
            var id = CentralMediaWire.Required(doc, "id");
            Transcript transcript;
            try
            {
                transcript = PortableConversations.Value(doc, "transcript").Deserialize<Transcript>(CentralMediaWire.Json)
                    ?? throw ContentClient.InvalidDocument();
                if (transcript.Text is null || transcript.Segments is null) throw ContentClient.InvalidDocument();
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException) { throw ContentClient.InvalidDocument(error); }
            var entry = new CompletedTranscription(CentralMediaWire.UiId(id), CentralMediaWire.Required(doc, "model"),
                CentralMediaWire.Required(doc, "name"), CentralMediaWire.Milliseconds(doc, "timestamp"), transcript);
            _saved.Add(entry, new(id, record.Revision));
            return entry;
        }, request.Token).ConfigureAwait(false);
        return entries.OrderByDescending(entry => entry.Timestamp).ToArray();
    }

    public async Task SaveAsync(CompletedTranscription entry, CancellationToken token)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime, token);
        var id = entry.Id.ToString();
        var doc = JsonSerializer.Serialize(new { id, name = entry.SourceName, entry.Model, timestamp = entry.Timestamp.ToUnixTimeMilliseconds(),
            transcript = entry.WithResult().Transcript }, CentralMediaWire.Json);
        var revision = await content.SaveAsync(Transcriptions, id, doc, null, request.Token).ConfigureAwait(false);
        _saved.Add(entry, new(id, revision));
    }

    public Task DeleteAsync(CompletedTranscription entry, CancellationToken token)
    {
        if (!_saved.TryGetValue(entry, out var saved)) return Task.CompletedTask; // An unsaved result only exists in the UI.
        return RemoveAsync(saved, token);
    }

    private async Task RemoveAsync(Saved saved, CancellationToken token)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime, token);
        await content.DeleteAsync(Transcriptions, saved.Id, saved.Revision, request.Token).ConfigureAwait(false);
    }
}

public sealed class CentralVideoLibrary(ContentClient content, string gatewayScope, ContentMediaCache cache, CancellationToken lifetime) : IVideoLibrary
{
    private const string GatewayHint = "streaikWindowsGateway";
    public string? LocalFolder => null;

    public bool CanResume(VideoJob job) => job.Operation is { } operation && StreaikApi.VideoOperationProvider(operation) is not null
        && (job.ContentGateway is null || job.ContentGateway == gatewayScope);

    public async Task<IReadOnlyList<VideoJob>> ListAsync(CancellationToken token)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime, token);
        var jobs = await content.ListAsync(Videos, record => Decode(record, request.Token), request.Token).ConfigureAwait(false);
        return jobs.OrderByDescending(job => job.StartedAt).ToArray();
    }

    public async Task<VideoJob> SaveAsync(VideoJob job)
    {
        var id = job.ContentId ?? job.Id.ToString();
        var doc = job.ContentDocument is { } previous ? JsonNode.Parse(previous.GetRawText())!.AsObject() : new JsonObject
        {
            ["id"] = id, ["model"] = job.Model, ["prompt"] = job.Prompt, ["startedAt"] = job.StartedAt.ToUnixTimeMilliseconds(),
            [GatewayHint] = gatewayScope
        };
        doc.Remove("operation"); doc.Remove("error"); doc.Remove("videos");
        if (job.Operation is { } operation) { doc["status"] = "pending"; doc["operation"] = operation; }
        else if (job.Error is { } error) { doc["status"] = "error"; doc["error"] = error; }
        else if (job.Videos is { } videos)
        {
            doc["status"] = "completed";
            var assets = new JsonArray();
            foreach (var video in videos)
            {
                if (video.Url is { } url) assets.Add(new JsonObject { ["type"] = "url", ["url"] = url.AbsoluteUri });
                else
                {
                    var bytes = video.Bytes ?? (video.Path is { } path ? await File.ReadAllBytesAsync(path, lifetime).ConfigureAwait(false) : throw ContentClient.InvalidDocument());
                    assets.Add(new JsonObject { ["type"] = "file", ["blob"] = CentralMediaWire.Inline(video.MediaType ?? "video/mp4", bytes) });
                }
            }
            doc["videos"] = assets;
        }
        else throw ContentClient.InvalidDocument();

        var revision = await content.SaveAsync(Videos, id, doc.ToJsonString(),
            job.ContentId is null ? null : job.ContentRevision ?? throw ContentClient.MissingRevision(), lifetime).ConfigureAwait(false);
        if (job.Operation is not null) return Decode(new(JsonSerializer.SerializeToElement(doc), revision), lifetime);
        return job with { ContentId = id, ContentRevision = revision, ContentDocument = null,
            Videos = job.Videos?.Select(asset => asset.Bytes is { } bytes && asset.MediaType is { } type
                ? CachedVideo(type, bytes, lifetime) : asset).ToArray() };
    }

    private VideoJob Decode(ContentRecord record, CancellationToken token)
    {
        var doc = record.Document;
        var id = CentralMediaWire.Required(doc, "id");
        var job = new VideoJob(CentralMediaWire.UiId(id), CentralMediaWire.Milliseconds(doc, "startedAt"), CentralMediaWire.Required(doc, "model"),
            PortableConversations.String(doc, "prompt") ?? "")
        {
            ContentId = id, ContentRevision = record.Revision, ContentGateway = PortableConversations.String(doc, GatewayHint)
        };
        return PortableConversations.String(doc, "status") switch
        {
            "pending" => job with { Operation = CentralMediaWire.Required(doc, "operation"), ContentDocument = doc },
            "error" => job with { Error = CentralMediaWire.Required(doc, "error") },
            "completed" when PortableConversations.Value(doc, "videos") is { ValueKind: JsonValueKind.Array } videos =>
                job with { Videos = videos.EnumerateArray().Select(asset => DecodeAsset(asset, token)).ToArray() },
            _ => throw ContentClient.InvalidDocument()
        };
    }

    private VideoAsset DecodeAsset(JsonElement asset, CancellationToken token)
    {
        if (PortableConversations.String(asset, "type") == "url" && Uri.TryCreate(PortableConversations.String(asset, "url"), UriKind.Absolute, out var url)
            && url.Scheme is "https" or "http" && url.UserInfo.Length == 0) return new(Url: url);
        if (PortableConversations.String(asset, "type") != "file") throw ContentClient.InvalidDocument();
        var (mediaType, bytes) = CentralMediaWire.ReadInline(asset, "blob", 256 * 1024 * 1024);
        return CachedVideo(mediaType, bytes, token);
    }

    private VideoAsset CachedVideo(string mediaType, byte[] bytes, CancellationToken token) =>
        new(MediaType: mediaType, Path: cache.Write(VideoLibrary.MediaExtension(mediaType), bytes, token));
}

internal static class CentralMediaWire
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    internal static string Required(JsonElement doc, string key) => PortableConversations.String(doc, key) ?? throw ContentClient.InvalidDocument();

    internal static Guid UiId(string id) => Guid.TryParse(id, out var guid) ? guid
        : new Guid(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(id)).AsSpan(0, 16));

    internal static DateTimeOffset Milliseconds(JsonElement doc, string key) => PortableConversations.Value(doc, key) is
        { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var number) && number is >= -62135596800000 and <= 253402300799999
            ? DateTimeOffset.FromUnixTimeMilliseconds(number) : throw ContentClient.InvalidDocument();

    internal static string Inline(string mediaType, byte[] bytes) => $"data:{mediaType};base64,{Convert.ToBase64String(bytes)}";

    internal static (string MediaType, byte[] Bytes) ReadInline(JsonElement doc, string key, int maxBytes)
    {
        var data = Required(doc, key).AsSpan();
        var comma = data.IndexOf(',');
        if (comma < 12 || !data[..5].Equals("data:", StringComparison.OrdinalIgnoreCase)
            || !data[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase)
            || (long)data.Length - comma - 1 > ((long)maxBytes + 2) / 3 * 4) throw ContentClient.InvalidDocument();
        var media = data[5..(comma - 7)].ToString();
        if (!MediaTypeHeaderValue.TryParse(media.Length == 0 ? "application/octet-stream" : media, out var type) || type.MediaType is null)
            throw ContentClient.InvalidDocument();
        try
        {
            var encoded = data[(comma + 1)..];
            var bytes = new byte[encoded.Length / 4 * 3];
            if (!Convert.TryFromBase64Chars(encoded, bytes, out var length) || length > maxBytes) throw ContentClient.InvalidDocument();
            if (length != bytes.Length) Array.Resize(ref bytes, length);
            return (type.MediaType.ToLowerInvariant(), bytes);
        }
        catch (OverflowException error) { throw ContentClient.InvalidDocument(error); }
    }
}

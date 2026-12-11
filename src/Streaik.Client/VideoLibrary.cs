using System.Text.Json;

namespace Streaik.Client;

public sealed record VideoJob(Guid Id, DateTimeOffset StartedAt, string Model, string Prompt, string? Operation = null,
    IReadOnlyList<VideoAsset>? Videos = null, string? Error = null)
{
    internal string? ContentId { get; init; }
    internal string? ContentRevision { get; init; }
    internal JsonElement? ContentDocument { get; init; }
    internal string? ContentGateway { get; init; }
}

public interface IVideoLibrary
{
    string? LocalFolder { get; }
    Task<IReadOnlyList<VideoJob>> ListAsync(CancellationToken token);
    Task<VideoJob> SaveAsync(VideoJob job);
    bool CanResume(VideoJob job) => job.Operation is not null;
}

/// <summary>One manifest per job; completed video files are stored beside it, not as JSON blobs.</summary>
public sealed class VideoLibrary(string folder) : IVideoLibrary
{
    private sealed record SavedAsset(Uri? Url, string? MediaType);
    private sealed record Manifest(int Version, Guid Id, DateTimeOffset StartedAt, string Model, string Prompt,
        string? Operation, SavedAsset[]? Videos, string? Error);

    public string Folder => folder;
    string IVideoLibrary.LocalFolder => Folder;

    public async Task<IReadOnlyList<VideoJob>> ListAsync(CancellationToken token)
    {
        var jobs = new List<VideoJob>();
        if (!Directory.Exists(folder)) return jobs;
        foreach (var path in Directory.EnumerateFiles(folder, "*.json"))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096, useAsync: true);
                var saved = await JsonSerializer.DeserializeAsync<Manifest>(stream, cancellationToken: token).ConfigureAwait(false);
                if (saved is not { Version: 1 } || saved.Id == Guid.Empty || path != ManifestPath(saved.Id)
                    || string.IsNullOrWhiteSpace(saved.Model) || saved.Prompt is null) continue;
                if (saved.Operation is { } operation && (StreaikApi.VideoOperationProvider(operation) is not { } provider
                    || provider != ChatDecisions.QualifiedProvider(saved.Model))) continue;
                var videos = saved.Videos?.Select((asset, index) => LoadAsset(saved.Id, asset, index)).OfType<VideoAsset>().ToArray();
                var error = saved.Error ?? (saved.Operation is null && videos is not { Length: > 0 } ? "The saved video could not be found." : null);
                jobs.Add(new(saved.Id, saved.StartedAt, saved.Model, saved.Prompt, saved.Operation, videos, error));
            }
            catch (JsonException) { /* A damaged manifest should not hide the rest of the library. */ }
            catch (FileNotFoundException) { }
        }
        return jobs.OrderByDescending(job => job.StartedAt).ToArray();
    }

    public async Task<VideoJob> SaveAsync(VideoJob job)
    {
        // Once accepted or finished, commit even if the window has since navigated or switched profiles.
        Directory.CreateDirectory(folder);
        var assets = job.Videos is null ? null : new SavedAsset[job.Videos.Count];
        var stored = job.Videos is null ? null : new VideoAsset[job.Videos.Count];
        if (job.Videos is { } videos)
            for (var i = 0; i < videos.Count; i++)
            {
                var item = videos[i];
                if (item.Bytes is { } bytes && item.MediaType is { } mediaType)
                {
                    var path = AssetPath(job.Id, i, mediaType);
                    await CommitAsync(path, temporary => File.WriteAllBytesAsync(temporary, bytes)).ConfigureAwait(false);
                    stored![i] = new(MediaType: mediaType, Path: path);
                }
                else stored![i] = item;
                assets![i] = new(item.Url, item.MediaType);
            }
        var manifest = new Manifest(1, job.Id, job.StartedAt, job.Model, job.Prompt, job.Operation, assets, job.Error);
        await CommitAsync(ManifestPath(job.Id), temporary => File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(manifest))).ConfigureAwait(false);
        return job with { Videos = stored };
    }

    private VideoAsset? LoadAsset(Guid id, SavedAsset? item, int index)
    {
        if (item?.Url is { } url && ImageLink.IsValid(url)) return new(Url: url);
        if (item?.MediaType is not { } mediaType || !mediaType.StartsWith("video/", StringComparison.OrdinalIgnoreCase)
            || !VideoFile.ValidMediaType(mediaType)) return null;
        var path = AssetPath(id, index, mediaType);
        return File.Exists(path) ? new(MediaType: mediaType, Path: path) : null;
    }

    private string ManifestPath(Guid id) => Path.Combine(folder, id.ToString("N") + ".json");
    private string AssetPath(Guid id, int index, string mediaType) => Path.Combine(folder, $"{id:N}-{index}" + MediaExtension(mediaType));

    internal static string MediaExtension(string mediaType) => mediaType.ToLowerInvariant() switch
    {
        "video/mp4" => ".mp4", "video/webm" => ".webm", "video/quicktime" => ".mov", "video/x-msvideo" => ".avi",
        "video/mpeg" => ".mpeg", "video/x-matroska" => ".mkv", "video/x-ms-wmv" => ".wmv", _ => ".video"
    };

    private static async Task CommitAsync(string path, Func<string, Task> write)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await write(temporary).ConfigureAwait(false);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}

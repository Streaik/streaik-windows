using System.Text.Json;
using System.Text.Json.Nodes;

namespace Streaik.Client;

public sealed record LibraryImage(string Path, string Model, DateTimeOffset CreatedAt, double? Cost);

public interface IImageLibrary
{
    string? LocalFolder { get; }
    Task<IReadOnlyList<LibraryImage>> ListAsync(CancellationToken token);
    Task<IReadOnlyList<LibraryImage>> SaveAsync(ImageBatch batch, string model, ImageRoute route, ImageDraft draft);
    Task<JsonElement?> ReadResponseAsync(LibraryImage image, CancellationToken token) => Task.FromResult<JsonElement?>(null);
}

/// <summary>AI Happey's versioned generation manifest with ordinary image files beside it.</summary>
public sealed class ImageLibrary(string folder) : IImageLibrary
{
    private const string Manifest = "generation.json";
    private const int Version = 1;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly Dictionary<string, string> MediaTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".webp"] = "image/webp",
        [".gif"] = "image/gif", [".bmp"] = "image/bmp", [".avif"] = "image/avif", [".svg"] = "image/svg+xml"
    };

    public string Folder { get; } = Path.GetFullPath(folder);
    string IImageLibrary.LocalFolder => Folder;
    private sealed record Output(string File, string MediaType, double? Cost);
    private sealed record Generation(int Version, string Id, DateTimeOffset CreatedAt, string Model, string Prompt,
        JsonObject Options, JsonObject Response, IReadOnlyList<Output> Outputs);
    // Listing needs only identity and tile metadata. Skip provider payloads and options on read.
    private sealed record GenerationIndex(int Version, string Id, DateTimeOffset CreatedAt, string Model,
        ResponseEnvelope? Response, IReadOnlyList<Output> Outputs);
    private sealed record ResponseEnvelope(ResponseModel? Response, JsonElement ProviderMetadata);
    private sealed record ResponseModel(string? ModelId);

    public async Task<IReadOnlyList<LibraryImage>> ListAsync(CancellationToken cancellationToken = default)
    {
        var items = new List<LibraryImage>();
        await foreach (var (saved, outputs) in ReadIndexAsync(cancellationToken).ConfigureAwait(false))
        {
            var model = string.IsNullOrWhiteSpace(saved.Response?.Response?.ModelId) ? saved.Model ?? "" : saved.Response.Response.ModelId;
            items.AddRange(outputs.Select(output => new LibraryImage(output.Path, model, saved.CreatedAt, saved.Outputs[output.Index].Cost)));
        }
        return items.OrderByDescending(image => image.CreatedAt).ToArray();
    }

    public async Task<JsonElement?> ReadResponseAsync(LibraryImage image, CancellationToken token)
    {
        var directory = Path.GetDirectoryName(image.Path);
        if (directory is null || !string.Equals(Path.GetDirectoryName(directory), Folder, StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            var manifest = Path.Combine(directory, Manifest);
            if (!Ordinary(directory) || !Ordinary(manifest)) return null;
            await using var stream = File.OpenRead(manifest);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
            return document.RootElement.TryGetProperty("response", out var result) ? result.Clone() : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { return null; }
    }

    internal async Task<MediaUsage> ReadUsageAsync(CancellationToken token)
    {
        var records = new List<MediaUsage>();
        await foreach (var (saved, outputs) in ReadIndexAsync(token).ConfigureAwait(false))
            records.Add(MediaUsage.Images(outputs.Select(output => output.Index), saved.Response?.ProviderMetadata ?? default));
        return MediaUsage.Sum(records);
    }

    private async IAsyncEnumerable<(GenerationIndex Saved, List<(int Index, string Path)> Outputs)> ReadIndexAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        string[] directories;
        try { directories = Directory.GetDirectories(Folder); }
        catch (DirectoryNotFoundException) { yield break; }
        foreach (var directory in directories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var id = Path.GetFileName(directory);
            if (!Guid.TryParseExact(id, "N", out var guid) || guid.ToString("N") != id) continue;
            (GenerationIndex Saved, List<(int Index, string Path)> Outputs)? entry = null;
            try
            {
                if (!Ordinary(directory)) continue;
                var manifest = Path.Combine(directory, Manifest);
                if (!Ordinary(manifest)) continue;
                await using var input = File.OpenRead(manifest);
                var saved = await JsonSerializer.DeserializeAsync<GenerationIndex>(input, Json, cancellationToken).ConfigureAwait(false);
                if (saved is not { Version: Version, Outputs: not null } || saved.Id != id) continue;
                var outputs = new List<(int, string)>();
                for (int i = 0; i < saved.Outputs.Count; i++)
                {
                    var output = saved.Outputs[i];
                    if (output?.File is not { } name || name != Path.GetFileName(name) || !name.StartsWith("image-", StringComparison.Ordinal)
                        || !MediaTypes.TryGetValue(Path.GetExtension(name), out var type) || type != output.MediaType
                        || !int.TryParse(Path.GetFileNameWithoutExtension(name).AsSpan(6), out var number) || number <= 0
                        || !name.Equals($"image-{number}{Path.GetExtension(name)}", StringComparison.Ordinal)) continue;
                    var path = Path.Combine(directory, name);
                    if (File.Exists(path) && Ordinary(path)) outputs.Add((i, path));
                }
                entry = (saved, outputs);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            { /* Missing or externally edited generations must not break the rest of the library. */ }
            if (entry is { } found) yield return found;
        }
    }

    // Once the gateway has returned a complete batch, stopping the run must not interrupt its commit.
    public async Task<IReadOnlyList<LibraryImage>> SaveAsync(ImageBatch batch, string model, ImageRoute route, ImageDraft draft)
    {
        Directory.CreateDirectory(Folder);
        var id = Guid.NewGuid().ToString("N");
        var stage = Path.Combine(Folder, "." + id + ".tmp");
        var destination = Path.Combine(Folder, id);
        Directory.CreateDirectory(stage);
        try
        {
            var options = batch.Options.DeepClone().AsObject();
            var files = new JsonArray();
            var index = 0;
            foreach (var input in draft.References)
            {
                if (input is ImageLink link) files.Add(new JsonObject { ["type"] = "url", ["url"] = link.Url.AbsoluteUri });
                else if (input is ImageFile file)
                {
                    var reference = await SaveInputAsync(stage, $"input-{++index}", file).ConfigureAwait(false);
                    reference["type"] = "file";
                    files.Add(reference);
                }
            }
            options["files"] = files;
            if (draft.Mask is { } mask) options["mask"] = await SaveInputAsync(stage, "mask", mask).ConfigureAwait(false);
            if (draft.Markup is { } markup && (route == ImageRoute.Edits || draft.References.Count > 0) && ImageRoutes.CanUseMarkup(route, model))
            {
                if (options["providerOptions"] is not JsonObject providers) options["providerOptions"] = providers = new();
                if (providers["openai"] is not JsonObject openai) providers["openai"] = openai = new();
                openai["markup"] = await SaveInputAsync(stage, "markup", markup).ConfigureAwait(false);
            }

            var outputs = new List<Output>(batch.Images.Count);
            for (var i = 0; i < batch.Images.Count; i++)
            {
                var image = batch.Images[i];
                if (!MediaTypes.TryGetValue(image.Extension, out var mediaType)) throw new IOException("Invalid image format.");
                var file = $"image-{i + 1}{image.Extension}";
                await File.WriteAllBytesAsync(Path.Combine(stage, file), image.Bytes).ConfigureAwait(false);
                outputs.Add(new(file, mediaType, Cost(batch, i)));
            }
            var saved = new Generation(Version, id, batch.Timestamp, model, draft.Prompt.Trim(), options, batch.Response, outputs);
            await using (var manifest = File.Create(Path.Combine(stage, Manifest)))
                await JsonSerializer.SerializeAsync(manifest, saved, Json).ConfigureAwait(false);
            Directory.Move(stage, destination);
            return outputs.Select(output => new LibraryImage(Path.Combine(destination, output.File), batch.ModelId, batch.Timestamp, output.Cost)).ToArray();
        }
        finally
        {
            try { if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static bool Ordinary(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;

    internal static double? Cost(ImageBatch batch, int index)
    {
        if (batch.Response["providerMetadata"] is not JsonObject providers || providers["gateway"] is not JsonObject gateway) return null;
        if (gateway["images"] is JsonArray images && index < images.Count && images[index] is JsonObject image
            && Number(image["cost"]) is { } perImage) return perImage;
        return Number(gateway["cost"]) / batch.Images.Count;
    }

    internal static string MediaType(GeneratedImage image) => MediaTypes.TryGetValue(image.Extension, out var type)
        ? type : throw new IOException("Invalid image format.");

    private static double? Number(JsonNode? node) => node is JsonValue value && value.TryGetValue<double>(out var number)
        && double.IsFinite(number) ? number : null;

    private static async Task<JsonObject> SaveInputAsync(string stage, string prefix, ImageFile input)
    {
        var extension = MediaTypes.FirstOrDefault(pair => pair.Value == input.MediaType).Key ?? ".img";
        var name = prefix + extension;
        await File.WriteAllBytesAsync(Path.Combine(stage, name), input.Bytes).ConfigureAwait(false);
        return new() { ["file"] = name, ["mediaType"] = input.MediaType };
    }
}

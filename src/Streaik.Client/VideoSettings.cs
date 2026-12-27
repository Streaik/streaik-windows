using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Streaik.Client;

public sealed record VideoSettings
{
    public const int MaxCount = 10;
    public static IReadOnlyList<string> Resolutions { get; } = ["854x480", "960x540", "1280x720", "1920x1080", "2560x1440", "3840x2160"];
    public static IReadOnlyList<string> AspectRatios { get; } = ["16:9", "9:16", "1:1", "4:3", "3:4", "3:2", "2:3", "21:9"];
    private static readonly string[] ResolutionLabels = ["480p", "540p", "720p", "1080p", "1440p", "4k"];

    public string? Resolution { get; init; }
    public string? AspectRatio { get; init; }
    public int? Count { get; init; }
    public int? MaxVideosPerCall { get; init; }
    public double? Duration { get; init; }
    public double? Fps { get; init; }
    public int? Seed { get; init; }
    public bool? GenerateAudio { get; init; }
    public Dictionary<string, JsonObject> ByProvider { get; init; } = new(StringComparer.Ordinal);

    public static string? NormalizeResolution(string? value)
    {
        var key = value?.Trim().ToLowerInvariant();
        if (key is null) return null;
        if (Regex.IsMatch(key, @"\A[1-9][0-9]{0,4}x[1-9][0-9]{0,4}\z")) return key;
        var index = Array.IndexOf(ResolutionLabels, key == "2160p" ? "4k" : key);
        return index >= 0 ? Resolutions[index] : null;
    }

    public static bool ValidAspectRatio(string value) => Regex.IsMatch(value, @"\A[1-9][0-9]{0,3}:[1-9][0-9]{0,3}\z");

    internal VideoSettings Normalized() => this with
    {
        Resolution = NormalizeResolution(Resolution), AspectRatio = AspectRatio is { } ratio && ValidAspectRatio(ratio) ? ratio : null,
        Count = ValidCount(Count), MaxVideosPerCall = ValidCount(MaxVideosPerCall),
        Duration = Positive(Duration), Fps = Positive(Fps), ByProvider = ByProvider ?? new(StringComparer.Ordinal)
    };

    private static int? ValidCount(int? count) => count is >= 1 and <= MaxCount ? count : null;
    private static double? Positive(double? number) => number is >= 0.001 and < double.PositiveInfinity ? number : null;

    public int?[] Batches()
    {
        if (ValidCount(Count) is not { } total) return [null];
        var size = ValidCount(MaxVideosPerCall) ?? total;
        return Enumerable.Range(0, (total + size - 1) / size).Select(index => (int?)Math.Min(size, total - index * size)).ToArray();
    }
}

public abstract record VideoReference(string Name);
public sealed record VideoFile(string FileName, string MediaType, byte[] Bytes) : VideoReference(FileName)
{
    internal static bool ValidMediaType(string mediaType) => Regex.IsMatch(mediaType, @"\A(?:image|audio|video)/[A-Za-z0-9_.+-]+\z", RegexOptions.IgnoreCase);
}
public sealed record VideoLink(Uri Url) : VideoReference(Url.AbsoluteUri)
{
    public static VideoLink? Parse(string text)
    {
        text = text.Trim();
        return (text.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || text.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            && Uri.TryCreate(text, UriKind.Absolute, out var uri) && ImageLink.IsValid(uri) ? new(uri) : null;
    }
}

public sealed record VideoDraft(string Prompt, IReadOnlyList<VideoReference> References, VideoFile? FirstFrame = null, VideoFile? LastFrame = null)
{
    public const int ByteLimit = 10 * 1024 * 1024;
    public long MediaBytes => References.OfType<VideoFile>().Sum(file => file.Bytes.LongLength)
        + (FirstFrame?.Bytes.LongLength ?? 0L) + (LastFrame?.Bytes.LongLength ?? 0L);
}

public static class VideoModelSelection
{
    public static DecisionRequest Request(DecisionEndpoint endpoint, string selectorModel, string instructions,
        IReadOnlyList<CatalogItem> candidates, VideoDraft draft, VideoSettings settings)
    {
        string Encode(object value) => JsonSerializer.Serialize(value, ChatWire.Json);
        var input = JsonSerializer.SerializeToElement(new
        {
            draft.Prompt, operation = "generate video", references = draft.References.Count,
            firstFrame = draft.FirstFrame is not null, lastFrame = draft.LastFrame is not null,
            settings.Resolution, settings.AspectRatio, settings.Duration, settings.Fps, settings.Count, settings.GenerateAudio
        }, ChatWire.Json);
        return new(endpoint, selectorModel, instructions, candidates.Select(model => new DecisionOption(model.Id, Encode(new
        {
            name = ModelPickerPresentation.Label(model), provider = ChatDecisions.QualifiedProvider(model.Id), model.Description, model.Tags
        }))).ToArray(), input);
    }
}

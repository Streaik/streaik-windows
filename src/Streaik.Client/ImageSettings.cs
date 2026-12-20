using System.Text.RegularExpressions;

namespace Streaik.Client;

public enum ImageRoute { ApiImages, Generations, Edits }

public sealed record ImagePreferences
{
    public ImageRoute Route { get; init; }
    public ImageSettings Settings { get; init; } = new();
}

public sealed record ImageSettings
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, System.Text.Json.Nodes.JsonObject>? ByProvider { get; init; }
    public VercelImageSettings Vercel { get; init; } = new();
    public NativeImageSettings Native { get; init; } = new();
    public OpenAIImageSettings OpenAI { get; init; } = new();
    public int Count(ImageRoute route) => route == ImageRoute.ApiImages ? Vercel.Count : Native.Count;
}

public sealed record VercelImageSettings(string? Size = null, string? AspectRatio = null, int Count = 1, int? MaxPerCall = null, int? Seed = null);
public sealed record NativeImageSettings(string? Size = null, int Count = 1);
public sealed record OpenAIImageSettings
{
    public string? Format { get; init; }
    public string? Quality { get; init; }
    public string? Background { get; init; }
    public string? Moderation { get; init; }
    public string? Complexity { get; init; }
    public int? Compression { get; init; }
    public string? Fidelity { get; init; }
    public int? FrameCount { get; init; }
    public int? FrameDuration { get; init; }
    public string? SvgModel { get; init; }
    public string? SvgEffort { get; init; }
    public string? DallEQuality { get; init; }
    public string? DallEStyle { get; init; }
}

public abstract record ImageReference(string Name);
public sealed record ImageFile(string FileName, string MediaType, byte[] Bytes) : ImageReference(FileName);
public sealed record ImageLink(Uri Url) : ImageReference(Url.AbsoluteUri)
{
    public static bool TryParse(string text, out ImageLink? link)
    {
        link = null;
        if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri) || !IsValid(uri)) return false;
        link = new(uri);
        return true;
    }

    internal static bool IsValid(Uri uri) => uri.IsAbsoluteUri && uri.Scheme is "http" or "https"
        && uri.UserInfo.Length == 0 && uri.Host.Length > 0;
}

public sealed record ImageDraft(string Prompt, IReadOnlyList<ImageReference> References, ImageFile? Mask = null, ImageFile? Markup = null);
public sealed record GeneratedImage(byte[] Bytes, string Extension);
public sealed record ImageBatch(IReadOnlyList<GeneratedImage> Images, IReadOnlyList<string> Warnings, string ModelId,
    DateTimeOffset Timestamp, System.Text.Json.Nodes.JsonObject Response, System.Text.Json.Nodes.JsonObject Options);

public static class ImageRoutes
{
    public const int VercelLimit = 20;
    public const int NativeLimit = 10;
    public const int FileLimit = 20 * 1024 * 1024;
    public const int InputLimit = 40 * 1024 * 1024;

    public static string Path(this ImageRoute route) => route switch
    {
        ImageRoute.ApiImages => "api/images",
        ImageRoute.Generations => "v1/images/generations",
        ImageRoute.Edits => "v1/images/edits",
        _ => throw new ArgumentOutOfRangeException(nameof(route))
    };

    public static string Provider(string model) => model.Split('/', 2)[0];
    public static bool IsDallE(string model) => model is "openai/dall-e-2" or "openai/dall-e-3";
    public static bool CanEdit(ImageRoute route, string model) => route != ImageRoute.Generations
        && model != "openai/dall-e-3" && !model.StartsWith("google/imagen-", StringComparison.Ordinal);
    public static bool CanUseMarkup(ImageRoute route, string model) => CanEdit(route, model) && !IsDallE(model)
        && (route == ImageRoute.Edits || Provider(model) == "openai");

    public static string[] Fidelities(string model) => IsDallE(model) || Regex.IsMatch(model, "^openai/gpt-image-2(?:[.-]|$)") ? []
        : model == "openai/gpt-image-1-mini" ? ["low"] : ["low", "high"];

    public static bool ValidSize(string? size) => size is null || Regex.IsMatch(size, @"\A(?:auto|[1-9][0-9]{0,4}x[1-9][0-9]{0,4})\z");
    public static bool ValidAspectRatio(string? ratio) => ratio is null || Regex.IsMatch(ratio, @"\A[1-9][0-9]{0,3}:[1-9][0-9]{0,3}\z");

    public static string? Issue(ImageRoute route, string? model, ImageDraft draft, ImageSettings settings)
    {
        var count = settings.Count(route);
        var references = draft.References.Count;
        var edit = route == ImageRoute.Edits || references > 0;
        var markup = edit && model is not null && CanUseMarkup(route, model) ? draft.Markup : null;
        if (route == ImageRoute.Generations && draft.Mask is not null) return "Remove the mask or choose an image edit route.";
        if (route == ImageRoute.Generations && references > 0) return "Remove attachments or choose an image edit route.";
        if (route == ImageRoute.Edits && references == 0) return "Add a reference image to edit.";
        if (draft.Mask is not null && references == 0) return "A mask requires a reference image.";
        if (model is not null && (edit || draft.Mask is not null) && !CanEdit(route, model)) return "This model does not support image editing.";
        if (model is not null && draft.Mask is not null && Provider(model) == "google") return "This model does not support image masks.";
        if (draft.Mask is not null && markup is not null) return "Choose either a mask or a markup image, not both.";
        if (count < 1 || count > (route == ImageRoute.ApiImages ? VercelLimit : NativeLimit)) return "Check the number of images in Image settings.";
        if (route == ImageRoute.ApiImages && (settings.Vercel.MaxPerCall is < 1 or > VercelLimit
            || !ValidSize(settings.Vercel.Size) || !ValidAspectRatio(settings.Vercel.AspectRatio))
            || route != ImageRoute.ApiImages && !ValidSize(settings.Native.Size)) return "Check the size, aspect ratio, or batch limit in Image settings.";
        if (model is not null && !IsDallE(model) && (route != ImageRoute.ApiImages || Provider(model) == "openai"))
        {
            if (route != ImageRoute.ApiImages && settings.OpenAI.Format == "svg" && count != 1) return "SVG output requires one image.";
            if (settings.OpenAI.Format == "gif" && draft.Mask is not null) return "GIF output does not support masks.";
            if (route == ImageRoute.Generations && settings.OpenAI.Format == "svg" && settings.OpenAI.SvgEffort is not null
                && string.IsNullOrWhiteSpace(settings.OpenAI.SvgModel)) return "Choose an SVG model to use SVG reasoning.";
        }
        return null;
    }

    public static IEnumerable<int> Batches(ImageRoute route, string model, ImageSettings settings)
    {
        var count = settings.Count(route);
        if (route != ImageRoute.ApiImages) { yield return count; yield break; }
        var modelLimit = model.StartsWith("google/imagen-", StringComparison.Ordinal) ? 4
            : Provider(model) == "openai" && model != "openai/dall-e-3" ? 10 : 1;
        var batch = Math.Clamp(settings.Vercel.MaxPerCall ?? VercelLimit, 1, modelLimit);
        for (var remaining = count; remaining > 0; remaining -= batch) yield return Math.Min(remaining, batch);
    }
}

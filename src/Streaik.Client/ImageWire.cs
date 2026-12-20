using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Streaik.Client;

internal static class ImageWire
{
    internal const int MaxResponseBytes = 128 * 1024 * 1024;
    private const int MaxEncodedImage = 40 * 1024 * 1024;

    internal static HttpContent Request(ImageRoute route, string model, ImageDraft draft, ImageSettings settings, int count, out JsonObject savedOptions)
    {
        if (string.IsNullOrWhiteSpace(draft.Prompt)) throw new ClientFailure("Enter an image prompt.");
        if (ImageRoutes.Issue(route, model, draft, settings) is { } issue) throw new ClientFailure(issue);
        if (!ImageRoutes.Batches(route, model, settings).Contains(count)) throw new ClientFailure("Invalid image batch size.");

        var edit = route == ImageRoute.Edits || draft.References.Count > 0;
        var markup = edit && ImageRoutes.CanUseMarkup(route, model) ? draft.Markup : null;
        long fileBytes = 0;
        foreach (var input in draft.References.Concat([draft.Mask, markup]).OfType<ImageReference>())
        {
            if (input is ImageLink link && ImageLink.IsValid(link.Url)) continue;
            if (input is not ImageFile file || file.Bytes.Length is 0 or > ImageRoutes.FileLimit
                || !Regex.IsMatch(file.MediaType, @"\Aimage/[a-zA-Z0-9.+-]+\z"))
                throw new ClientFailure("Choose an image file up to 20 MB, or an HTTP or HTTPS URL without credentials.");
            fileBytes += file.Bytes.Length;
        }
        if (fileBytes > ImageRoutes.InputLimit) throw new ClientFailure("Image attachments must total 40 MB or less.");

        var provider = ImageRoutes.Provider(model);
        var body = new Dictionary<string, object> { ["model"] = model, ["prompt"] = draft.Prompt.Trim(), ["n"] = count };
        var options = route != ImageRoute.ApiImages || provider == "openai"
            ? OpenAIFields(model, settings.OpenAI, edit) : new Dictionary<string, object>();
        if (settings.ByProvider?.GetValueOrDefault(provider) is { } configuration)
            foreach (var (name, value) in configuration)
                if (!new[] { "model", "prompt", "n", "size", "files", "images", "mask", "markup", "stream" }.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    if (provider == "openai" && name == "svg")
                    {
                        if (settings.OpenAI.Format == "svg" && value is JsonObject extras)
                        {
                            var configured = JsonSerializer.SerializeToNode(options.GetValueOrDefault(name)) as JsonObject ?? new();
                            options[name] = AgentProviderOptions.ApplyChanges(configured, new(), extras);
                        }
                        continue;
                    }
                    options[name] = value is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : value!;
                }

        // Capture the exact scalar options sent, using the Vercel envelope for native routes too.
        Add(body, "size", route == ImageRoute.ApiImages ? settings.Vercel.Size : settings.Native.Size);
        if (route == ImageRoute.ApiImages)
        {
            if (provider != "openai") Add(body, "aspectRatio", settings.Vercel.AspectRatio);
            if (provider is not ("openai" or "google")) Add(body, "seed", settings.Vercel.Seed);
        }
        savedOptions = JsonSerializer.SerializeToNode(body)!.AsObject();
        savedOptions.Remove("model");
        savedOptions.Remove("prompt");
        if (options.Count > 0)
            savedOptions["providerOptions"] = new JsonObject { [provider] = JsonSerializer.SerializeToNode(options) };

        if (route == ImageRoute.ApiImages)
        {
            if (draft.References.Count > 0) body["files"] = draft.References.Select(input => input is ImageLink link
                ? (object)new { type = "url", url = link.Url.AbsoluteUri } : VercelFile((ImageFile)input)).ToArray();
            if (draft.Mask is { } mask) body["mask"] = VercelFile(mask);
            if (markup is not null) options["markup"] = NativeReference(markup);
            if (options.Count > 0) body["providerOptions"] = new Dictionary<string, object> { [provider] = options };
        }
        else
        {
            foreach (var (key, value) in options) body[key] = value;
            if (route == ImageRoute.Generations)
            {
                // GPT Image already returns base64 and rejects response_format.
                if (ImageRoutes.IsDallE(model)) body["response_format"] = "b64_json";
            }
            else if (markup is null && draft.References.All(input => input is ImageFile))
            {
                var form = new MultipartFormDataContent();
                foreach (var (key, value) in body)
                    form.Add(new StringContent(value is string text ? text : JsonSerializer.Serialize(value)), key);
                foreach (var file in draft.References.Cast<ImageFile>()) AddFile(form, "image[]", file);
                if (draft.Mask is { } mask) AddFile(form, "mask", mask);
                return form;
            }
            else
            {
                body["images"] = draft.References.Select(NativeReference).ToArray();
                if (draft.Mask is { } mask) body["mask"] = NativeReference(mask);
                if (markup is not null) body["markup"] = NativeReference(markup);
            }
        }
        return JsonContent.Create(body);
    }

    private static Dictionary<string, object> OpenAIFields(string model, OpenAIImageSettings settings, bool edit)
    {
        var fields = new Dictionary<string, object>();
        if (ImageRoutes.IsDallE(model))
        {
            if (model == "openai/dall-e-3" && !edit)
            {
                Add(fields, "quality", settings.DallEQuality);
                Add(fields, "style", settings.DallEStyle);
            }
            return fields;
        }
        Add(fields, "output_format", settings.Format);
        Add(fields, "quality", settings.Quality);
        Add(fields, "background", settings.Background);
        Add(fields, "moderation", settings.Moderation);
        Add(fields, "complexity", settings.Complexity);
        if (settings.Format is "jpeg" or "webp") Add(fields, "output_compression", settings.Compression);
        if (edit && ImageRoutes.Fidelities(model).Contains(settings.Fidelity)) Add(fields, "input_fidelity", settings.Fidelity);
        if (settings.Format == "gif")
        {
            Add(fields, "frame_count", settings.FrameCount);
            Add(fields, "frame_duration_ms", settings.FrameDuration);
        }
        if (settings.Format == "svg")
        {
            var svg = new Dictionary<string, object>();
            Add(svg, "model", settings.SvgModel);
            if (settings.SvgEffort is { } effort) svg["reasoning"] = new { effort };
            if (svg.Count > 0) fields["svg"] = svg;
        }
        return fields;
    }

    private static void Add(Dictionary<string, object> fields, string key, object? value)
    {
        if (value is not null) fields[key] = value;
    }

    private static object VercelFile(ImageFile file) => new { type = "file", mediaType = file.MediaType, data = Convert.ToBase64String(file.Bytes) };
    private static object NativeReference(ImageReference input) => new
    {
        image_url = input is ImageLink link ? link.Url.AbsoluteUri : DataUrl((ImageFile)input)
    };
    private static string DataUrl(ImageFile file) => $"data:{file.MediaType};base64,{Convert.ToBase64String(file.Bytes)}";
    private static void AddFile(MultipartFormDataContent form, string field, ImageFile file)
    {
        var content = new ByteArrayContent(file.Bytes);
        content.Headers.ContentType = new(file.MediaType);
        form.Add(content, field, file.FileName);
    }

    internal static ImageBatch Read(ImageRoute route, JsonElement result, string model, JsonObject options)
    {
        var vercel = route == ImageRoute.ApiImages;
        var data = Property(result, vercel ? "images" : "data");
        if (data.ValueKind != JsonValueKind.Array || data.GetArrayLength() is 0 or > ImageRoutes.VercelLimit) throw Invalid();
        var images = data.EnumerateArray().Select(item => Decode(vercel ? String(item) : String(Property(item, "b64_json")))).ToArray();
        if (!vercel) return ReadNative(result, data, model, images, options);

        var metadata = Property(result, "response");
        var warnings = Property(result, "warnings");
        var modelId = String(Property(metadata, "modelId"));
        if (warnings.ValueKind != JsonValueKind.Array || string.IsNullOrWhiteSpace(modelId)
            || !DateTimeOffset.TryParse(String(Property(metadata, "timestamp")), out var timestamp)) throw Invalid();
        var messages = warnings.EnumerateArray().Select(Warning).Where(text => !string.IsNullOrWhiteSpace(text))
            .Select(text => text!.Length > 500 ? text[..500] : text).Distinct().Take(10).ToArray();
        // The gateway's nested response metadata is part of the Vercel result, not HTTP transport headers.
        var response = CopyProperties(result, "images", "headers", "response");
        var details = CopyProperties(metadata);
        MediaResponseHeaders.RetainSafe(details);
        response["response"] = details;
        return new(images, messages, modelId, timestamp, response, options);
    }

    private static ImageBatch ReadNative(JsonElement result, JsonElement data, string model, GeneratedImage[] images, JsonObject options)
    {
        var timestamp = DateTimeOffset.UtcNow;
        if (Property(result, "created") is { ValueKind: JsonValueKind.Number } created && created.TryGetInt64(out var seconds) && seconds > 0)
        {
            if (seconds > DateTimeOffset.MaxValue.ToUnixTimeSeconds()) throw Invalid();
            timestamp = DateTimeOffset.FromUnixTimeSeconds(seconds);
        }
        var response = new JsonObject
        {
            ["warnings"] = new JsonArray(),
            ["response"] = new JsonObject { ["modelId"] = model, ["timestamp"] = timestamp }
        };
        var providers = new JsonObject();
        if (Number(Property(result, "cost")) is { } cost) providers["gateway"] = new JsonObject { ["cost"] = cost };
        var native = CopyProperties(result, "data", "created", "cost", "usage", "headers");
        var outputs = new JsonArray(data.EnumerateArray().Select(item => (JsonNode?)CopyProperties(item, "b64_json", "url", "headers")).ToArray());
        if (outputs.Any(item => item is JsonObject { Count: > 0 })) native["images"] = outputs;
        if (Property(result, "usage") is { ValueKind: JsonValueKind.Object } usage)
        {
            var normalized = new JsonObject();
            foreach (var (key, name) in new[] { ("input_tokens", "inputTokens"), ("output_tokens", "outputTokens"), ("total_tokens", "totalTokens") })
                if (Property(usage, key) is { ValueKind: JsonValueKind.Number } token && token.TryGetInt64(out var count) && count >= 0)
                    normalized[name] = count;
            response["usage"] = normalized;
            var details = CopyProperties(usage, "input_tokens", "output_tokens", "total_tokens");
            if (details.Count > 0) native["usage"] = details;
        }
        if (native.Count > 0) providers[ChatDecisions.QualifiedProvider(model) ?? "openai"] = native;
        if (providers.Count > 0) response["providerMetadata"] = providers;
        return new(images, [], model, timestamp, response, options);
    }

    private static JsonObject CopyProperties(JsonElement value, params string[] excluded)
    {
        var copy = new JsonObject();
        foreach (var property in value.EnumerateObject())
            if (!excluded.Contains(property.Name, StringComparer.OrdinalIgnoreCase)) copy[property.Name] = property.Value.Deserialize<JsonNode>();
        return copy;
    }

    private static double? Number(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number)
        && double.IsFinite(number) ? number : null;

    private static string? Warning(JsonElement value)
    {
        if (String(value)?.Trim() is { Length: > 0 } text) return text;
        if (String(Property(value, "message"))?.Trim() is { Length: > 0 } message) return message;
        var details = String(Property(value, "details"));
        return String(Property(value, "type")) is { } type && String(Property(value, "feature")) is { } feature
            ? $"{type}: {feature}. {details}".TrimEnd() : details;
    }

    private static GeneratedImage Decode(string? value)
    {
        if (value is null) throw new ClientFailure("The service did not return embedded images for this route and model.");
        var encoded = value.AsSpan();
        if (encoded.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = encoded.IndexOf(',');
            if (comma < 0 || !encoded[..comma].StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)
                || !encoded[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase)) throw Invalid();
            encoded = encoded[(comma + 1)..];
        }
        if (encoded.Length is 0 or > MaxEncodedImage) throw Invalid();
        var bytes = new byte[(encoded.Length + 3) / 4 * 3];
        if (!Convert.TryFromBase64Chars(encoded, bytes, out var written) || written == 0) throw Invalid();
        Array.Resize(ref bytes, written);
        return new(bytes, Extension(bytes) ?? throw new ClientFailure("The service returned an unsupported image format."));
    }

    private static string? Extension(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a })) return ".png";
        if (bytes.StartsWith(new byte[] { 0xff, 0xd8, 0xff })) return ".jpg";
        if (bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8)) return ".gif";
        if (bytes.StartsWith("BM"u8)) return ".bmp";
        if (bytes.Length >= 12 && bytes.StartsWith("RIFF"u8) && bytes[8..].StartsWith("WEBP"u8)) return ".webp";
        if (bytes.Length >= 12 && bytes[4..].StartsWith("ftyp"u8) && (bytes[8..12].SequenceEqual("avif"u8) || bytes[8..12].SequenceEqual("avis"u8))) return ".avif";
        return Regex.IsMatch(Encoding.UTF8.GetString(bytes[..Math.Min(bytes.Length, 1024)]), @"\A[\s\uFEFF]*(?:<\?xml\b[^>]*\?>\s*)?<svg\b") ? ".svg" : null;
    }

    private static JsonElement Property(JsonElement value, string key) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var property) ? property : default;
    private static string? String(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static ClientFailure Invalid() => new("The service returned an invalid image response.");
}

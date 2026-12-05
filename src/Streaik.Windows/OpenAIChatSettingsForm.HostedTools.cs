using System.Text.Json.Nodes;

namespace Streaik.Windows;

internal sealed partial class OpenAIChatSettingsForm
{
    private void WebSearch()
    {
        var web = Tool("web_search");
        OptionalCard("web_search", "Web search", "Web search", web, () => new() { ["search_context_size"] = "medium" }, fields =>
        {
            ChoicePair(fields, ("Search context size", web.At("search_context_size"), Levels), ("Return token budget", web.At("return_token_budget"), ["unlimited"]));
            var filters = web.At("filters");
            var domains = filters.At("allowed_domains");
            fields.List("Allowed web domains", new(() => domains.Read(), next =>
            {
                domains.Write(next);
                if (filters.Object is { Count: 0 }) filters.Write(null);
            }));
            var location = web.At("user_location");
            Locations(fields, key =>
            {
                var field = location.At(key);
                return new(field.Read, next =>
                {
                    field.Write(next);
                    if (location.Object is not { } current) return;
                    if (!current.Any(item => item.Key != "type")) location.Write(null);
                    else if (!current.ContainsKey("type")) current["type"] = "approximate";
                });
            });
            var external = web.At("external_web_access");
            fields.Toggle("External web access", () => external.Flag != false, on => external.Write(on ? null : JsonValue.Create(false)));
            fields.Pair(left => Include(left, "web_search_call.action.sources", "Include web sources"), right => Include(right, "web_search_call.results", "Include web search results"));

            var contentTypes = web.At("search_content_types");
            var imageSettings = web.At("image_settings");
            bool Includes(string type) => contentTypes.Array is { Count: > 0 } ? contentTypes.HasMember(type) : type == "text";
            void SetContentType(string type, bool on)
            {
                if (contentTypes.Array is not { Count: > 0 }) contentTypes.Write(new JsonArray("text"));
                contentTypes.ToggleMember(type, on);
                if (contentTypes.Array is { Count: 1 } && Includes("text")) contentTypes.Write(null);
                if (!Includes("image")) imageSettings.Write(null);
            }
            bool CanToggle(string type) => !Includes(type) || contentTypes.Array is { Count: > 1 };
            fields.Pair(left => left.Toggle("Search text", () => Includes("text"), on => SetContentType("text", on), enabled: () => CanToggle("text")),
                right => right.Toggle("Search images", () => Includes("image"), on => SetContentType("image", on), enabled: () => CanToggle("image")));
            fields.When(() => Includes("image"), active => active.Pair(
                left => left.Integer("Maximum image search results", imageSettings.At("max_results"), 1),
                right => right.Toggle("Include image captions", () => imageSettings.At("caption").Flag == true, on => imageSettings.At("caption").Write(on))));
        });

    }

    private void ImageGeneration()
    {
        var image = Tool("image_generation");
        OptionalCard("image_generation", "Image generation", "Image generation", image, () => new(), fields =>
        {
            ChoicePair(fields, ("Image model", image.At("model"), ["gpt-image-2.6-sunburst", "gpt-image-2.6-flare", "gpt-image-2.5-sunburst", "gpt-image-2.5-flare", "gpt-image-2"]),
                ("Image action", image.At("action"), ["auto", "generate", "edit"]));
            ChoicePair(fields, ("Image quality", image.At("quality"), ["auto", "low", "medium", "high", "xhigh", "max"]),
                ("Image moderation", image.At("moderation"), ["auto", "low"]));
            ChoicePair(fields, ("Image background", image.At("background"), ["auto", "transparent", "opaque"]),
                ("Image size", image.At("size"), ["auto", "1024x1024", "1024x1536", "1536x1024"]));
            var format = image.At("output_format");
            fields.Pair(left => left.Choice("Image output format", format, "png", "jpeg", "webp", "gif", "svg"),
                right => right.Integer("Partial images", image.At("partial_images"), 0, 3));
            fields.Pair(left => left.Integer("Image output compression", image.At("output_compression"), 0, 100),
                right => right.Choice("Image complexity", image.At("complexity"), Levels));
            fields.When(() => format.Text == "gif", gif => gif.Pair(left => left.Integer("Frame count", image.At("frame_count"), 1),
                right => right.Integer("Frame duration (ms)", image.At("frame_duration_ms"), 1)));

            var svg = image.At("svg");
            fields.Toggle("Configure SVG generation", () => svg.Object is not null, on => svg.Write(on ? new JsonObject() : null));
            fields.When(() => svg.Object is not null, active => active.Pair(left => left.Text("SVG model", svg.At("model")), right =>
            {
                var reasoning = svg.At("reasoning");
                var effort = reasoning.At("effort");
                right.Choice("SVG reasoning effort", new(effort.Read, next =>
                {
                    if (next is null) reasoning.Write(null); else effort.Write(next);
                }), Efforts);
            }));
        });
    }

    private void FileSearch()
    {
        var file = Tool("file_search");
        OptionalCard("file_search", "File search", "File search", file, () => new() { ["max_num_results"] = 10, ["vector_store_ids"] = new JsonArray() }, fields =>
        {
            fields.List("File search vector store IDs (one per line)", file.At("vector_store_ids"), keepEmpty: true);
            fields.Pair(left => left.Integer("Maximum file search results", file.At("max_num_results"), 1, 50),
                right => Include(right, "file_search_call.results", "Include file search results"));
        });
    }
}

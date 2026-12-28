using System.Text.Json.Nodes;

namespace Streaik.Windows;

internal sealed partial class OpenAIChatSettingsForm
{
    private void WebSearch()
    {
        var title = L.Text("WebSearch");
        OptionalCard("web_search", title, title, Tool("web_search"), () => new() { ["search_context_size"] = "medium" }, (fields, web) =>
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
        var title = L.Text("ImageGeneration");
        OptionalCard("image_generation", title, title, Tool("image_generation"), () => new(), (fields, image) =>
        {
            ChoicePair(fields, (L.Text("Model"), image.At("model"), ["gpt-image-2.6-sunburst", "gpt-image-2.6-flare", "gpt-image-2.5-sunburst", "gpt-image-2.5-flare", "gpt-image-2"]),
                (L.Text("Action"), image.At("action"), ["auto", "generate", "edit"]));
            ChoicePair(fields, (L.Text("Quality"), image.At("quality"), ["auto", "low", "medium", "high", "xhigh", "max"]),
                (L.Text("Moderation"), image.At("moderation"), ["auto", "low"]));
            ChoicePair(fields, (L.Text("Background"), image.At("background"), ["auto", "transparent", "opaque"]),
                (L.Text("Size"), image.At("size"), ["auto", "1024x1024", "1024x1536", "1536x1024"]));
            var format = image.At("output_format");
            fields.Pair(left => left.Choice(L.Text("Format"), format, "png", "jpeg", "webp", "gif", "svg"),
                right => right.Integer(L.Text("PartialImages"), image.At("partial_images"), 0, 3));
            fields.Pair(left => left.Integer(L.Text("Compression"), image.At("output_compression"), 0, 100),
                right => right.Choice(L.Text("Complexity"), image.At("complexity"), Levels));
            fields.When(() => format.Text == "gif", gif => gif.Pair(left => left.Integer(L.Text("FrameCount"), image.At("frame_count"), 1),
                right => right.Integer(L.Text("FrameDurationMs"), image.At("frame_duration_ms"), 1)));

            var svg = image.At("svg");
            fields.Toggle("SVG", () => svg.Object is not null, on => svg.Write(on ? new JsonObject() : null));
            fields.When(() => svg.Object is not null, active => active.Pair(left => left.Text(L.Text("SVGModel"), svg.At("model")), right =>
            {
                var reasoning = svg.At("reasoning");
                var effort = reasoning.At("effort");
                right.Choice(L.Text("SVGEffort"), new(effort.Read, next =>
                {
                    if (next is null) reasoning.Write(null); else effort.Write(next);
                }), Efforts);
            }));
        });
    }

    private void FileSearch()
    {
        OptionalCard("file_search", "File search", "File search", Tool("file_search"),
            () => new() { ["max_num_results"] = 10, ["vector_store_ids"] = new JsonArray() }, (fields, file) =>
        {
            fields.List("File search vector store IDs (one per line)", file.At("vector_store_ids"), keepEmpty: true);
            fields.Pair(left => left.Integer("Maximum file search results", file.At("max_num_results"), 1, 50),
                right => Include(right, "file_search_call.results", "Include file search results"));
        });
    }
}

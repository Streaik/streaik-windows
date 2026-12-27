using System.Text.Json;

namespace Streaik.Client;

public static class ImageModelSelection
{
    public static (CatalogItem[] Models, string? Issue) Eligible(IReadOnlyList<CatalogItem> selected, ImageRoute route, ImageDraft draft, ImageSettings settings)
    {
        if (selected.Count == 0) return ([], "Choose an image model.");
        var candidates = new List<CatalogItem>(selected.Count);
        string? firstIssue = null;
        foreach (var model in selected)
        {
            if (ImageRoutes.Issue(route, model.Id, draft, settings) is { } issue) firstIssue ??= issue;
            else candidates.Add(model);
        }
        return (candidates.ToArray(), candidates.Count == 0 ? firstIssue : null);
    }

    public static DecisionRequest Request(DecisionEndpoint endpoint, string selectorModel, string instructions,
        IReadOnlyList<CatalogItem> candidates, ImageRoute route, ImageDraft draft, ImageSettings settings)
    {
        string Encode(object value) => JsonSerializer.Serialize(value, ChatWire.Json);
        var vercel = route == ImageRoute.ApiImages;
        // Just the prompt and request shape, never reference links, filenames, masks or file bytes.
        var input = JsonSerializer.SerializeToElement(new
        {
            draft.Prompt, operation = route == ImageRoute.Edits || draft.References.Count > 0 ? "edit" : "generate",
            route = "/" + route.Path(), references = draft.References.Count, mask = draft.Mask is not null, markup = draft.Markup is not null,
            size = vercel ? settings.Vercel.Size : settings.Native.Size, aspectRatio = vercel ? settings.Vercel.AspectRatio : null,
            count = settings.Count(route)
        }, ChatWire.Json);
        return new(endpoint, selectorModel, instructions, candidates.Select(model => new DecisionOption(model.Id, Encode(new
        {
            name = ModelPickerPresentation.Label(model), provider = ImageRoutes.Provider(model.Id), model.Description, model.Tags,
            supportsEditing = ImageRoutes.CanEdit(route, model.Id), supportsMarkup = ImageRoutes.CanUseMarkup(route, model.Id)
        }))).ToArray(), input);
    }
}

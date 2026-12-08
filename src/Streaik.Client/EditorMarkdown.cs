using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Client.PortableConversations;

namespace Streaik.Client;

public sealed record EditorMarkdown(string Name, string Text)
{
    internal const string Field = "streaikMarkdownPreview";

    internal static EditorMarkdown? From(JsonElement part, string name, JsonElement input, JsonElement output)
    {
        if (!EditorTools.IsNativeName(name) && !EditorTools.IsCanvasName(name) || String(part, "state") != "output-available"
            || Value(part, "errorText").ValueKind == JsonValueKind.String || Value(part, "providerExecuted").ValueKind == JsonValueKind.True
            || ToolOutputView.IsErrorResult(output) || name == EditorTools.ApplyPatch && String(output, "status") != "completed") return null;
        try
        {
            var snapshot = Value(Value(part, "toolMetadata"), Field);
            if (String(snapshot, "name") is { } file && String(snapshot, "text") is { } text && EditorFiles.Name(file) == file)
                return EditorFiles.Preview(file, text);

            // For older transcripts only creates have enough data to recover the file as it was then.
            var patch = name == EditorTools.ApplyPatch;
            var canvas = name == "local_canvas_create";
            var operation = patch ? Value(input, "operation") : input;
            if (patch ? String(operation, "type") != "create_file" : !canvas && (EditorTools.IsCanvasName(name) || String(input, "command") != "create"))
                return null;
            file = EditorFiles.Name(String(operation, "path"), allowInitialSlash: !patch, canvas);
            var message = patch ? String(output, "output") : canvas ? String(Value(output, "structuredContent"), "text")
                : output.ValueKind == JsonValueKind.String ? output.GetString() : null;
            return message == $"Created {file}." ? EditorFiles.Preview(file, patch
                ? EditorDiff.Apply("", EditorFiles.Text(operation, "diff"), create: true) : EditorFiles.Text(input, "file_text")) : null;
        }
        catch (ClientFailure) { return null; }
    }

    internal static UIMessagePart Strip(UIMessagePart part)
    {
        var value = Element(part);
        var metadata = Value(value, "toolMetadata");
        if (metadata.ValueKind != JsonValueKind.Object || !metadata.TryGetProperty(Field, out _)) return part;
        var fields = ToolOutputView.Fields(value, "toolMetadata");
        var retained = ToolOutputView.Fields(metadata, Field);
        if (retained.Count != 0) fields.Add("toolMetadata", retained);
        return Part(JsonSerializer.SerializeToElement(fields, Json));
    }
}

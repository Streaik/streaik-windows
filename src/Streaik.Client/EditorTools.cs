using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Vercel.Models;
using static Streaik.Client.PortableConversations;

namespace Streaik.Client;

internal static class EditorTools
{
    internal const string ApplyPatch = "apply_patch";
    internal const int ArgumentLimit = 512 * 1024;
    private static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value, Json);
    internal static bool IsNativeName(string name) => name is ApplyPatch or "str_replace_editor" or "str_replace_based_edit_tool";
    internal static bool IsCanvasName(string name) => name is "local_canvas_read" or "local_canvas_create" or "local_canvas_insert" or "local_canvas_replace";
    internal static bool HasLargerArguments(string? name) => name is not null && (IsNativeName(name) || IsCanvasName(name));

    internal static LocalPlugin Canvas { get; } = new("local-canvas", "Canvas", "Read and edit Markdown in your local Files folder.", [
        CanvasTool("read", "view", "Read a Markdown file with line numbers, or list the editable Markdown files.",
            """{"start_line":{"type":"integer","minimum":1},"end_line":{"type":"integer","minimum":-1,"description":"Last line (inclusive), or -1 for the end."}}"""),
        CanvasTool("create", "create", "Create a Markdown file in Files without overwriting an existing file.",
            """{"file_text":{"type":"string","maxLength":64000,"description":"Full Markdown content."}}""", "file_text"),
        CanvasTool("insert", "insert", "Insert Markdown after a line in an existing Markdown file.",
            """{"insert_line":{"type":"integer","minimum":0,"description":"Insert after this line, or use 0 to prepend."},"insert_text":{"type":"string","maxLength":64000}}""", "insert_line", "insert_text"),
        CanvasTool("replace", "str_replace", "Replace one exact occurrence of text in a Markdown file.",
            """{"old_str":{"type":"string","minLength":1,"maxLength":64000},"new_str":{"type":"string","maxLength":64000,"description":"Use an empty string to remove the match."}}""", "old_str", "new_str")
    ]);

    private static LocalTool CanvasTool(string action, string command, string description, string fields, params string[] required)
    {
        var properties = JsonNode.Parse(fields)!.AsObject();
        properties["path"] = new JsonObject { ["type"] = "string", ["maxLength"] = 160,
            ["description"] = "Exact Markdown file name in Files; .md is optional. Use / to list files when reading." };
        var schema = Element(new { type = "object", additionalProperties = false, properties, required = (string[])["path", .. required] });
        return new("local_canvas_" + action, description, schema, async (input, context, token) =>
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in input.EnumerateObject())
                if (!seen.Add(field.Name) || !properties.ContainsKey(field.Name) ||
                    field.Value.ValueKind == JsonValueKind.String && field.Value.GetString()!.Length > 64_000)
                    throw new ClientFailure("Unknown, duplicate, or oversized Canvas argument.");
            if (required.Any(field => !seen.Contains(field))) throw new ClientFailure("Missing Canvas argument.");
            return await new EditorFiles(context.State.Documents(context.Profile)).EditAsync(input, command, null, token);
        }) { Editor = true, DisplayName = "Canvas " + action, Source = "Files" };
    }

    internal static LocalTool? Native(ChatProtocol protocol, ChatProviderRequest? settings, bool enabled)
    {
        if (!enabled || settings is null || Value(settings.Options, "tools") is not { ValueKind: JsonValueKind.Array } tools) return null;
        foreach (var tool in tools.EnumerateArray())
        {
            var type = String(tool, "type");
            if (settings.Provider == "openai" && protocol is (ChatProtocol.ApiChat or ChatProtocol.Responses) && type == ApplyPatch)
                return new(ApplyPatch, "Edit a text file in Files.", default, async (input, context, token) =>
                    await new EditorFiles(context.State.Documents(context.Profile)).PatchAsync(input, token))
                    { Editor = true, NativeEditorType = type, DisplayName = "Apply Patch", Source = "Files" };
            if (settings.Provider != "anthropic" || protocol is not (ChatProtocol.ApiChat or ChatProtocol.Messages)) continue;
            var name = type switch
            {
                "text_editor_20250124" => "str_replace_editor",
                "text_editor_20250429" or "text_editor_20250728" => "str_replace_based_edit_tool",
                _ => null
            };
            if (name is null || String(tool, "name") != name) continue;
            var max = Value(tool, "max_characters");
            var limit = type == "text_editor_20250728" && max.ValueKind == JsonValueKind.Number && max.TryGetInt32(out var n) ? n : (int?)null;
            return new(name, "View or edit text in Files.", default, async (input, context, token) =>
                await new EditorFiles(context.State.Documents(context.Profile)).EditAsync(input, null, limit, token))
                { Editor = true, NativeEditorType = type, DisplayName = "Text Editor", Source = "Files" };
        }
        return null;
    }

    internal static IReadOnlyList<LocalTool> WithNative(IReadOnlyList<LocalTool> tools, LocalTool? native) =>
        native is null ? tools : [.. tools.Where(tool => tool.Name != native.Name), native];

    internal static async ValueTask<(JsonElement? Output, string? Error)> ExecuteAsync(LocalTool tool, JsonElement input,
        LocalToolContext context, CancellationToken token, Action<EditorMarkdown>? capture)
    {
        try
        {
            if (input.ValueKind != JsonValueKind.Object || input.GetRawText().Length > ArgumentLimit)
                throw new ClientFailure("Editor arguments exceeded the supported size.");
            var result = (EditorFiles.Result)await tool.Run(input, context, token);
            var output = tool.NativeEditorType is null ? Element(new { content = Array.Empty<object>(), structuredContent = new { text = result.Text } })
                : tool.Name == ApplyPatch ? Element(new { status = "completed", output = result.Text }) : Element(result.Text);
            if (result.Preview is { } preview) capture?.Invoke(preview);
            return (output, null);
        }
        catch (ClientFailure failure)
        {
            var error = EditorFiles.Truncate(failure.Message, 2048);
            return tool.NativeEditorType == ApplyPatch ? (Element(new { status = "failed", output = error }), null) : (null, error);
        }
    }

    internal static bool IsPatchCall(ToolInvocationPart call) => call.Input is JsonElement input
        && String(input, "callId") == call.ToolCallId && String(input, "itemId") is { Length: > 0 and <= 256 }
        && Value(input, "operation").ValueKind == JsonValueKind.Object;

    internal static object PatchCall(ToolInvocationPart call)
    {
        var input = (JsonElement)call.Input!;
        return new { type = "apply_patch_call", id = String(input, "itemId"), call_id = call.ToolCallId, status = "completed", operation = Value(input, "operation") };
    }

    internal static object PatchOutput(ToolInvocationPart call)
    {
        var result = call.Output is JsonElement output ? output : default;
        var status = call.ErrorText is null && String(result, "status") == "completed" ? "completed" : "failed";
        return new { type = "apply_patch_call_output", call_id = call.ToolCallId, status,
            output = call.ErrorText ?? String(result, "output") ?? "Apply Patch failed." };
    }
}

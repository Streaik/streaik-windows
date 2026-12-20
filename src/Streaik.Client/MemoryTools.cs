using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Client.PortableConversations;

namespace Streaik.Client;

internal static class MemoryTools
{
    internal const string Name = "memory", NativeType = "memory_20250818", ReadName = "local_memory_view";
    private const string PathSchema = """{"type":"string","maxLength":240,"description":"Virtual path under /memories. Use /memories to list the root."}""";
    private const string TextSchema = """{"type":"string","maxLength":262144}""";

    internal static LocalPlugin Plugin { get; } = new("local-memory", "Memory", "Read and manage local memory shared across conversations.", [
        Tool("view", "List or read persistent local memory. Check /memories for context; PNG and JPEG can be read on compatible routes.",
            """ "view_range":{"type":"array","minItems":2,"maxItems":2,"items":{"type":"integer"},"description":"Optional one-based inclusive line range; use -1 for the end."} """, "path"),
        Tool("create", "Create a persistent local text memory file without overwriting an existing file.", $"\"file_text\":{TextSchema}", "path", "file_text"),
        Tool("str_replace", "Replace one exact match in a local memory file. Omit new_str to remove the match.", $"\"old_str\":{TextSchema},\"new_str\":{TextSchema}", "path", "old_str"),
        Tool("insert", "Insert text after a line in a local memory file. Use 0 to prepend.",
            $"\"insert_line\":{{\"type\":\"integer\",\"minimum\":0}},\"insert_text\":{TextSchema}", "path", "insert_line", "insert_text"),
        Tool("delete", "Delete a local memory file or directory recursively. The root is protected.", "", "path"),
        Tool("rename", "Move a local memory file or directory without overwriting the destination. The root is protected.",
            $"\"old_path\":{PathSchema},\"new_path\":{PathSchema}", "old_path", "new_path")
    ]) { LabelResource = "Memory" };

    private static LocalTool Tool(string command, string description, string fields, params string[] required)
    {
        var properties = JsonDocument.Parse((command == "rename" ? "{" : "{\"path\":" + PathSchema + (fields.Length != 0 ? "," : "")) + fields + '}');
        using (properties)
            return Definition("local_memory_" + command, description, JsonSerializer.SerializeToElement(new { type = "object", additionalProperties = false, properties = properties.RootElement, required }), command);
    }

    private static LocalTool Definition(string name, string description, JsonElement schema, string? command) => new(name, description, schema,
        async (input, context, token) => await new MemoryFiles(context.State.MemoryDirectory(context.Profile))
            .RunAsync(input, command, context.MemoryImages, token).ConfigureAwait(false))
        { ReturnsToolContent = true, NativeMemory = command is null, ReplayCurrentTurnOnly = true, DisplayName = "Memory", Source = "Memory" };

    private static LocalTool NativeTool { get; } = Definition(Name, "Read and manage persistent local memory.", default, null);
    internal static LocalTool? Native(ChatProtocol protocol, ChatProviderRequest? settings, bool enabled) =>
        enabled && protocol is (ChatProtocol.ApiChat or ChatProtocol.Messages) && settings?.Provider == "anthropic"
        && Value(settings.Options, "tools") is { ValueKind: JsonValueKind.Array } tools
        && tools.EnumerateArray().Any(tool => String(tool, "type") == NativeType && String(tool, "name") == Name) ? NativeTool : null;

    internal static IReadOnlyList<LocalTool> WithNative(IReadOnlyList<LocalTool> tools, LocalTool? memory) =>
        memory is null ? tools : [.. tools.Where(tool => tool.Name != Name), memory];

    internal static bool IsMemory(string name) => name is Name or ReadName or "local_memory_create" or "local_memory_str_replace"
        or "local_memory_insert" or "local_memory_delete" or "local_memory_rename";

    internal static bool SupportsImages(ChatProtocol protocol, string model) => ChatProviderSettings.ProviderId(model) switch
    {
        "anthropic" => protocol is ChatProtocol.Messages or ChatProtocol.ApiChat,
        "openai" => protocol is ChatProtocol.Responses or ChatProtocol.ApiChat,
        _ => false
    };

    internal static bool HasActivity(UIMessage message) => LocalToolWire.Invocations(message.Parts).Any(part => IsMemory(LocalToolWire.Name(part)));

    internal static UIMessage WithoutActivity(UIMessage message) => !HasActivity(message) ? message : new()
    {
        Id = message.Id, Role = message.Role,
        Parts = message.Parts.Where(part => LocalToolWire.Invocation(part) is not { } call || !IsMemory(LocalToolWire.Name(call))).ToList(),
        Metadata = message.Metadata?.Where(entry => entry.Key != ClientAsyncToolRun.HistoryKey).ToDictionary()
    };

    internal static (string Mime, string Data)? Image(ToolInvocationPart call) => call.State == "output-available" && call.Output is JsonElement output
        ? Image(LocalToolWire.Name(call), output) : null;

    private static (string Mime, string Data)? Image(string name, JsonElement output)
    {
        if (name is not (Name or ReadName)
            || Value(output, "content") is not { ValueKind: JsonValueKind.Array } content || content.GetArrayLength() != 1) return null;
        var item = content[0];
        var mime = String(item, "mimeType");
        var data = String(item, "data");
        return String(item, "type") == "image" && mime is ("image/png" or "image/jpeg") && data is { Length: > 0 and <= 2_796_204 }
            ? (mime, data) : null;
    }

    private static object? MessagesImage((string Mime, string Data)? value) => value is { } image
        ? new[] { new { type = "image", source = new { type = "base64", media_type = image.Mime, data = image.Data } } }
        : null;

    private static object? ResponsesImage((string Mime, string Data)? value) => value is { } image
        ? new[] { new { type = "input_image", image_url = $"data:{image.Mime};base64,{image.Data}", detail = "auto" } }
        : null;

    internal static object? MessagesResult(ToolInvocationPart call) => MessagesImage(Image(call)) ?? TextResult(call);
    internal static object? ResponsesResult(ToolInvocationPart call) => ResponsesImage(Image(call)) ?? TextResult(call);

    internal static object? Result(string name, JsonElement? output, bool messages) => !IsMemory(name) || output is not { } value ? null
        : value.ValueKind == JsonValueKind.String ? value.GetString() : messages ? MessagesImage(Image(name, value)) : ResponsesImage(Image(name, value));

    internal static string? TextResult(ToolInvocationPart call) => IsMemory(LocalToolWire.Name(call))
        ? call.ErrorText ?? (call.Output is JsonElement { ValueKind: JsonValueKind.String } text ? text.GetString() : null) : null;
}

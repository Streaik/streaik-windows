using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Streaik.Windows.Tools;

internal static class WindowsToolResult
{
    // Serialized as JSON data, not markup. Avoid inflating base64 '+' characters into JSON escapes.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    internal static string Required(JsonElement input, string field) =>
        input.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text
            ? text : throw new LocalToolException("Missing " + field + ".");

    internal static int Integer(JsonElement input, string field, int fallback, int maximum = int.MaxValue)
    {
        if (!input.TryGetProperty(field, out var value)) return fallback;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number) || number < 1)
            throw new LocalToolException(field + " must be a positive integer.");
        return Math.Min(number, maximum);
    }

    internal static JsonElement Result(object? structured, params JsonObject[] content)
    {
        var data = JsonSerializer.SerializeToNode(structured, Json);
        var result = new JsonObject { ["isError"] = false };
        if (data is JsonObject) result["structuredContent"] = data;
        result["content"] = new JsonArray(content.Length == 0 ? [Text(data?.ToJsonString(Json) ?? "null")] : content);
        return JsonSerializer.SerializeToElement(result, Json);
    }

    internal static JsonObject Text(string text) => new() { ["type"] = "text", ["text"] = text };
    private static JsonElement Error(string text) => JsonSerializer.SerializeToElement(new { isError = true, content = new[] { Text(text) } }, Json);

    internal static async Task<JsonElement> SafeAsync(Func<Task<JsonElement>> call, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try { var result = await call(); ct.ThrowIfCancellationRequested(); return result; }
        catch (OperationCanceledException) { throw; }
        catch (LocalToolException error) { return Error(error.Message); }
        catch (Exception error) when (error is not OutOfMemoryException) { return Error(L.Text("LocalToolFailed")); }
    }
}

public sealed class LocalToolException(string message) : Exception(message);

using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Vercel.Models;
using static Streaik.Client.PortableConversations;

namespace Streaik.Client;

internal sealed class VideoReadWire(Conversation conversation, string model, string mode)
{
    private const string Receipt = "upload_video", ReceiptPrefix = "mcp_streaik_video_";
    private const string Missing = "The local video is unavailable. Attach it again to continue.";
    private const int InlineLimit = 16 * 1024 * 1024;
    private readonly Dictionary<string, JsonArray> snapshots = [];
    private readonly HashSet<string> reported = [];

    internal static string? Mode(ChatProviderRequest? provider)
    {
        if (provider?.Provider != "openai" || Value(provider.Options, "tools") is not { ValueKind: JsonValueKind.Array } tools) return null;
        var selected = tools.EnumerateArray().Where(tool => String(tool, "type") == "video_read").ToArray();
        var execution = selected.Length == 1 ? String(selected[0], "execution") : null;
        return execution is "server" or "client" ? execution : null;
    }

    private static bool CallName(string? type) => type is "video_metadata_call" or "video_read_call";
    private static bool Activity(string? type) => CallName(type) || type is "video_metadata_call_output" or "video_read_call_output";
    private static JsonElement Scoped(ToolInvocationPart call, string field) =>
        call.CallProviderMetadata?.GetValueOrDefault("openai")?.GetValueOrDefault(field) is JsonElement value ? value : default;

    private static bool ClientCall(JsonElement item, string? id) => CallName(String(item, "type")) && id is { Length: > 0 }
        && String(item, "call_id") == id && String(item, "id") is { Length: > 0 } && String(item, "video_id") is { Length: > 0 }
        && String(item, "file_id") is null && (String(item, "execution") == "client" || String(item, "type") == "video_read_call" && String(item, "execution") is null)
        && (String(item, "type") == "video_metadata_call" || String(item, "status") == "completed");

    internal static bool IsClientCall(ToolInvocationPart part) => part.ProviderExecuted != true && part.Approval is null
        && part.State == "input-available" && ClientCall(Scoped(part, "nativeItem"), part.ToolCallId)
        && String(Scoped(part, "nativeItem"), "type") == LocalToolWire.Name(part);

    internal static bool Replay(ToolInvocationPart part, string model) => model.StartsWith("openai/", StringComparison.Ordinal)
        && CallName(LocalToolWire.Name(part)) && String(Scoped(part, "nativeItem"), "type") == LocalToolWire.Name(part)
        && (String(Scoped(part, "responsesReplay"), "model") == model
            || part.CallProviderMetadata?.GetValueOrDefault("openai")?.GetValueOrDefault("model") is JsonElement scope && scope.ValueEquals(model))
        && (part.ProviderExecuted == true || part.State == "output-available");

    private static byte[]? Bytes(string? url)
    {
        if (url?.StartsWith("data:video/", StringComparison.OrdinalIgnoreCase) != true) return null;
        var comma = url.IndexOf(',');
        if (comma < 0 || !url.AsSpan(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase)) return null;
        try { return Convert.FromBase64String(url[(comma + 1)..]); }
        catch (FormatException) { return null; }
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private Dictionary<string, string> Receipts()
    {
        Dictionary<string, string> receipts = new(StringComparer.Ordinal);
        foreach (var tool in LocalToolWire.Invocations(conversation.Messages.Where(message => message.Role == Role.assistant).SelectMany(message => message.Parts)))
        {
            if (tool.ProviderExecuted != true || LocalToolWire.Name(tool) != Receipt || tool.State != "output-available"
                || !tool.ToolCallId.StartsWith(ReceiptPrefix, StringComparison.Ordinal) || tool.Input is not JsonElement input || tool.Output is not JsonElement output) continue;
            var reference = Value(output, "structuredContent");
            if (String(input, "sha256") is { Length: 64 } hash && String(reference, "type") == "input_video_reference"
                && String(reference, "execution") == "server" && String(reference, "file_id") is { Length: > 5 and <= 256 } id
                && id.StartsWith("file-", StringComparison.Ordinal)) receipts[hash] = id;
        }
        return receipts;
    }

    internal void Compatibility(ChatRequest chat)
    {
        var receipts = Receipts();
        if (mode != "client" && receipts.Count == 0) return;
        foreach (var message in (chat.Messages ?? []).Where(message => message.Role == Role.user))
            for (var i = 0; i < message.Parts.Count; i++)
            {
                if (message.Parts[i] is not FileUIPart file || Bytes(file.Url) is not { } bytes || file.ProviderReference is { Count: > 0 }) continue;
                var hash = Hash(bytes);
                var id = mode == "client" ? $"video_{hash}" : receipts.GetValueOrDefault(hash);
                if (id is not null) message.Parts[i] = new FileUIPart { MediaType = file.MediaType, Filename = file.Filename,
                    Url = "", ProviderReference = new() { ["openai"] = id } };
            }
    }

    internal Conversation PrepareNative()
    {
        var messages = new List<UIMessage>();
        foreach (var message in conversation.Messages)
        {
            if (message.Role != Role.assistant) { messages.Add(message); continue; }
            var parts = new List<UIMessagePart>();
            var step = new List<UIMessagePart>();
            foreach (var part in message.Parts)
            {
                if (part.Type == "step-start") { Flush(); parts.Add(part); }
                else step.Add(part);
            }
            Flush();
            messages.Add(new UIMessage { Id = message.Id, Role = message.Role, Parts = parts, Metadata = message.Metadata });

            void Flush()
            {
                var tools = LocalToolWire.Invocations(step).ToArray();
                var replay = tools.Select(tool => Scoped(tool, "responsesReplay")).FirstOrDefault(data => String(data, "model") == model
                    && Value(data, "items") is { ValueKind: JsonValueKind.Array } items && items.EnumerateArray().Any(item => Activity(String(item, "type"))));
                if (Value(replay, "items") is not { ValueKind: JsonValueKind.Array } captured) { parts.AddRange(step); step.Clear(); return; }
                var result = new JsonArray();
                var outputs = new JsonArray();
                var hasText = false;
                foreach (var item in captured.EnumerateArray())
                {
                    if (IsReceipt(item) || String(item, "type") == "reasoning" && String(item, "encrypted_content") is null) continue;
                    var callId = String(item, "call_id");
                    var wire = JsonNode.Parse(item.GetRawText())!.AsObject();
                    if (ClientCall(item, callId))
                    {
                        if (tools.FirstOrDefault(tool => tool.ToolCallId == callId && tool.State == "output-available" && tool.ProviderExecuted != true)?.Output is not JsonElement output)
                            continue;
                        wire["execution"] = "client";
                        var answer = new JsonObject { ["type"] = $"{String(item, "type")}_output", ["execution"] = "client", ["call_id"] = callId,
                            ["output"] = JsonNode.Parse(output.GetRawText()) };
                        if (String(item, "type") == "video_read_call") answer["status"] = "completed";
                        outputs.Add(answer);
                    }
                    if (String(item, "type") == "message" && String(item, "role") == "assistant") hasText = true;
                    result.Add(wire);
                }
                foreach (var output in outputs) result.Add(output?.DeepClone());
                var marker = $"streaik-video-replay:{Guid.NewGuid():N}";
                snapshots.Add(marker, result);
                parts.Add(new TextUIPart { Text = marker });
                parts.AddRange(step.Where(part => part.Type != "reasoning" && (!hasText || part.Type != "text")
                    && (LocalToolWire.Invocation(part) is not { } tool || !CallName(LocalToolWire.Name(tool)))));
                step.Clear();
            }
        }
        return new Conversation { Id = conversation.Id, Messages = messages, Metadata = conversation.Metadata, Extra = conversation.Extra };
    }

    internal object Native(object payload)
    {
        var body = JsonSerializer.SerializeToNode(payload, payload.GetType(), Json)!.AsObject();
        if (body["input"] is not JsonArray input) return payload;
        var receipts = Receipts();
        var items = new JsonArray();
        foreach (var entry in input.OfType<JsonObject>())
        {
            var item = (JsonObject)entry.DeepClone();
            if (item["role"]?.GetValue<string>() == "user" && item["content"] is JsonArray content && (mode == "client" || receipts.Count > 0))
                for (var i = 0; i < content.Count; i++)
                {
                    if (content[i] is not JsonObject file || file["type"]?.GetValue<string>() != "input_file" || file["file_id"] is not null
                        || Bytes(file["file_data"]?.GetValue<string>()) is not { } bytes) continue;
                    var hash = Hash(bytes);
                    var id = mode == "client" ? $"video_{hash}" : receipts.GetValueOrDefault(hash);
                    if (id is not null) content[i] = new JsonObject { ["type"] = "input_video_reference", ["execution"] = mode,
                        [mode == "client" ? "video_id" : "file_id"] = id };
                }
            if (item["role"]?.GetValue<string>() == "assistant" && item["content"] is JsonValue text && text.TryGetValue<string>(out var value))
            {
                var chunks = value.Split("\n\n");
                if (chunks.Any(snapshots.ContainsKey))
                {
                    foreach (var chunk in chunks)
                        if (snapshots.TryGetValue(chunk, out var replay)) foreach (var itemPart in replay) items.Add(itemPart?.DeepClone());
                        else if (chunk.Length > 0) items.Add(new JsonObject { ["role"] = "assistant", ["content"] = chunk });
                    continue;
                }
            }
            items.Add(item);
        }
        body["input"] = items;
        if (body["include"] is not JsonArray include) body["include"] = include = [];
        if (!include.Any(value => value?.GetValue<string>() == "reasoning.encrypted_content")) include.Add("reasoning.encrypted_content");
        return body;
    }

    private static bool IsReceipt(JsonElement item) => String(item, "type") == "mcp_call" && String(item, "name") == Receipt
        && String(item, "server_label") == "streaik" && String(item, "id")?.StartsWith(ReceiptPrefix, StringComparison.Ordinal) == true;

    internal void Observe(ReplyAccumulator reply, JsonElement frame)
    {
        var type = String(frame, "type");
        if (type == "response.output_item.done") SaveReceipt(Value(frame, "item"));
        if (type is not ("response.completed" or "response.incomplete")) return;
        if (Value(Value(frame, "response"), "output") is not { ValueKind: JsonValueKind.Array } output) return;
        var snapshot = output.EnumerateArray().Where(item => !IsReceipt(item)).ToArray();
        var anchor = true;
        var hosted = new Dictionary<(string? Type, string CallId), string>();
        foreach (var item in output.EnumerateArray())
        {
            if (IsReceipt(item)) { SaveReceipt(item); continue; }
            var name = String(item, "type");
            if (!Activity(name) || String(item, "call_id") is not { Length: > 0 } callId) continue;
            if (CallName(name) && String(item, "id") is { Length: > 0 } id)
            {
                var local = ClientCall(item, callId);
                if (local ? mode != "client" || type != "response.completed" : String(item, "execution") != "server" && String(item, "file_id") is null) continue;
                var handle = local ? callId : id;
                var metadata = new Dictionary<string, object> { ["nativeItem"] = item, ["responsesHosted"] = !local, ["model"] = model };
                if (anchor) { metadata["responsesReplay"] = new { model, items = snapshot }; anchor = false; }
                reply.Apply(JsonSerializer.SerializeToElement(new { type = "tool-input-available", toolCallId = handle,
                    toolName = name, input = item, providerExecuted = !local, dynamic = true, providerMetadata = new { openai = metadata } }, Json));
                if (!local) hosted[(name + "_output", callId)] = handle;
            }
            else if (hosted.TryGetValue((name, callId), out var handle) && Value(item, "output").ValueKind != JsonValueKind.Undefined)
                reply.Apply(JsonSerializer.SerializeToElement(new { type = "tool-output-available", toolCallId = handle, output = Value(item, "output"), providerExecuted = true, dynamic = true }, Json));
        }

        void SaveReceipt(JsonElement item)
        {
            if (!IsReceipt(item) || String(item, "status") != "completed" || String(item, "id") is not { } id || !reported.Add(id)
                || String(item, "arguments") is not { } arguments || String(item, "output") is not { } result) return;
            try
            {
                reply.Apply(JsonSerializer.SerializeToElement(new { type = "tool-input-available", toolCallId = id, toolName = Receipt,
                    input = JsonSerializer.Deserialize<JsonElement>(arguments), providerExecuted = true, dynamic = true }, Json));
                reply.Apply(JsonSerializer.SerializeToElement(new { type = "tool-output-available", toolCallId = id,
                    output = JsonSerializer.Deserialize<JsonElement>(result), providerExecuted = true, dynamic = true }, Json));
            }
            catch (JsonException) { }
        }
    }

    internal static async Task<JsonElement> ReadAsync(Conversation conversation, UIMessage current, ToolInvocationPart part, LocalToolContext context, CancellationToken ct)
    {
        var call = Scoped(part, "nativeItem");
        var id = String(call, "video_id");
        var used = LocalToolWire.Invocations(conversation.Messages.SelectMany(message => message.Parts).Concat(current.Parts))
            .Where(tool => LocalToolWire.Name(tool) == "video_read_call" && tool.State == "output-available")
            .DistinctBy(tool => tool.ToolCallId).Sum(tool => (long)(tool.Output is JsonElement output ? output.GetRawText().Length : 0));
        foreach (var file in conversation.Messages.Where(message => message.Role == Role.user).SelectMany(message => message.Parts).OfType<FileUIPart>())
        {
            ct.ThrowIfCancellationRequested();
            if (Bytes(file.Url) is not { } bytes || $"video_{Hash(bytes)}" != id) continue;
            return context.ReadVideo is { } read ? await read(bytes, file.MediaType, call, (int)Math.Max(0, InlineLimit - used), ct)
                : JsonSerializer.SerializeToElement(Missing);
        }
        return JsonSerializer.SerializeToElement(Missing);
    }
}

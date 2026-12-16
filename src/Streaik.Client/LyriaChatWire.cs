using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Vercel.Models;
using static Streaik.Client.PortableConversations;

namespace Streaik.Client;

internal static class LyriaChatWire
{
    internal const string Model = "google/lyria-4";
    private const string Name = "audio_generation";
    private const string IdPrefix = "mcp_google_lyria_";

    internal static object Request(ChatProtocol protocol, Conversation conversation, ChatProviderRequest? provider)
    {
        var user = conversation.Messages.LastOrDefault(message => message.Role == Role.user)
            ?? throw new ClientFailure("Lyria 4 requires a text prompt.");
        var receipt = conversation.Messages.TakeWhile(message => !ReferenceEquals(message, user)).Reverse()
            .Where(message => message.Role == Role.assistant).SelectMany(message => message.Parts.AsEnumerable().Reverse())
            .Where(part => part.Type == "dynamic-tool").Select(Element).FirstOrDefault(IsReceipt);
        if (protocol == ChatProtocol.ApiChat)
        {
            var messages = new List<UIMessage>();
            if (receipt.ValueKind == JsonValueKind.Object)
                messages.Add(new() { Id = "lyria-song", Role = Role.assistant, Parts = [receipt.Deserialize<UIMessagePart>(Json)!] });
            messages.Add(user);
            return new ChatRequest { Id = conversation.Id, Model = Model, Messages = messages,
                ProviderMetadata = provider is null ? null : new() { ["google"] = provider.Options } };
        }

        var responses = protocol == ChatProtocol.Responses;
        var anthropic = protocol == ChatProtocol.Messages;
        var content = new JsonArray();
        foreach (var part in user.Parts)
        {
            if (part is TextUIPart text) content.Add(new JsonObject { ["type"] = responses ? "input_text" : "text", ["text"] = text.Text });
            else if (part is FileUIPart file)
            {
                var url = file.Url;
                var separator = url?.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase) ?? -1;
                if (url?.StartsWith("data:audio/", StringComparison.OrdinalIgnoreCase) != true || separator < 5)
                    throw new ClientFailure("Lyria 4 accepts inline instrumental MP3 or WAV attachments.");
                var mime = url[5..separator];
                var data = url[(separator + 8)..];
                content.Add(responses ? new JsonObject { ["type"] = "input_file", ["file_data"] = url }
                    : anthropic ? new JsonObject { ["type"] = "document", ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = mime, ["data"] = data } }
                    : new JsonObject { ["type"] = "input_audio", ["input_audio"] = new JsonObject
                        { ["format"] = mime.ToLowerInvariant() switch { "audio/wav" or "audio/x-wav" => "wav", "audio/mpeg" or "audio/mp3" => "mp3", _ => "unsupported" }, ["data"] = data } });
            }
        }
        var history = new JsonArray();
        if (String(receipt, "toolCallId") is { } id && Value(receipt, "output") is { ValueKind: JsonValueKind.Object } output)
        {
            var call = new JsonObject { ["type"] = "mcp_call", ["id"] = id, ["server_label"] = "google", ["name"] = Name,
                ["status"] = "completed", ["arguments"] = "{}", ["output"] = Node(output) };
            if (responses) history.Add(call);
            else if (anthropic) history.Add(new JsonObject { ["role"] = "assistant", ["content"] = new JsonArray(
                new JsonObject { ["type"] = "mcp_tool_use", ["id"] = id, ["name"] = Name, ["server_name"] = "google", ["input"] = new JsonObject() },
                new JsonObject { ["type"] = "mcp_tool_result", ["tool_use_id"] = id, ["content"] = Node(Value(output, "content")), ["_meta"] = Node(Value(output, "_meta")) }) });
            else history.Add(new JsonObject { ["role"] = "assistant", ["content"] = null, ["mcp_call"] = call });
        }
        history.Add(new JsonObject { ["role"] = "user", ["content"] = content });
        var request = new JsonObject { ["model"] = Model, ["stream"] = true, [responses ? "input" : "messages"] = history };
        if (anthropic) request["max_tokens"] = 4096;
        else request["store"] = false;
        if (provider is not null) request["google"] = Node(provider.Options);
        return request;
    }

    internal static bool Observe(ReplyAccumulator reply, ChatProtocol protocol, JsonElement item)
    {
        var id = protocol == ChatProtocol.Messages ? String(item, "tool_use_id") : String(item, "id");
        if (!IsId(id)) return false;
        if (protocol == ChatProtocol.Messages && String(item, "type") == "mcp_tool_result")
            Add(reply, id!, Value(item, "content"), Value(item, "_meta"));
        else if (String(item, "type") == "mcp_call" && String(item, "name") == Name && String(item, "server_label") == "google")
        {
            var output = Value(item, "output");
            if (output.ValueKind == JsonValueKind.Object) Add(reply, id!, Value(output, "content"), Value(output, "_meta"));
        }
        else return false;
        return true;
    }

    private static void Add(ReplyAccumulator reply, string id, JsonElement content, JsonElement meta)
    {
        if (content.ValueKind != JsonValueKind.Array || meta.ValueKind != JsonValueKind.Object) return;
        reply.Apply(JsonSerializer.SerializeToElement(new { type = "tool-input-available", toolCallId = id, toolName = Name,
            providerExecuted = true, dynamic = true, input = new { }, title = "Generate music" }, Json));
        reply.Apply(JsonSerializer.SerializeToElement(new { type = "tool-output-available", toolCallId = id, providerExecuted = true,
            dynamic = true, output = new { content, _meta = meta } }, Json));
    }

    private static bool IsReceipt(JsonElement item) => String(item, "toolName") == Name && IsId(String(item, "toolCallId"))
        && String(item, "state") == "output-available" && Value(item, "providerExecuted").ValueKind == JsonValueKind.True;
    private static bool IsId(string? id) => id?.StartsWith(IdPrefix, StringComparison.Ordinal) == true;
    private static JsonNode? Node(JsonElement value) => value.ValueKind == JsonValueKind.Undefined ? null : JsonNode.Parse(value.GetRawText());
}

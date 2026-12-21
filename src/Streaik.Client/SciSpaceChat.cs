using System.Text.Json;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.Responses;
using Streaik.Vercel.Models;
using static Streaik.Client.PortableConversations;

namespace Streaik.Client;

internal sealed class SciSpaceChat
{
    internal const string Model = "scispace/agent", Provider = "scispace";
    private const string SessionTool = "scispace_task", SessionPrefix = "scispace-task-", ArtifactTool = "scispace_artifact";
    private readonly Dictionary<string, string> _messageTools = new(StringComparer.Ordinal);
    private readonly HashSet<string> _delivered = new(StringComparer.Ordinal);

    internal static string? ActiveReference(ReplyAccumulator reply) => Receipt(reply.Snapshot(completed: false)) is { } receipt
        && Value(receipt.Output, "active").ValueKind == JsonValueKind.True ? String(receipt.Output, "receipt") : null;

    private static (UIMessagePart Part, string Id, JsonElement Output)? Receipt(UIMessage message)
    {
        foreach (var part in message.Parts.AsEnumerable().Reverse())
        {
            var raw = Element(part);
            if (Value(raw, "providerExecuted").ValueKind != JsonValueKind.True || String(raw, "state") != "output-available"
                || String(raw, "toolCallId") is not { } id || !id.StartsWith(SessionPrefix, StringComparison.Ordinal)
                || (String(raw, "type") != "tool-" + SessionTool && String(raw, "toolName") != SessionTool)
                || Value(raw, "output") is not { ValueKind: JsonValueKind.Object } output || String(output, "receipt") is null) continue;
            return (part, id, output);
        }
        return null;
    }

    internal static object Request(ChatProtocol protocol, Conversation conversation, ChatToolChoice toolChoice)
    {
        var index = conversation.Messages.FindLastIndex(message => message.Role == Role.user);
        if (index < 0) throw new ClientFailure("SciSpace requires a new question.");
        var user = conversation.Messages[index];
        var previous = conversation.Messages.Take(index).Reverse().Where(message => message.Role == Role.assistant
                && message.Metadata?.GetValueOrDefault("model") is { } value && (value as string == Model || value is JsonElement raw && raw.ValueEquals(Model)))
            .Select(Receipt).FirstOrDefault(receipt => receipt is not null);
        var content = ChatAttachmentWire.NativeContent.From(user.Parts);
        var native = previous is { } prior ? new ResponseMcpCallItem { Id = prior.Id, Name = SessionTool, ServerLabel = Provider,
            Status = "completed", Arguments = "{}", Output = prior.Output } : null;
        var choice = toolChoice == ChatToolChoice.None ? "none" : null;
        return protocol switch
        {
            ChatProtocol.ApiChat => new ChatRequest { Id = conversation.Id, Model = Model, ToolChoice = choice,
                Messages = previous is { } activity ? [new() { Id = "scispace-replay", Role = Role.assistant, Parts = [activity.Part] }, user] : [user] },
            ChatProtocol.Responses => new ResponseRequest { Model = Model, Stream = true, Store = false, ToolChoice = choice,
                Input = new ResponseInput((native is null ? Enumerable.Empty<ResponseInputItem>() : [native]).Append(
                    new ResponseInputMessage { Role = ResponseRole.User, Content = content.ForResponses(agentFiles: true) }).ToArray()) },
            ChatProtocol.Messages => new MessagesRequest { Model = Model, Stream = true, MaxTokens = 4096,
                ToolChoice = choice is null ? null : new() { Type = choice }, Messages = native is null
                    ? [new() { Role = "user", Content = content.ForMessages(agentFiles: true) }]
                    : [new() { Role = "assistant", Content = new MessagesContent(new List<MessageContentBlock> {
                        new() { Type = "mcp_tool_use", Id = native.Id, Name = SessionTool, ServerName = Provider, Input = JsonSerializer.SerializeToElement(new { }) },
                        new() { Type = "mcp_tool_result", ToolUseId = native.Id, Content = new MessagesContent(native.Output!.Value.GetRawText()) }
                    }) }, new() { Role = "user", Content = content.ForMessages(agentFiles: true) }] },
            ChatProtocol.ChatCompletions => new ChatCompletionOptions { Model = Model, Stream = true, ToolChoice = choice,
                StreamOptions = new() { IncludeUsage = true }, Messages = native is null ? [new() { Role = "user", Content = content.ForCompletions(agentFiles: true) }]
                    : [new() { Role = "assistant", Content = new ChatMessageContent(""),
                        AdditionalProperties = new() { [Provider] = JsonSerializer.SerializeToElement<ResponseInputItem>(native, ResponseJson.Default) } },
                        new() { Role = "user", Content = content.ForCompletions(agentFiles: true) }] },
            _ => throw new ArgumentOutOfRangeException(nameof(protocol))
        };
    }

    internal void Observe(ReplyAccumulator reply, ChatProtocol protocol, JsonElement frame)
    {
        var type = String(frame, "type");
        var response = Value(frame, "response");
        var metadata = Value(frame, "metadata");
        var research = protocol switch
        {
            ChatProtocol.ApiChat => Value(Value(Value(frame, "messageMetadata"), "providerMetadata"), Provider),
            ChatProtocol.Responses => Value(Value(response, "providerMetadata"), Provider),
            _ => Value(metadata, Provider)
        };
        if (protocol == ChatProtocol.Responses && type == "response.output_item.done") Call(Value(frame, "item"));
        if (protocol == ChatProtocol.Messages && type == "content_block_start")
        {
            var block = Value(frame, "content_block");
            if (String(block, "type") == "mcp_tool_use" && String(block, "server_name") == Provider
                && String(block, "id") is { } id && String(block, "name") is var name && name is SessionTool or ArtifactTool) _messageTools[id] = name;
            if (String(block, "type") == "mcp_tool_result" && String(block, "tool_use_id") is { } tool && _messageTools.Remove(tool, out var call)
                && String(block, "content") is { } content)
            {
                try { using var json = JsonDocument.Parse(content); Activity(tool, call, json.RootElement); }
                catch (JsonException) { }
            }
        }
        if (protocol == ChatProtocol.ChatCompletions && Value(frame, "choices") is { ValueKind: JsonValueKind.Array } choices)
            foreach (var choice in choices.EnumerateArray()) Call(Value(Value(choice, "delta"), Provider));

        if (Value(research, "run") is not { ValueKind: JsonValueKind.Object } run) return;
        if (protocol == ChatProtocol.ApiChat) return; // It already supplies Vercel sources, artifacts and metadata.
        if (Value(research, "downloads") is { ValueKind: JsonValueKind.Array } downloads)
            foreach (var download in downloads.EnumerateArray()) Call(download);
        var fields = research.EnumerateObject().Where(field => field.Name != "downloads").ToDictionary(field => field.Name, field => field.Value);
        reply.SetMetadata("providerMetadata", JsonSerializer.SerializeToElement(new Dictionary<string, object> { [Provider] = fields }));
        reply.RecordNativeUsage(Value(run, "usage"), "input_tokens", "output_tokens");
        if (Value(response, "metadata") is { ValueKind: JsonValueKind.Object } responseMeta) metadata = responseMeta;
        reply.RecordNativeGatewayMetrics(Value(metadata, "gateway"));
        if (Value(Value(run, "output"), "citations") is not { ValueKind: JsonValueKind.Array } citations) return;
        foreach (var (index, citation) in citations.EnumerateArray().Index())
        {
            var sourceId = $"scispace:{String(run, "id")}:{index}";
            if (!_delivered.Add(sourceId)) continue;
            var title = string.Join(' ', new[] { String(citation, "label"), String(citation, "title") ?? String(citation, "path") }.Where(text => !string.IsNullOrEmpty(text)));
            var url = String(citation, "url") ?? (String(citation, "doi") is { Length: > 0 } doi
                ? "https://doi.org/" + string.Join('/', doi.Split('/').Select(Uri.EscapeDataString)) : null);
            var providerMetadata = new { scispace = new { raw = citation } };
            reply.Apply(url is not null && ChatAttachments.HttpUri(url) is { } link
                ? JsonSerializer.SerializeToElement(new { type = "source-url", sourceId, title, url = link.AbsoluteUri, providerMetadata })
                : JsonSerializer.SerializeToElement(new { type = "source-document", sourceId, title, mediaType = "application/octet-stream", providerMetadata }));
        }

        void Call(JsonElement item)
        {
            if (String(item, "server_label") == Provider && String(item, "type") == "mcp_call"
                && String(item, "id") is { } id && String(item, "name") is var name && name is SessionTool or ArtifactTool)
                Activity(id, name, Value(item, "output"));
        }

        void Activity(string id, string name, JsonElement output)
        {
            if (output.ValueKind != JsonValueKind.Object || !_delivered.Add(id)) return;
            reply.Apply(JsonSerializer.SerializeToElement(new { type = "tool-input-available", toolCallId = id, toolName = name, input = new { }, dynamic = true, providerExecuted = true }));
            reply.Apply(JsonSerializer.SerializeToElement(new { type = "tool-output-available", toolCallId = id, output, dynamic = true, providerExecuted = true }));
        }
    }
}

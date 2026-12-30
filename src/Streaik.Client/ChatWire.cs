using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;

namespace Streaik.Client;

internal static class ChatWire
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private static readonly HashSet<string> OwnedResponsesFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "input", "messages", "instructions", "prompt", "stream", "stream_options", "store", "background",
        "previous_response_id", "conversation", "tools", "tool_choice", "authorization", "api_key", "apikey", "x-api-key",
        "headers", "openai", "providerMetadata", "streaik_mcp_approvals", "streaik_mcp_history"
    };

    private static readonly HashSet<string> OwnedMessagesFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "messages", "system", "stream", "tools", "tool_choice", "authorization", "api_key", "apikey", "x-api-key",
        "headers", "anthropic-version", "anthropic-beta", "anthropic", "providerMetadata", "additionalProperties"
    };

    // Native options are not a way to change the transport or opt into Gateway execution.
    private static readonly HashSet<string> DirectReservedFields = new(OwnedResponsesFields.Concat(OwnedMessagesFields)
        .Concat(["gateway", "agent", "environment", "session_reference", "session_input",
            "decisions", "hosted", "provider_settings", "providerOptions", "url", "base_url", "endpoint", "apiBaseUrl"]),
        StringComparer.OrdinalIgnoreCase);

    public static object WithProviderSettings(object payload, ChatProtocol protocol, ChatProviderRequest provider, bool direct = false)
    {
        if (payload is ChatRequest chat)
        {
            chat.ProviderMetadata ??= new();
            chat.ProviderMetadata[provider.Provider] = provider.Options;
            return chat;
        }
        var body = JsonSerializer.SerializeToNode(payload, payload.GetType(), PortableConversations.Json)!.AsObject();
        if (provider.Provider == "ditfa" || !direct && provider.Provider is "speko" or "mansa")
        {
            body[provider.Provider] = JsonNode.Parse(provider.Options.GetRawText());
            return body;
        }
        var messages = protocol == ChatProtocol.Messages;
        var owned = messages ? OwnedMessagesFields : OwnedResponsesFields;
        foreach (var property in provider.Options.EnumerateObject())
            if (!owned.Contains(property.Name) && (!direct || !DirectReservedFields.Contains(property.Name)))
                body[property.Name] = JsonNode.Parse(property.Value.GetRawText());
        if (protocol == ChatProtocol.Responses && OpenAIChatOptions.HasPersistent(provider))
        {
            body["background"] = false;
            body["store"] = false;
        }
        var toolsDisabled = messages && body["tool_choice"] is JsonObject choice && (string?)choice["type"] == "none"
            || direct && body["tool_choice"] is JsonValue value && value.TryGetValue<string>(out var toolChoice) && toolChoice == "none";
        if (!toolsDisabled && provider.Options.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array
            && tools.GetArrayLength() > 0)
        {
            if (body["tools"] is not JsonArray existing) body["tools"] = existing = new();
            var names = messages ? existing.OfType<JsonObject>().Select(tool => (string?)tool["name"]).OfType<string>().ToHashSet(StringComparer.Ordinal) : null;
            foreach (var tool in tools.EnumerateArray())
                if (names is null || tool.ValueKind != JsonValueKind.Object || PortableConversations.String(tool, "name") is not { } name
                    || !names.Contains(name)) existing.Add(JsonNode.Parse(tool.GetRawText()));
        }
        return body;
    }

    internal static object AbliterationMessagesReplay(object payload)
    {
        var body = payload as JsonObject ?? JsonSerializer.SerializeToNode(payload, payload.GetType(), PortableConversations.Json)!.AsObject();
        if (body["messages"] is not JsonArray messages) return body;
        for (var turn = messages.Count - 1; turn >= 0; turn--)
        {
            if (messages[turn] is not JsonObject message || (string?)message["role"] != "assistant"
                || message["content"] is not JsonArray content) continue;
            var before = content.Count;
            for (var part = before - 1; part >= 0; part--)
                if (content[part] is JsonObject block && ((string?)block["type"] is "web_search_tool_result" or "web_fetch_tool_result"
                    || (string?)block["type"] == "server_tool_use" && (string?)block["name"] is "web_search" or "web_fetch"))
                    content.RemoveAt(part);
            if (before > 0 && content.Count == 0) messages.RemoveAt(turn);
        }
        return body;
    }

    // Like the web composer, fill only missing native settings after provider options have been merged.
    public static object WithReasoning(object payload, ChatProtocol protocol, ChatReasoningLevel reasoning)
    {
        var effort = reasoning switch
        {
            ChatReasoningLevel.Low => "low",
            ChatReasoningLevel.Medium => "medium",
            ChatReasoningLevel.High => "high",
            _ => null
        };
        if (effort is null) return payload;
        if (payload is ChatRequest chat)
        {
            if (chat.ProviderMetadata?.GetValueOrDefault("openai") is not JsonElement settings
                || !OpenAIChatOptions.HasPersistent(new ChatProviderRequest("openai", settings, null))) chat.Reasoning = effort;
            return chat;
        }

        var body = payload as JsonObject ?? JsonSerializer.SerializeToNode(payload, payload.GetType(), PortableConversations.Json)!.AsObject();
        switch (protocol)
        {
            case ChatProtocol.Responses:
                if (!OpenAIChatOptions.HasPersistent(body[Key(body, "reasoning")] as JsonObject)) AddEffort("reasoning");
                break;
            case ChatProtocol.ChatCompletions:
                if (!body.ContainsKey(Key(body, "reasoning_effort"))) body["reasoning_effort"] = effort;
                break;
            case ChatProtocol.Messages:
                var thinking = Key(body, "thinking");
                if (!body.ContainsKey(thinking)) body[thinking] = new JsonObject { ["type"] = "adaptive" };
                if (body[thinking] is JsonObject config && config["type"] is JsonValue type && type.TryGetValue<string>(out var mode) && mode == "adaptive")
                    AddEffort("output_config");
                break;
        }
        return body;

        void AddEffort(string name)
        {
            var key = Key(body, name);
            if (!body.ContainsKey(key)) body[key] = new JsonObject { ["effort"] = effort };
            else if (body[key] is JsonObject config && !config.ContainsKey(Key(config, "effort"))) config["effort"] = effort;
        }

        static string Key(JsonObject obj, string name) => obj.Select(entry => entry.Key)
            .FirstOrDefault(key => key.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? name;
    }

    public static object Request(ChatProtocol protocol, string model, Conversation conversation, RequestContext? context, string? instructions,
        ChatToolChoice toolChoice, IReadOnlyList<LocalTool>? localTools = null, ToolOutputPreferences? toolOutput = null, bool replayTools = true,
        string? apiMcpScope = null, UIMessage? approvalFrontier = null, string? skillCatalogText = null, string? replayModel = null,
        IReadOnlyList<string>? deferredToolNames = null, Func<string, JsonElement, bool>? resourceReplayScope = null, bool preserveFiles = false)
    {
        if (conversation.Target == ChatTarget.Gateway && model == SciSpaceChat.Model)
            return SciSpaceChat.Request(protocol, conversation, toolChoice);
        localTools = LocalPlugins.ForRoute(localTools ?? [], conversation.Target, protocol);
        var currentTurn = localTools.Any(tool => tool.ReplayCurrentTurnOnly)
            ? conversation.Messages.AsEnumerable().Reverse().TakeWhile(message => message.Role != Role.user).ToHashSet(ReferenceEqualityComparer.Instance)
            : null;
        bool CurrentTurn(UIMessage message) => currentTurn?.Contains(message) == true;
        var blocks = new List<string>();
        var choice = ChatRoutes.SupportsToolChoice(conversation.Target) && toolChoice == ChatToolChoice.None ? "none" : null;
        // Hosted agents own their instructions and must never receive the local request context.
        if (conversation.Target is ChatTarget.Gateway or ChatTarget.Direct)
        {
            var hasSkillCatalog = conversation.Target == ChatTarget.Gateway && skillCatalogText is not null;
            if (hasSkillCatalog) blocks.Add(skillCatalogText!);
            else if (!string.IsNullOrWhiteSpace(instructions)) blocks.Add(instructions);
            if (context is not null)
            {
                if (context.McpContext.Count > 0) blocks.Add(Streaik.Tools.McpContextBlock.Guidance);
                blocks.AddRange(context.McpContext.Select(block => block.ToText()));
                if (context.McpResourceInstructions is { } search) blocks.Add(search);
                if (context.SystemText() is { } system) blocks.Add(system);
                if (context.UserText() is { } user) blocks.Add(user);
            }
            if (hasSkillCatalog && !string.IsNullOrWhiteSpace(instructions)) blocks.Add(instructions);
        }
        if (protocol == ChatProtocol.ApiChat)
        {
            ChatAttachmentWire.Validate(protocol, conversation.Messages);
            var messages = new List<UIMessage>();
            if (blocks.Count > 0)
                messages.Add(new() { Id = "streaik-request-context", Role = Role.system,
                    Parts = blocks.Select(text => (UIMessagePart)new TextUIPart { Text = text }).ToList() });
            foreach (var message in conversation.Messages)
            {
                var parts = new List<UIMessagePart>();
                foreach (var part in message.Parts)
                {
                    if (LocalToolWire.Invocation(part) is { } call && ProviderInputForm.IsCall(call))
                    {
                        if (ReferenceEquals(message, approvalFrontier) && ReferenceEquals(message, conversation.Messages.LastOrDefault())
                            && call.State == "output-available" && (call.Approval is null || call.Approval.Approved == true)
                            && ProviderInputForm.Parse(call) is not null)
                            parts.Add(part);
                        continue;
                    }
                    if (replayTools && message.Role == Role.assistant && LocalToolWire.Invocation(part) is { } native
                        && (VideoReadWire.Replay(native, model) || VideoReadWire.ReplayHostedSearch(native, model)))
                    {
                        parts.Add(part);
                        continue;
                    }
                    if (ReplayPart(part, protocol, message, model, localTools, replayTools, CurrentTurn(message), resourceReplayScope))
                    {
                        var wire = LocalToolWire.IsInvocation(part) ? EditorMarkdown.Strip(part) : part;
                        parts.Add(LocalToolWire.IsInvocation(wire) ? LocalToolWire.FilterPart(wire, toolOutput) : wire);
                    }
                    else if (replayTools && apiMcpScope is not null && ApiChatApprovals.Replay(part, message, approvalFrontier, apiMcpScope, model) is { } mcp)
                        parts.Add(mcp);
                }
                var asyncHistory = replayTools && (CurrentTurn(message) || !MemoryTools.HasActivity(message)) && ClientAsyncToolRun.Replay(message, protocol, model) is not null
                    ? new Dictionary<string, object> { [ClientAsyncToolRun.HistoryKey] = message.Metadata![ClientAsyncToolRun.HistoryKey] } : null;
                if (parts.Any(part => part.Type != "step-start") || asyncHistory is not null)
                    messages.Add(new() { Id = message.Id, Role = message.Role, Parts = parts, Metadata = asyncHistory });
            }
            return new ChatRequest { Id = conversation.Id, Model = model, Messages = messages, ToolChoice = choice,
                Tools = localTools.Where(tool => !tool.NativeTool).Select(tool => new Tool { Name = tool.Name, Description = tool.Description, Title = tool.RequiresGatewayApproval ? tool.DisplayName : null,
                    InputSchema = tool.Schema.Deserialize<ToolSchema>(Json) }).ToList() };
        }

        if (localTools.Count != 0 || replayTools && resourceReplayScope is not null || protocol == ChatProtocol.Messages
            && (replayModel ?? model).StartsWith("anthropic/", StringComparison.Ordinal) && conversation.Messages.Any(message => message.Parts.Any(part =>
                AnthropicReasoningBlock(part).ValueKind == JsonValueKind.Object)))
        {
            var payload = LocalToolWire.NativeRequest(protocol, model, conversation, blocks, localTools,
                (part, message) => ReplayPart(part, protocol, message, replayModel ?? model, localTools, replayTools, CurrentTurn(message), resourceReplayScope), toolOutput, deferredToolNames,
                replayModel ?? model, preserveFiles);
            // A continuation can replay tool output without allowing another call.
            if (choice is null) return payload;
            var body = JsonSerializer.SerializeToNode(payload, payload.GetType(), Json)!.AsObject();
            body["tool_choice"] = protocol == ChatProtocol.Messages ? new JsonObject { ["type"] = choice } : JsonValue.Create(choice);
            return body;
        }

        var turns = conversation.Messages.Select(message => (message.Role, Content: ChatAttachmentWire.NativeContent.From(message.Parts
            .Where(p => ReplayPart(p, protocol, message, model, localTools, replayTools, CurrentTurn(message))))))
            .Where(turn => turn.Content.HasContent).ToArray();
        var withContext = blocks.Select(block => (Role: Role.system, Content: new ChatAttachmentWire.NativeContent(block, []))).Concat(turns);
        return protocol switch
        {
            ChatProtocol.Responses => new ResponseRequest { Model = model, Stream = true, Store = false, ToolChoice = choice,
                Input = new ResponseInput(withContext.Select(turn => new ResponseInputMessage
                    { Role = Enum.Parse<ResponseRole>(turn.Role.ToString(), ignoreCase: true), Content = turn.Content.ForResponses(preserveFiles && turn.Role == Role.user) })) },
            ChatProtocol.Messages => new MessagesRequest { Model = model, Stream = true, MaxTokens = 4096,
                ToolChoice = choice is null ? null : new MessageToolChoice { Type = choice },
                Messages = turns.Where(turn => turn.Role != Role.system).Select(turn => new MessageParam
                    { Role = turn.Role.ToString(), Content = turn.Content.ForMessages(preserveFiles && turn.Role == Role.user) }).ToList(),
                System = withContext.Where(turn => turn.Role == Role.system).Select(turn => new MessageContentBlock
                    { Type = "text", Text = turn.Content.Text }).ToList() is { Count: > 0 } system ? new MessagesContent(system) : null },
            ChatProtocol.ChatCompletions => new ChatCompletionOptions { Model = model, Stream = true, ToolChoice = choice,
                Store = conversation.Target != ChatTarget.Direct && blocks.Count > 0 ? false : null,
                StreamOptions = conversation.Target == ChatTarget.Gateway ? new() { IncludeUsage = true } : null,
                Messages = withContext.Select(turn => new ChatMessage { Role = turn.Role.ToString(), Content = turn.Content.ForCompletions(preserveFiles && turn.Role == Role.user) }) },
            _ => throw new ArgumentOutOfRangeException(nameof(protocol))
        };
    }

    // Hosted descriptors are consumed by the Streaik Gateway, not forwarded as client functions.
    internal static object WithHostedFormAnswers(object payload, ChatProtocol protocol, UIMessage frontier)
    {
        var calls = LocalToolWire.Invocations(frontier.Parts).Where(ProviderInputForm.IsHostedCall).ToArray();
        if (calls.Length == 0 || calls.Any(call => call.State != "output-available")) return payload;
        var body = JsonSerializer.SerializeToNode(payload, payload.GetType(), Json)!.AsObject();
        var history = body[protocol == ChatProtocol.Responses ? "input" : "messages"]!.AsArray();
        static JsonNode Node(object value) => JsonSerializer.SerializeToNode(value, Json)!;
        static JsonElement Metadata(ToolInvocationPart call) => PortableConversations.Value(PortableConversations.Element(call), "callProviderMetadata") is
            { ValueKind: JsonValueKind.Object } raw ? raw : JsonSerializer.SerializeToElement<object?>(null);
        static string Args(ToolInvocationPart call) => JsonSerializer.Serialize(call.Input, Json);
        static string Answer(ToolInvocationPart call) => JsonSerializer.Serialize(call.Output, Json);
        const string name = ProviderInputForm.ToolName;
        if (protocol == ChatProtocol.Responses)
        {
            foreach (var call in calls) history.Add(Node(new { type = "function_call", name, call_id = call.ToolCallId, arguments = Args(call), provider_metadata = Metadata(call) }));
            foreach (var call in calls) history.Add(Node(new { type = "function_call_output", call_id = call.ToolCallId, output = Answer(call) }));
        }
        else if (protocol == ChatProtocol.Messages)
        {
            history.Add(Node(new { role = "assistant", content = calls.Select(call => new { type = "tool_use", id = call.ToolCallId, name, input = call.Input, provider_metadata = Metadata(call) }) }));
            history.Add(Node(new { role = "user", content = calls.Select(call => new { type = "tool_result", tool_use_id = call.ToolCallId, content = Answer(call) }) }));
        }
        else
        {
            history.Add(Node(new { role = "assistant", tool_calls = calls.Select(call => new { type = "function", id = call.ToolCallId, function = new { name, arguments = Args(call) }, provider_metadata = Metadata(call) }) }));
            foreach (var call in calls) history.Add(Node(new { role = "tool", tool_call_id = call.ToolCallId, content = Answer(call) }));
        }
        return body;
    }

    internal static void AddAnthropicSearchHeader(HttpRequestMessage request)
    {
        const string header = "anthropic-beta", search = "advanced-tool-use-2025-11-20";
        var values = request.Headers.TryGetValues(header, out var existing) ? existing.SelectMany(value => value.Split(',')).Select(value => value.Trim()) : [];
        var combined = string.Join(",", values.Append(search).Distinct(StringComparer.OrdinalIgnoreCase));
        request.Headers.Remove(header);
        request.Headers.TryAddWithoutValidation(header, combined);
    }

    // Apply after merging tools from the client, provider settings, and hosted descriptors.
    internal static object WithRequiredToolChoice(object payload, ChatProtocol protocol)
    {
        var body = payload as JsonObject ?? JsonSerializer.SerializeToNode(payload, payload.GetType(), Json)!.AsObject();
        var hasTools = body["tools"] is JsonArray { Count: > 0 }
            || protocol == ChatProtocol.ApiChat && body["providerMetadata"] is JsonObject metadata
                && metadata.Any(entry => entry.Value is JsonObject options && options["tools"] is JsonArray { Count: > 0 });
        if (!hasTools) return payload;
        if (protocol == ChatProtocol.Messages)
        {
            // Anthropic does not allow forced tool use with extended thinking.
            if (body["thinking"] is JsonObject thinking && (string?)thinking["type"] is "enabled" or "adaptive") return payload;
            body["tool_choice"] = new JsonObject { ["type"] = "any" };
        }
        else if (protocol == ChatProtocol.ApiChat) body["toolChoice"] = "required";
        else body["tool_choice"] = "required";
        return body;
    }

    internal static JsonObject HostedDescriptor(ChatProtocol protocol, string name, JsonObject options)
    {
        if (protocol == ChatProtocol.Responses)
        {
            options["type"] = name;
            options["name"] = name;
            return options;
        }
        var schema = new JsonObject { ["type"] = "object", [name] = options };
        return protocol switch
        {
            ChatProtocol.ApiChat => new() { ["name"] = name, ["inputSchema"] = schema },
            ChatProtocol.Messages => new() { ["name"] = name, ["input_schema"] = schema },
            ChatProtocol.ChatCompletions => new() { ["type"] = "function", ["function"] = new JsonObject { ["name"] = name, ["parameters"] = schema } },
            _ => throw new ArgumentOutOfRangeException(nameof(protocol))
        };
    }

    internal static object WithHostedSkills(object payload, ChatProtocol protocol, JsonArray skills)
    {
        if (skills.Count == 0) return payload;
        var body = payload as JsonObject ?? JsonSerializer.SerializeToNode(payload, payload.GetType(), PortableConversations.Json)!.AsObject();
        if (body["tools"] is not JsonArray tools) body["tools"] = tools = new();
        var entries = (JsonArray)skills.DeepClone();
        if (protocol == ChatProtocol.Responses)
            tools.Add(new JsonObject { ["type"] = "skills", ["name"] = "skills", ["skills"] = entries });
        else
        {
            var schema = new JsonObject { ["type"] = "object", ["skills"] = new JsonObject { ["skills"] = entries } };
            tools.Add(protocol switch
            {
                ChatProtocol.ApiChat => new JsonObject { ["name"] = "skills", ["inputSchema"] = schema },
                ChatProtocol.Messages => new JsonObject { ["name"] = "skills", ["input_schema"] = schema },
                ChatProtocol.ChatCompletions => new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = "skills", ["parameters"] = schema } },
                _ => throw new ArgumentOutOfRangeException(nameof(protocol))
            });
        }
        return body;
    }

    internal static object WithFileRead(object payload, ChatProtocol protocol)
    {
        var body = payload as JsonObject ?? JsonSerializer.SerializeToNode(payload, payload.GetType(), PortableConversations.Json)!.AsObject();
        var tools = (body["tools"] ??= new JsonArray()).AsArray();
        tools.Add(HostedDescriptor(protocol, ChatAttachments.FileReadKind, new()));
        return body;
    }

    internal static object WithHostedPlugins(object payload, ChatProtocol protocol, JsonArray plugins)
    {
        if (plugins.Count == 0) return payload;
        var body = payload as JsonObject ?? JsonSerializer.SerializeToNode(payload, payload.GetType(), PortableConversations.Json)!.AsObject();
        if (body["tools"] is not JsonArray tools) body["tools"] = tools = new();
        tools.Add(HostedDescriptor(protocol, "plugins", new() { ["plugins"] = plugins.DeepClone() }));
        return body;
    }

    private static bool ReplayPart(UIMessagePart part, ChatProtocol protocol, UIMessage message, string model, IReadOnlyList<LocalTool> tools, bool replayTools, bool currentTurn,
        Func<string, JsonElement, bool>? resourceReplayScope = null)
    {
        if (part.Type == "text") return true;
        if (part.Type == "file") return message.Role == Role.user;
        if (model == "openai/gpt-audio-1.5" && protocol == ChatProtocol.ApiChat && replayTools && message.Role == Role.assistant
            && LocalToolWire.Invocation(part) is { ProviderExecuted: true, State: "output-available" } audio
            && AudioReceipt(audio.ToolCallId, LocalToolWire.Name(audio))) return true;
        if (LocalToolWire.IsInvocation(part))
            return replayTools && ChatDecisions.ActivityLabel(PortableConversations.Element(part)) is null
                && LocalToolWire.Invocation(part) is { } invocation && LocalToolWire.Replay(protocol, message, invocation, model, tools, currentTurn, resourceReplayScope);
        return protocol == ChatProtocol.ApiChat && part.Type is "reasoning" or "source-url" or "source-document" or "step-start"
            || protocol == ChatProtocol.Messages && model.StartsWith("anthropic/", StringComparison.Ordinal) && message.Role == Role.assistant
                && PortableConversations.MetadataString(message, "model") == model && AnthropicReasoningBlock(part).ValueKind == JsonValueKind.Object;
    }

    internal static JsonElement AnthropicReasoningBlock(UIMessagePart part)
    {
        if (part.Type != "reasoning") return default;
        var metadata = PortableConversations.Value(PortableConversations.Element(part), "providerMetadata");
        var block = PortableConversations.Value(PortableConversations.Value(metadata, "anthropic"), "nativeBlock");
        return PortableConversations.String(block, "type") is "thinking" or "redacted_thinking" ? block : default;
    }

    public static (string? Text, bool Terminal) Receive(ChatProtocol protocol, JsonElement item, ReplyAccumulator? reply, bool direct = false)
    {
        var type = PortableConversations.String(item, "type");
        if (!direct && protocol != ChatProtocol.ApiChat && reply is not null)
        {
            // Responses nests metadata in response; Messages can use message or the frame itself.
            // Chat Completions can report metrics again in a usage frame after finish_reason.
            var envelope = PortableConversations.Value(item, "response");
            if (envelope.ValueKind != JsonValueKind.Object) envelope = PortableConversations.Value(item, "message");
            if (envelope.ValueKind != JsonValueKind.Object) envelope = item;
            reply.RecordNativeGatewayMetrics(PortableConversations.Value(PortableConversations.Value(envelope, "metadata"), "gateway"));
        }
        switch (protocol)
        {
            case ChatProtocol.ApiChat:
                if (type == "text-delta")
                {
                    var delta = item.Deserialize<TextDeltaUIMessageStreamPart>(Json)!;
                    reply?.Apply(item);
                    return (delta.Delta, false);
                }
                reply?.Apply(item);
                return (null, type == "finish");
            case ChatProtocol.Responses:
                // Only the Direct observer consumes usage. An invalid optional counter shouldn't break content streaming.
                var response = !direct || type == "response.output_text.delta" ? item.Deserialize<ResponseStreamPart>(Json) : null;
                var completed = type == "response.completed";
                if (reply is not null)
                {
                    if (type is "response.output_item.added" or "response.output_item.done")
                        ObserveMcpCall(reply, PortableConversations.Value(item, "item"), type == "response.output_item.done");
                    if (completed)
                    {
                        var result = PortableConversations.Value(item, "response");
                        if (!direct) reply.RecordNativeUsage(PortableConversations.Value(result, "usage"), "input_tokens", "output_tokens");
                        if (PortableConversations.Value(result, "output") is { ValueKind: JsonValueKind.Array } parts)
                            foreach (var part in parts.EnumerateArray()) ObserveMcpCall(reply, part, finished: true);
                    }
                }
                if (response is ResponseOutputTextDelta text)
                {
                    reply?.Append("text", $"{text.ItemId}:{text.ContentIndex}", text.Delta);
                    return (text.Delta, false);
                }
                if (type is "response.reasoning_summary_text.delta" or "response.reasoning_text.delta")
                    reply?.Append("reasoning", PortableConversations.String(item, "item_id") ?? "0", PortableConversations.String(item, "delta"));
                return (null, completed);
            case ChatProtocol.Messages:
                if (direct && type is "message_start" or "message_delta" or "message_stop") return (null, type == "message_stop");
                var message = item.Deserialize<MessageStreamPart>(Json)!;
                if (message.Type == "message_start") reply?.RecordNativeUsage(PortableConversations.Value(PortableConversations.Value(item, "message"), "usage"), "input_tokens", "output_tokens");
                if (message.Type == "message_delta") reply?.RecordNativeUsage(PortableConversations.Value(item, "usage"), "input_tokens", "output_tokens");
                if (message.Type == "content_block_start" && message.ContentBlock is { } block)
                {
                    if (!direct && reply is not null) LyriaChatWire.Observe(reply, protocol, PortableConversations.Value(item, "content_block"));
                    if (block.Type == "thinking") reply?.Append("reasoning", $"{message.Index}", block.Thinking);
                    if (block.Type == "text" && !string.IsNullOrEmpty(block.Text))
                    {
                        reply?.Append("text", $"{message.Index}", block.Text);
                        return (block.Text, false);
                    }
                }
                if (message.Type == "content_block_delta" && message.Delta is { } change)
                {
                    if (change.Type == "text_delta")
                    {
                        reply?.Append("text", $"{message.Index}", change.Text);
                        return (change.Text, false);
                    }
                    if (change.Type == "thinking_delta")
                    {
                        if (message.Replayed != true && change.EstimatedTokens is >= 0 and { } estimate) reply?.AddAnthropicThinkingEstimate(estimate);
                        reply?.Append("reasoning", $"{message.Index}", change.Thinking);
                    }
                }
                return (null, message.Type == "message_stop");
            case ChatProtocol.ChatCompletions:
                if (!direct) reply?.RecordNativeUsage(PortableConversations.Value(item, "usage"), "prompt_tokens", "completion_tokens");
                if (PortableConversations.Value(item, "choices") is not { ValueKind: JsonValueKind.Array } choices || choices.GetArrayLength() == 0)
                    return (null, false);
                var choice = choices[0];
                var chatDelta = PortableConversations.Value(choice, "delta");
                if (reply is not null)
                {
                    if (!direct) LyriaChatWire.Observe(reply, protocol, PortableConversations.Value(chatDelta, "mcp_call"));
                    var reasoning = PortableConversations.String(chatDelta, "reasoning_content");
                    if (string.IsNullOrEmpty(reasoning)) reasoning = PortableConversations.String(chatDelta, "reasoning");
                    reply.Append("reasoning", "0", reasoning);
                }
                var content = PortableConversations.String(chatDelta, "content");
                if (content is not null) reply?.Append("text", "0", content);
                return (content, !string.IsNullOrEmpty(PortableConversations.String(choice, "finish_reason")));
            default: throw new ArgumentOutOfRangeException(nameof(protocol));
        }
    }

    internal static bool AudioReceipt(string? id, string? name) => name == "audio_generation"
        && id?.StartsWith("mcp_openai_audio_", StringComparison.Ordinal) == true;

    private static void ObserveMcpCall(ReplyAccumulator reply, JsonElement item, bool finished)
    {
        if (PortableConversations.String(item, "type") != "mcp_call" || PortableConversations.String(item, "id") is not { Length: > 0 } id) return;
        if (PortableConversations.String(item, "server_label") == SciSpaceChat.Provider
            && PortableConversations.String(item, "name") is "scispace_task" or "scispace_artifact") return; // SciSpace retains the native IDs and results for replay.
        if (LyriaChatWire.Observe(reply, ChatProtocol.Responses, item)) return;
        var error = PortableConversations.Value(item, "error");
        var failed = finished && (error.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
            || PortableConversations.String(item, "status") is "failed" or "incomplete");
        var chunk = new JsonObject
        {
            ["type"] = !finished ? "tool-input-start" : failed ? "tool-output-error" : "tool-output-available",
            ["dynamic"] = true, ["providerExecuted"] = true, ["toolCallId"] = $"native-mcp:{id}",
            ["toolName"] = PortableConversations.String(item, "name") ?? "MCP tool"
        };
        if (PortableConversations.String(item, "arguments") is { Length: > 0 } input) chunk["input"] = input;
        if (finished) chunk["output"] = JsonNode.Parse(item.GetRawText());
        if (failed) chunk["errorText"] = (error.ValueKind == JsonValueKind.String ? error.GetString() : PortableConversations.String(error, "message")) ?? "The tool did not complete.";
        reply.Apply(JsonSerializer.SerializeToElement(chunk));
    }
}

using System.Text;
using System.Text.Json;
using Streaik.Vercel.Models;

namespace Streaik.Client;

internal static class LocalToolWire
{
    internal const string ProtocolField = "streaikWindowsToolProtocol";
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<UIMessage, object> Remote = new();
    internal static void MarkRemote(UIMessage message) => Remote.GetValue(message, _ => new());
    internal static bool IsRemote(UIMessage message) => Remote.TryGetValue(message, out _);
    internal static string Name(ToolInvocationPart part) => part.ToolName ?? (part.Type.StartsWith("tool-", StringComparison.Ordinal) ? part.Type[5..] : "");
    internal static bool IsInvocation(UIMessagePart part) => part.Type == "dynamic-tool" || part.Type.StartsWith("tool-", StringComparison.Ordinal);
    internal static ToolInvocationPart? Invocation(UIMessagePart part)
    {
        if (!IsInvocation(part)) return null;
        try { return part as ToolInvocationPart ?? PortableConversations.Element(part).Deserialize<ToolInvocationPart>(ChatWire.Json); }
        catch (JsonException) { return null; }
    }

    internal static IEnumerable<ToolInvocationPart> Invocations(IEnumerable<UIMessagePart> parts) => parts.Select(Invocation).OfType<ToolInvocationPart>();

    internal static JsonElement WithoutResultMetadata(JsonElement output) => output.ValueKind == JsonValueKind.Object && output.TryGetProperty("_meta", out _)
        ? JsonSerializer.SerializeToElement(ToolOutputView.Fields(output, "_meta")) : output;

    internal static UIMessagePart FilterPart(UIMessagePart part, ToolOutputPreferences? preferences)
    {
        var json = PortableConversations.Element(part);
        var output = PortableConversations.Value(json, "output");
        if (PortableConversations.String(json, "state") != "output-available" || output.ValueKind != JsonValueKind.Object) return part;
        var local = PortableConversations.Value(json, "providerExecuted").ValueKind != JsonValueKind.True;
        if (local && Invocation(part) is { } memory && MemoryTools.IsMemory(Name(memory))) return part;
        var windowsTool = local && Invocation(part) is { } call && WindowsLocalPlugins.IsWindowsTool(Name(call));
        var wire = local ? WithoutResultMetadata(output) : output;
        var filtered = preferences?.Filter(wire, structuredText: windowsTool) ?? wire;
        if (filtered.Equals(output)) return part;
        var fields = ToolOutputView.Fields(json, "output");
        fields["output"] = filtered;
        return PortableConversations.Part(JsonSerializer.SerializeToElement(fields));
    }

    internal static bool Replay(ChatProtocol protocol, UIMessage message, ToolInvocationPart part, string model, IReadOnlyList<LocalTool> tools, bool currentTurn = false,
        Func<string, JsonElement, bool>? resourceReplayScope = null) =>
        !IsRemote(message) && message.Role == Role.assistant && PortableConversations.MetadataString(message, ProtocolField) == protocol.Path()
        && message.Metadata?.ContainsKey("streaikWindows") != true
        && PortableConversations.MetadataString(message, "model") == model && part.ProviderExecuted != true
        && part.Input is JsonElement { ValueKind: JsonValueKind.Object } input
        && (tools.Any(tool => tool.Name == Name(part) && (!tool.ReplayCurrentTurnOnly || currentTurn) && (tool.ReplayScope?.Invoke(input) ?? true)
            && (tool.NativeEditorType != EditorTools.ApplyPatch || EditorTools.IsPatchCall(part))) || resourceReplayScope?.Invoke(Name(part), input) == true)
        && (part.State is "output-available" or "output-error" && (protocol != ChatProtocol.ApiChat || part.Approval?.Approved == true)
            || protocol == ChatProtocol.ApiChat && part.State == "approval-responded" && part.Approval?.Approved == false);

    internal static object NativeRequest(ChatProtocol protocol, string model, Conversation conversation, List<string> context,
        IReadOnlyList<LocalTool> tools, Func<UIMessagePart, UIMessage, bool> replay, ToolOutputPreferences? toolOutput = null,
        IReadOnlyList<string>? deferredToolNames = null, string? replayModel = null, bool preserveFiles = false)
    {
        var messages = new List<object>();
        var native = tools.FirstOrDefault(tool => tool.NativeEditorType is not null);
        var functions = tools.Where(tool => !tool.NativeTool);
        var system = context.ToList();
        object TextMessage(string role, string text) => new { role, content = text };
        if (protocol != ChatProtocol.Messages)
            messages.AddRange(system.Select(text => TextMessage("system", text)));

        foreach (var message in conversation.Messages)
        {
            if (message.Role == Role.assistant && (!MemoryTools.HasActivity(message) || message.Parts.Any(part =>
                Invocation(part) is { } tool && MemoryTools.IsMemory(Name(tool)) && replay(part, message)))
                && ClientAsyncToolRun.Replay(message, protocol, replayModel ?? model) is { } asyncHistory)
            {
                messages.AddRange(asyncHistory.Select(item => (object)item));
                continue;
            }
            var parts = message.Parts.Where(part => replay(part, message))
                .Select(part => IsInvocation(part) ? FilterPart(part, toolOutput) : part).ToArray();
            var content = ChatAttachmentWire.NativeContent.From(parts);
            var text = content.Text;
            var calls = Invocations(parts).ToArray();
            var role = message.Role.ToString();
            if (message.Role == Role.system && protocol == ChatProtocol.Messages)
            {
                if (text.Length != 0) system.Add(text);
                continue;
            }
            if (calls.Length == 0)
            {
                if (protocol == ChatProtocol.Messages && parts.Any(part => ChatWire.AnthropicReasoningBlock(part).ValueKind == JsonValueKind.Object))
                {
                    messages.Add(new { role, content = parts.Select(part => ChatWire.AnthropicReasoningBlock(part) is { ValueKind: JsonValueKind.Object } thought
                        ? (object)thought : new { type = "text", text = PartText(part) }).ToArray() });
                    continue;
                }
                if (content.HasContent) messages.Add(new { role, content = content.ForProtocol(protocol, preserveFiles && message.Role == Role.user) });
                continue;
            }
            switch (protocol)
            {
                case ChatProtocol.Responses:
                    if (text.Length != 0) messages.Add(TextMessage(role, text));
                    messages.AddRange(calls.Select<ToolInvocationPart, object>(call => native?.Name == EditorTools.ApplyPatch && Name(call) == native.Name
                        ? EditorTools.PatchCall(call) : new { type = "function_call", call_id = call.ToolCallId, name = Name(call), arguments = Args(call) }));
                    messages.AddRange(calls.Select<ToolInvocationPart, object>(call => native?.Name == EditorTools.ApplyPatch && Name(call) == native.Name
                        ? EditorTools.PatchOutput(call) : new { type = "function_call_output", call_id = call.ToolCallId, output = MemoryTools.ResponsesResult(call) ?? Result(call) }));
                    break;
                case ChatProtocol.Messages:
                    var blocks = parts.Select<UIMessagePart, object>(part => Invocation(part) is { } call
                        ? new { type = "tool_use", id = call.ToolCallId, name = Name(call), input = call.Input }
                        : ChatWire.AnthropicReasoningBlock(part) is { ValueKind: JsonValueKind.Object } thought ? thought
                        : new { type = "text", text = PartText(part) }).ToArray();
                    messages.Add(new { role, content = blocks });
                    messages.Add(new { role = "user", content = calls.Select(call => new
                    { type = "tool_result", tool_use_id = call.ToolCallId, content = native?.Name == Name(call)
                        ? call.ErrorText ?? (call.Output is JsonElement { ValueKind: JsonValueKind.String } result ? result.GetString() : null)
                            ?? "Text Editor failed." : MemoryTools.MessagesResult(call) ?? AnthropicResult(call, deferredToolNames),
                        is_error = call.State == "output-error" }) });
                    break;
                case ChatProtocol.ChatCompletions:
                    messages.Add(new { role, content = text.Length == 0 ? null : text, tool_calls = calls.Select(call => new
                    { id = call.ToolCallId, type = "function", function = new { name = Name(call), arguments = Args(call) } }) });
                    messages.AddRange(calls.Select(call => new { role = "tool", tool_call_id = call.ToolCallId, content = MemoryTools.TextResult(call) ?? Result(call) }));
                    break;
            }
        }

        return protocol switch
        {
            ChatProtocol.Responses => new { model, stream = true, store = false, input = messages,
                tools = functions.Select(tool => new { type = "function", tool.Name, tool.Description, parameters = tool.Schema, strict = false }) },
            ChatProtocol.Messages => new { model, stream = true, max_tokens = 4096, messages,
                system = system.Count > 0 ? system.Select(text => new { type = "text", text }) : null,
                tools = functions.Select(tool => new { tool.Name, tool.Description, input_schema = tool.Schema }) },
            ChatProtocol.ChatCompletions => new { model, stream = true, store = false, messages,
                stream_options = conversation.Target == ChatTarget.Gateway ? new { include_usage = true } : null,
                tools = functions.Select(tool => new { type = "function", function = new { tool.Name, tool.Description, parameters = tool.Schema, strict = false } }) },
            _ => throw new ArgumentOutOfRangeException(nameof(protocol))
        };
    }

    private static string Args(ToolInvocationPart call) => ((JsonElement)call.Input!).GetRawText();
    private static object AnthropicResult(ToolInvocationPart call, IReadOnlyList<string>? deferredNames)
    {
        if (deferredNames is { Count: > 0 } && call.State == "output-available" && Name(call) == ChatMcpTurn.ToolSearchName && call.Output is JsonElement value &&
            PortableConversations.Value(PortableConversations.Value(value, "structuredContent"), "selectedTools") is { ValueKind: JsonValueKind.Array } tools)
        {
            var selected = tools.EnumerateArray().Select(tool => PortableConversations.String(tool, "name")).OfType<string>()
                .Where(name => deferredNames.Contains(name, StringComparer.Ordinal)).Distinct(StringComparer.Ordinal).Take(10)
                .Select(name => new { type = "tool_reference", tool_name = name }).ToArray();
            if (selected.Length != 0) return selected;
        }
        return Result(call);
    }
    private static string? PartText(UIMessagePart part) => PortableConversations.String(PortableConversations.Element(part), "text");
    private static string Result(ToolInvocationPart call) => call.ErrorText is { } error
        ? JsonSerializer.Serialize(new { isError = true, content = new[] { new { type = "text", text = error } } }, ChatWire.Json)
        : JsonSerializer.Serialize(call.Output, ChatWire.Json);
}

/// <summary>Assembles provider-native call frames; none are actionable until the chat stream ends successfully.</summary>
internal sealed class NativeToolCalls(ChatProtocol protocol, bool applyPatch = false, bool captureAsync = false)
{
    internal const int MaxCalls = 16;
    private sealed class Call
    {
        public string? Id, Name;
        public bool Closed;
        public readonly StringBuilder Arguments = new();
        public string? FinalArguments;
        public JsonElement Metadata;
    }
    private readonly Dictionary<string, Call> _calls = new(StringComparer.Ordinal);
    private bool _canContinue;
    internal JsonElement ResponseOutput { get; private set; }
    internal string? MessagesStop { get; private set; }
    private readonly SortedDictionary<int, System.Text.Json.Nodes.JsonObject> _blocks = new();
    internal JsonElement MessageOutput => JsonSerializer.SerializeToElement(_blocks.Values);

    public void Apply(JsonElement item)
    {
        var type = Text(item, "type");
        if (protocol == ChatProtocol.ChatCompletions)
        {
            if (Get(item, "choices") is not { ValueKind: JsonValueKind.Array } choices || choices.GetArrayLength() == 0) return;
            var choice = choices[0];
            if (Text(choice, "finish_reason") is { } finish) _canContinue = finish == "tool_calls";
            if (Get(Get(choice, "delta"), "tool_calls") is not { ValueKind: JsonValueKind.Array } calls) return;
            foreach (var chunk in calls.EnumerateArray())
            {
                var call = GetCall(Index(chunk)); var function = Get(chunk, "function");
                Stamp(call, Text(chunk, "id"), Text(function, "name"));
                CaptureFormMetadata(call, chunk);
                Append(call, Text(function, "arguments"));
            }
        }
        else if (protocol == ChatProtocol.Messages)
        {
            var block = Get(item, "content_block"); var delta = Get(item, "delta");
            if (type == "message_delta" && Text(delta, "stop_reason") is { } reason)
            { MessagesStop = reason; _canContinue = reason == "tool_use"; }
            if (type == "content_block_start" && Text(block, "type") == "tool_use")
            {
                var call = GetCall(Index(item));
                Stamp(call, Text(block, "id"), Text(block, "name"));
                CaptureFormMetadata(call, block);
                if (Get(block, "input") is { ValueKind: JsonValueKind.Object } arg) call.FinalArguments = arg.GetRawText();
            }
            if (type == "content_block_delta" && Text(delta, "type") == "input_json_delta" && _calls.TryGetValue(Index(item), out var partial))
                Append(partial, Text(delta, "partial_json"));
            if (type == "content_block_stop" && _calls.TryGetValue(Index(item), out var stopped)) stopped.Closed = true;
            if (captureAsync && Get(item, "index") is { ValueKind: JsonValueKind.Number } position && position.TryGetInt32(out var index))
                CaptureBlock(type, index, block, delta);
        }
        else if (protocol == ChatProtocol.Responses)
        {
            if (type is "response.output_item.added" or "response.output_item.done")
                AddResponseItem(Get(item, "item"), type == "response.output_item.done");
            if (type == "response.function_call_arguments.delta" && Text(item, "item_id") is { } key)
                Append(GetCall(key), Text(item, "delta"));
            if (type == "response.function_call_arguments.done" && Text(item, "item_id") is { } id)
                GetCall(id).FinalArguments = Text(item, "arguments");
            if (type == "response.completed")
            {
                _canContinue = true;
                if (Get(Get(item, "response"), "output") is { ValueKind: JsonValueKind.Array } output)
                {
                    if (captureAsync) ResponseOutput = output.Clone();
                    foreach (var block in output.EnumerateArray()) AddResponseItem(block, true);
                }
            }
        }
    }

    private void CaptureBlock(string? type, int index, JsonElement block, JsonElement delta)
    {
        if (type == "content_block_start" && block.ValueKind == JsonValueKind.Object)
            _blocks.Add(index, System.Text.Json.Nodes.JsonNode.Parse(block.GetRawText())!.AsObject());
        if (!_blocks.TryGetValue(index, out var current)) return;
        if (type == "content_block_delta" && Text(delta, "type") is { } kind)
        {
            var key = kind switch { "text_delta" => "text", "thinking_delta" => "thinking", "signature_delta" => "signature", _ => null };
            if (key is not null) current[key] = (current[key]?.ToString() ?? "") + Text(delta, key);
        }
        if (type == "content_block_stop" && _calls.TryGetValue(index.ToString(System.Globalization.CultureInfo.InvariantCulture), out var call) && call.Arguments.Length > 0)
            current["input"] = System.Text.Json.Nodes.JsonNode.Parse(call.Arguments.ToString());
    }

    public IEnumerable<JsonElement> Completed()
    {
        if (_calls.Count > 0 && !_canContinue) throw new ClientFailure("The service did not finish its function calls.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var call in _calls.Values)
        {
            if (call.Id is not { Length: > 0 and <= 256 } || call.Name is not { Length: > 0 and <= 64 }
                || !ids.Add(call.Id) || protocol != ChatProtocol.ChatCompletions && !call.Closed)
                throw new ClientFailure("The service returned an incomplete function call.");
            var arguments = protocol == ChatProtocol.Messages && call.Arguments.Length > 0
                ? call.Arguments.ToString() : call.FinalArguments ?? call.Arguments.ToString();
            JsonElement input;
            try
            {
                if (arguments.Length > LocalPlugins.ArgumentLimit) throw new ClientFailure("Function arguments exceeded the supported size.");
                using var document = JsonDocument.Parse(arguments.Length == 0 ? "{}" : arguments);
                if (document.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException();
                input = document.RootElement.Clone();
            }
            catch (JsonException) { throw new ClientFailure("The service returned invalid function arguments."); }
            var chunk = new Dictionary<string, object> { ["type"] = "tool-input-available", ["toolCallId"] = call.Id, ["toolName"] = call.Name, ["input"] = input };
            if (call.Metadata.ValueKind == JsonValueKind.Object) chunk["providerMetadata"] = call.Metadata;
            yield return JsonSerializer.SerializeToElement(chunk);
        }
    }

    private void AddResponseItem(JsonElement item, bool closed)
    {
        if (Text(item, "type") == "apply_patch_call" && applyPatch)
        {
            var itemId = Text(item, "id");
            var callId = Text(item, "call_id");
            if (itemId is not { Length: > 0 and <= 256 } || callId is not { Length: > 0 and <= 256 })
                throw new ClientFailure("Missing Apply Patch call identity.");
            var patch = GetCall(itemId);
            Stamp(patch, callId, EditorTools.ApplyPatch);
            if (!closed) return;
            if (Text(item, "status") != "completed" || Get(item, "operation") is not { ValueKind: JsonValueKind.Object } operation)
                throw new ClientFailure("The service did not finish its Apply Patch call.");
            var input = JsonSerializer.Serialize(new { callId, itemId, operation }, ChatWire.Json);
            if (patch.FinalArguments is { } previous && previous != input && !JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(previous), JsonSerializer.Deserialize<JsonElement>(input)))
                throw new ClientFailure("The service changed a completed Apply Patch call.");
            patch.FinalArguments = input;
            patch.Closed = true;
            return;
        }
        if (Text(item, "type") != "function_call") return;
        if (applyPatch && Text(item, "name") == EditorTools.ApplyPatch)
            throw new ClientFailure("Expected a native Apply Patch call, not a function call.");
        var id = Text(item, "call_id");
        var call = GetCall(Text(item, "id") ?? id ?? throw new ClientFailure("Missing function call ID."));
        Stamp(call, id, Text(item, "name"));
        CaptureFormMetadata(call, item);
        call.Closed |= closed;
        if (closed && Text(item, "arguments") is { } args) call.FinalArguments = args;
    }

    private static void CaptureFormMetadata(Call call, JsonElement item)
    {
        if (call.Name != ProviderInputForm.ToolName || call.Id?.StartsWith(ProviderInputForm.HostedPrefix, StringComparison.Ordinal) != true) return;
        var token = Text(Get(Get(item, "provider_metadata"), "streaik"), "form_continuation");
        if (token is { Length: > 0 and <= 512 * 1024 }) call.Metadata = JsonSerializer.SerializeToElement(new { streaik = new { form_continuation = token } });
    }

    private Call GetCall(string key)
    {
        if (_calls.TryGetValue(key, out var call)) return call;
        if (_calls.Count >= MaxCalls) throw new ClientFailure("The service requested too many function calls in one round.");
        return _calls[key] = new();
    }

    private static void Stamp(Call call, string? id, string? name)
    {
        if (id is not null && call.Id is not null && id != call.Id || name is not null && call.Name is not null && name != call.Name)
            throw new ClientFailure("The service changed the identity of a function call.");
        call.Id ??= id; call.Name ??= name;
    }

    private static void Append(Call call, string? text)
    {
        if (text is null) return;
        if (call.Arguments.Length + text.Length > LocalPlugins.ArgumentLimit) throw new ClientFailure("Function arguments exceeded the supported size.");
        call.Arguments.Append(text);
    }

    private static JsonElement Get(JsonElement item, string name) => PortableConversations.Value(item, name);
    private static string? Text(JsonElement item, string name) => PortableConversations.String(item, name);
    private static string Index(JsonElement item) => Get(item, "index") is { ValueKind: JsonValueKind.Number } index && index.TryGetInt32(out var n) && n >= 0
        ? n.ToString(System.Globalization.CultureInfo.InvariantCulture) : throw new ClientFailure("Missing function call index.");
}

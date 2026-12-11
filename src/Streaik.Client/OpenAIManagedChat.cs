using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Vercel.Models;
using static Streaik.Client.PortableConversations;

namespace Streaik.Client;

internal static class OpenAIManagedChat
{
    internal const string OptionsField = "managed_agents";
    internal const string NativeOptionsField = "streaik_openai_managed_agents";
    private const string Activity = "streaik_openai_agent_tool";
    private const string SessionTool = "create_openai_agent_session";

    internal static JsonObject? Options(JsonObject saved, string model)
    {
        var agent = saved["agent"] as JsonObject;
        var environment = saved["environment"] as JsonObject;
        if (agent is null && (environment is null || !model.StartsWith("openai/agent/", StringComparison.Ordinal))) return null;
        var options = new JsonObject();
        if (agent is not null) options["agent"] = agent.DeepClone();
        if (environment is not null) options["environment"] = environment.DeepClone();
        return options;
    }

    internal static bool Configured(ChatProviderRequest? request) => request is { Provider: "openai" } &&
        Value(request.Options, OptionsField).ValueKind == JsonValueKind.Object;

    internal static ChatProviderRequest WithReference(ChatProviderRequest request, Conversation conversation, string model)
    {
        var token = conversation.Messages.AsEnumerable().Reverse()
            .Where(message => message.Role == Role.assistant && message.Metadata?.TryGetValue("model", out var reported) == true
                && (reported is string id && id == model || reported is JsonElement value && value.ValueKind == JsonValueKind.String && value.ValueEquals(model)))
            .SelectMany(message => message.Parts.AsEnumerable().Reverse()).Select(Element)
            .Where(part => IsSession(part) && String(part, "state") == "output-available")
            .Select(part => String(Value(part, "output"), "session_reference")).FirstOrDefault(value => !string.IsNullOrEmpty(value));
        if (token is null) return request;
        var options = JsonNode.Parse(request.Options.GetRawText())!.AsObject();
        options[OptionsField]!["session_reference"] = token;
        return request with { Options = JsonSerializer.SerializeToElement(options) };
    }

    internal static bool IsSession(UIMessagePart part) => IsSession(Element(part));

    private static bool IsSession(JsonElement part) => Value(part, "providerExecuted").ValueKind == JsonValueKind.True
        && (String(part, "type") == "tool-" + SessionTool || String(part, "type") == "dynamic-tool" && String(part, "toolName") == SessionTool);

    internal static void ObserveNative(ReplyAccumulator reply, ChatProtocol protocol, JsonElement frame)
    {
        if (protocol == ChatProtocol.Responses && String(frame, "type") == "response.output_item.done") Apply(Value(frame, "item"));
        else if (protocol == ChatProtocol.Messages && String(frame, "type") == "content_block_start") Apply(Value(frame, "content_block"));
        else if (protocol == ChatProtocol.ChatCompletions && Value(frame, "choices") is { ValueKind: JsonValueKind.Array } choices)
            foreach (var choice in choices.EnumerateArray())
                if (Value(Value(choice, "delta"), "streaik_openai_agent_tools") is { ValueKind: JsonValueKind.Array } items)
                    foreach (var item in items.EnumerateArray()) Apply(item);

        void Apply(JsonElement item)
        {
            if (String(item, "type") != Activity || Value(item, "provider_executed").ValueKind != JsonValueKind.True
                || String(item, "name") is not { Length: > 0 } name || (String(item, "call_id") ?? String(item, "id")) is not { Length: > 0 } toolCallId
                || Value(item, "input") is not { ValueKind: not JsonValueKind.Undefined } input
                || Value(item, "output") is not { ValueKind: not JsonValueKind.Undefined } output) return;
            reply.Apply(JsonSerializer.SerializeToElement(new { type = "tool-input-available", toolCallId, toolName = name, input, providerExecuted = true }));
            reply.Apply(JsonSerializer.SerializeToElement(new { type = "tool-output-available", toolCallId, output, providerExecuted = true }));
        }
    }
}

using System.Security.Cryptography;
using System.Text.Json;
using Streaik.Vercel.Models;

namespace Streaik.Client;

public sealed record ChatToolApproval(string Name, JsonElement Input, string? Server = null, JsonElement? Result = null);

internal static class ApiChatApprovals
{
    internal const string ScopeField = "streaikWindowsApiChatMcp";
    internal const string Provider = "streaik_mcp_execution_approval";
    internal const string Hosted = "streaik_hosted_mcp_approval";
    internal const string Review = "streaik_mcp_result_review";
    internal const string HostedResult = "streaik_hosted_mcp_result";

    internal static string Scope(string url, string chatId, ChatProviderRequest? provider, string? pluginBinding = null)
    {
        // Hosted receipts are bound to the original native tool configuration. Don't persist that configuration itself.
        var tools = provider is null ? default : PortableConversations.Value(provider.Options, "tools");
        var native = tools.ValueKind == JsonValueKind.Undefined ? (JsonElement?)null : tools;
        var scope = pluginBinding is null ? JsonSerializer.SerializeToUtf8Bytes(new { url, chatId, tools = native })
            : JsonSerializer.SerializeToUtf8Bytes(new { url, chatId, tools = native, pluginBinding });
        return Convert.ToHexString(SHA256.HashData(scope));
    }

    internal static bool IsMcpRequest(ToolInvocationPart call) => call.ProviderExecuted == true
        && LocalToolWire.Name(call) is Provider or Hosted or Review;

    internal static ChatToolApproval Describe(ToolInvocationPart call, JsonElement input)
    {
        var descriptor = PortableConversations.Value(PortableConversations.Value(PortableConversations.Element(call), "approval"), "descriptor");
        JsonElement? result = null;
        if (IsMcpRequest(call) && LocalToolWire.Name(call) == Review)
        {
            if (call.ToolMetadata?.GetValueOrDefault("mcpReviewOutput") is not { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } output)
                throw new ClientFailure("The gateway did not supply the MCP result for review.");
            result = output;
        }
        return new(PortableConversations.String(descriptor, "name") ?? call.Title ?? LocalToolWire.Name(call), input,
            PortableConversations.String(descriptor, "server"), result);
    }

    internal static UIMessagePart? Replay(UIMessagePart part, UIMessage message, UIMessage? frontier, string scope, string model)
    {
        if (message.Role != Role.assistant || PortableConversations.MetadataString(message, ScopeField) != scope
            || PortableConversations.MetadataString(message, "model") != model || message.Metadata?.ContainsKey("streaikWindows") == true
            || LocalToolWire.Invocation(part) is not { ProviderExecuted: true } call) return null;
        // These are gateway-protected provider session references, not local tool results.
        if (call is { State: "output-available", Approval: null, Preliminary: not true, Output: JsonElement receipt }
            && PortableConversations.String(receipt, "receipt") is { Length: > 0 }
            && (model == "audome/agent" && LocalToolWire.Name(call) == "audome_conversation"
                && call.ToolCallId.StartsWith("audome-conversation-", StringComparison.Ordinal)
                || model.StartsWith("everruns/", StringComparison.Ordinal) && LocalToolWire.Name(call) == "everruns_session"
                && call.ToolCallId.StartsWith("everruns-session-", StringComparison.Ordinal)
                || model.StartsWith("t0/", StringComparison.Ordinal) && LocalToolWire.Name(call) == "t0_session"
                && call.ToolCallId.StartsWith("t0-session-", StringComparison.Ordinal))) return part;
        switch (LocalToolWire.Name(call))
        {
            case Provider or Hosted when ReferenceEquals(message, frontier) && call.State == "approval-responded" && call.Approval?.Approved is not null:
            case HostedResult when call.State == "output-available":
                return part;
            case Review when call.Approval?.Approved is not null && call.State is "approval-responded" or "output-available":
                // Only the accepted output is a result. Never send the preview or approval descriptor back.
                var fields = ToolOutputView.Fields(PortableConversations.Element(part), "toolMetadata", "approval");
                fields["approval"] = new { call.Approval.Id, call.Approval.Signature, call.Approval.Approved };
                if (call.Approval.Approved == false) fields.Remove("output");
                return PortableConversations.Part(JsonSerializer.SerializeToElement(fields, ChatWire.Json));
            default:
                return null;
        }
    }
}

using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Client;
using Streaik.Vercel.Models;

internal static class LocalToolChecks
{
    private const string Chart = "local_chart_instructions";
    private const string Delete = "local_conversations_delete_conversation";
    private const string Fetch = "local_conversations_get_conversation";

    internal static async Task RunAsync()
    {
        var dir = Directory.CreateTempSubdirectory("streaik-local-tools-");
        try
        {
            var state = new LocalState(dir.FullName);
            var model = new CatalogItem("openai/test", "Test", null, ["openai"], "language");
            Require(LocalPlugins.Enabled(new Preferences().LocalPlugins).Count == 0, "Local tools must be opt-in.");
            Require(LocalPlugins.Enabled(LocalPlugins.All.Select(plugin => plugin.Id)).Count(tool => !tool.RequiresGatewayApproval && !MemoryTools.IsMemory(tool.Name)) == 14,
                "The Windows plugin catalog must not replace any of the fourteen pre-existing tools.");
            Require(LocalPlugins.Enabled(["local-memory"]).Count == 6, "Memory must expose six operations under one plugin.");

            foreach (var target in new[] { ChatTarget.Gateway, ChatTarget.Agents })
            foreach (var protocol in Enum.GetValues<ChatProtocol>())
            {
                var conversation = Chat(target, "Show a chart");
                conversation.Messages[0].Parts = await AttachmentChecks.CommonPartsAsync(protocol, CancellationToken.None);
                var toolContext = new LocalToolContext([model], state, "profile", conversation.Id);
                var parts = new ReplyAccumulator(model, target, DateTimeOffset.UtcNow);
                var toolActivity = new List<bool>();
                var reviews = 0;
                var count = 0;
                var local = LocalPlugins.Enabled(["local-charts"]);
                var providerSettings = new Dictionary<string, JsonObject> { ["openai"] = JsonNode.Parse("""
                    {"service_tier":"flex","multi_agent":{"enabled":true},"tools":[{"type":"web_search"}]}
                    """)!.AsObject() };
                var configured = target == ChatTarget.Gateway && ChatProviderSettings.Supports("openai", protocol);
                using var http = Http(async request =>
                {
                    Require(request.RequestUri!.AbsolutePath == "/" + protocol.Path(), "Wrong tool endpoint.");
                    var body = await request.Content!.ReadAsStringAsync();
                    using var json = JsonDocument.Parse(body);
                    AttachmentChecks.AssertRequest(protocol, json.RootElement);
                    ChatReasoningChecks.AssertMapping(JsonNode.Parse(body)!.AsObject(), protocol, target == ChatTarget.Gateway ? "high" : null);
                    var defs = json.RootElement.GetProperty("tools");
                    Require(defs.GetArrayLength() == (configured && protocol == ChatProtocol.Responses ? 2 : 1)
                        && defs[0].GetRawText().Contains(Chart), "Wrong declarations.");
                    if (configured)
                    {
                        var options = protocol == ChatProtocol.ApiChat ? json.RootElement.GetProperty("providerMetadata").GetProperty("openai") : json.RootElement;
                        var nativeTools = options.GetProperty("tools");
                        Require(options.GetProperty("service_tier").GetString() == "flex"
                            && nativeTools[nativeTools.GetArrayLength() - 1].GetProperty("type").GetString() == "web_search"
                            && request.Headers.GetValues("OpenAI-Beta").Single() == "responses_multi_agent=v1", "Provider settings were lost on a tool round.");
                        providerSettings["openai"].Clear(); // A turn must have captured the options before its first request.
                    }
                    if (++count == 1) return Sse(Call(protocol, Chart, "{}"));
                    Require(toolActivity.SequenceEqual([true, false]), "The local tool phase should end before the next request.");
                    var resultType = protocol switch
                    {
                        ChatProtocol.ApiChat => "output-available", ChatProtocol.Responses => "function_call_output",
                        ChatProtocol.Messages => "tool_result", _ => "tool_call_id"
                    };
                    Require(body.Contains("winui-chart") && body.Contains("call_123") && body.Contains(resultType), $"{target}/{protocol} lost its result.");
                    if (protocol == ChatProtocol.ApiChat)
                    {
                        var proof = json.RootElement.GetProperty("messages")[1].GetProperty("parts")[0].GetProperty("approval");
                        Require(proof.GetProperty("signature").GetString() == "signed-by-server" && proof.GetProperty("id").GetString() == "approval_123"
                            && proof.GetProperty("approved").GetBoolean(), "Approval ID or signature lost.");
                    }
                    return Sse(Final(protocol));
                });
                Require(await Run(http, conversation, protocol, model, local, toolContext, parts, settings: providerSettings,
                    onLocalToolActivity: toolActivity.Add, reasoning: ChatReasoningLevel.High, approveTool: (review, _) =>
                    {
                        Require(review.Name == Chart && review.Input.GetRawText() == "{}" && toolActivity.Count == 0,
                            "The approval did not show the tool input before execution.");
                        reviews++;
                        return Task.FromResult(true);
                    }) == "Here is the answer.",
                    $"{target}/{protocol}: final streamed reply lost.");
                Require(reviews == (protocol == ChatProtocol.ApiChat ? 1 : 0), $"Unexpected approval UI on {target}/{protocol}.");
                Require(count == 2 && conversation.Messages.Count == 2 && PortableConversations.PartState(conversation.Messages[1].Parts.Single()) == "output-available",
                    $"{target}/{protocol} did not settle the tool call.");
                conversation.Messages.Add(parts.Snapshot(true));
                state.Save("profile", conversation);
                var saved = state.Find("profile", conversation.Id)!;
                Require(PortableConversations.PartState(saved.Messages[1].Parts.Single()) == "output-available", "Tool history did not round-trip.");
                using var disabled = Http(async request =>
                {
                    var body = await request.Content!.ReadAsStringAsync();
                    Require(!body.Contains("call_123") && !body.Contains(Chart) && !body.Contains("winui-chart"), "Disabled plugin was still declared or replayed.");
                    using var json = JsonDocument.Parse(body);
                    AttachmentChecks.AssertRequest(protocol, json.RootElement);
                    return Sse(Final(protocol));
                });
                await Run(disabled, saved, protocol, model, [], toolContext);
            }

            var history = Chat(ChatTarget.Gateway, "History example");
            var other = Chat(ChatTarget.Gateway, "Private profile text");
            state.Save("profile", history);
            state.Save("other", other);
            foreach (var scenario in new[] { "native", "responses", "gateway-approved", "disabled", "cross-profile-read", "cross-profile-delete", "active", "active-approved",
                "truncated", "duplicate", "unapproved", "deny-approval", "cancel-approval", "no-approval-handler" })
            {
                state.Save("profile", history);
                var conversation = scenario is "active" or "active-approved" ? state.Find("profile", history.Id)! : Chat(ChatTarget.Gateway, "Can you edit my history?");
                var requested = scenario is "cross-profile-read" or "cross-profile-delete" ? other.Id : history.Id;
                using var cancellation = new CancellationTokenSource();
                var context = new LocalToolContext([model], state, "profile", conversation.Id) { AllowHistoryDeletion = scenario != "disabled" };
                var count = 0;
                var approvalPrompts = 0;
                var protocol = scenario switch
                {
                    "gateway-approved" or "active-approved" or "unapproved" or "deny-approval" or "cancel-approval" or "no-approval-handler" => ChatProtocol.ApiChat,
                    "responses" => ChatProtocol.Responses,
                    _ => ChatProtocol.ChatCompletions,
                };
                using var http = Http(async request =>
                {
                    var body = await request.Content!.ReadAsStringAsync();
                    if (++count == 1 || scenario == "duplicate")
                        return Sse(Call(protocol, scenario == "cross-profile-read" ? Fetch : Delete, JsonSerializer.Serialize(new { conversationId = requested }),
                            complete: scenario != "truncated", approved: scenario != "unapproved"));
                    Require(body.Contains(scenario switch
                    {
                        "native" or "responses" or "gateway-approved" => "deletedId",
                        "active" or "active-approved" => "active conversation",
                        "disabled" => "deletion is not available on this route",
                        "deny-approval" => "approval-responded",
                        _ => "Conversation not found",
                    }), "The result does not reflect the safe local outcome.");
                    if (scenario == "deny-approval")
                    {
                        using var json = JsonDocument.Parse(body);
                        var part = json.RootElement.GetProperty("messages")[1].GetProperty("parts")[0];
                        Require(!part.GetProperty("approval").GetProperty("approved").GetBoolean() && !part.TryGetProperty("output", out _),
                            "Denial submitted a tool result or failed to return the negative decision.");
                    }
                    Require(!body.Contains("Private profile text"), "Cross-profile access leaked text.");
                    return Sse(Final(protocol));
                });
                var local = LocalPlugins.Enabled(["local-conversations"]);
                var failed = false;
                try
                {
                    await Run(http, conversation, protocol, model, local, context, token: cancellation.Token,
                        approveTool: scenario == "no-approval-handler" ? null : (_, _) =>
                        {
                            approvalPrompts++;
                            Require(state.Find("profile", history.Id) is not null, "The conversation was deleted before the backend approval response.");
                            if (scenario == "cancel-approval") cancellation.Cancel();
                            return Task.FromResult(scenario is "gateway-approved" or "active-approved" or "cancel-approval");
                        });
                }
                catch (ClientFailure) { failed = true; }
                catch (OperationCanceledException) when (scenario == "cancel-approval") { failed = true; }
                Require(failed == (scenario is "truncated" or "duplicate" or "unapproved" or "cancel-approval" or "no-approval-handler"), $"Unexpected outcome: {scenario}.");
                Require(approvalPrompts == (scenario is "gateway-approved" or "active-approved" or "deny-approval" or "cancel-approval" ? 1 : 0), $"Wrong approval prompt count: {scenario}.");
                Require((state.Find("profile", history.Id) is null) == (scenario is "native" or "responses" or "gateway-approved" or "duplicate"), $"Wrong deletion outcome: {scenario}.");
                Require(state.Find("other", other.Id) is not null, "A tool deleted a conversation from another profile.");
            }
        }
        finally { dir.Delete(recursive: true); }
    }

    private static Conversation Chat(ChatTarget target, string text) => new()
    { Target = target, Messages = [PortableConversations.TextMessage(Role.user, text)] };

    internal static string Call(ChatProtocol protocol, string name, string args, bool complete = true, bool approved = true, string callId = "call_123")
    {
        var item = new { id = "fc_" + callId, type = "function_call", call_id = callId, name, arguments = args, status = "completed" };
        var input = JsonSerializer.Deserialize<JsonElement>(args);
        return protocol switch
        {
            ChatProtocol.ApiChat => Frames(new { type = "tool-input-available", toolCallId = callId, toolName = name, input })
                + (approved ? Frames(new { type = "tool-approval-request", toolCallId = callId, approvalId = callId == "call_123" ? "approval_123" : "approval_" + callId, signature = "signed-by-server" }) : "")
                + Frames(new { type = "finish", finishReason = "tool-calls" }) + Done,
            ChatProtocol.Responses => Frames(new { type = "response.output_item.added", item = new { item.id, item.type, item.call_id, item.name, arguments = "" } },
                new { type = "response.function_call_arguments.delta", item_id = item.id, delta = args },
                new { type = "response.output_item.done", item }, new { type = "response.completed", response = new { output = new[] { item }, status = "completed" } }) + Done,
            ChatProtocol.Messages => Frames(new { type = "content_block_start", index = 0, content_block = new { type = "tool_use", id = callId, name, input = new { } } },
                new { type = "content_block_delta", index = 0, delta = new { type = "input_json_delta", partial_json = args } },
                new { type = "content_block_stop", index = 0 }, new { type = "message_delta", delta = new { stop_reason = "tool_use" } }, new { type = "message_stop" }),
            _ => Frames(new { choices = new[] { new { index = 0, delta = new { tool_calls = new[] {
                    new { index = 0, id = callId, type = "function", function = new { name, arguments = args[..1] } } } } } } },
                new { choices = new[] { new { index = 0, delta = new { tool_calls = new[] {
                    new { index = 0, function = new { arguments = args[1..] } } } } } } })
                + (complete ? Frames(new { choices = new[] { new { index = 0, delta = new { }, finish_reason = "tool_calls" } } }) + Done : "")
        };
    }

    private const string Done = "data: [DONE]\n\n";
    private static string Frames(params object[] frames) => string.Concat(frames.Select(frame => "data: " + JsonSerializer.Serialize(frame) + "\n\n"));
    internal static string Final(ChatProtocol protocol) => protocol switch
    {
        ChatProtocol.ApiChat => Frames(new { type = "text-delta", id = "1", delta = "Here is the answer." }, new { type = "finish", finishReason = "stop" }) + Done,
        ChatProtocol.Responses => Frames(new { type = "response.output_text.delta", item_id = "m", content_index = 0, delta = "Here is the answer." },
            new { type = "response.completed", response = new { status = "completed", output = Array.Empty<object>() } }) + Done,
        ChatProtocol.Messages => Frames(new { type = "content_block_delta", index = 0, delta = new { type = "text_delta", text = "Here is the answer." } }, new { type = "message_stop" }),
        _ => Frames(new { choices = new[] { new { index = 0, delta = new { content = "Here is the answer." }, finish_reason = "stop" } } }) + Done
    };

    private static async Task<string> Run(HttpClient http, Conversation chat, ChatProtocol protocol, CatalogItem model, IReadOnlyList<LocalTool> tools,
        LocalToolContext context, ReplyAccumulator? reply = null, CancellationToken token = default, IReadOnlyDictionary<string, JsonObject>? settings = null,
        Action<bool>? onLocalToolActivity = null, ChatReasoningLevel reasoning = ChatReasoningLevel.Default,
        Func<ChatToolApproval, CancellationToken, Task<bool>>? approveTool = null)
    {
        var api = new StreaikApi(http, new Uri("https://test.invalid"), (_, _, _) => ValueTask.CompletedTask);
        var text = new StringBuilder();
        await foreach (var delta in api.StreamChatAsync(protocol, model, chat, token, reply: reply, tools: tools, toolContext: context,
            providerSettings: settings, onLocalToolActivity: onLocalToolActivity, reasoning: reasoning, approveTool: approveTool)) text.Append(delta);
        return text.ToString();
    }

    private static HttpClient Http(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) => new(new Handler(send));
    internal static HttpResponseMessage Sse(string frames) => new(HttpStatusCode.OK) { Content = new StringContent(frames, Encoding.UTF8, "text/event-stream") };
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }
}

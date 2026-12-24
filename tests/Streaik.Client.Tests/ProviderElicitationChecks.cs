using System.Net;
using System.Text;
using System.Text.Json;
using Streaik.Client;
using Streaik.Vercel.Models;

internal static class ProviderElicitationChecks
{
    internal static async Task RunAsync(CancellationToken token)
    {
        var model = new CatalogItem("fixture/unrecognized-model", "Fixture", null, [], "language");
        foreach (var action in new[] { "accept", "decline", "cancel", "invalid" })
        {
            var requests = new List<JsonElement>();
            var opened = 0;
            using var http = new HttpClient(new Handler(async (request, ct) =>
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                requests.Add(body.RootElement.Clone());
                return requests.Count == 1 ? Stream(
                    """{"type":"start","messageId":"answer"}""",
                    """{"type":"start-step"}""",
                    $$$$"""{"type":"tool-input-available","dynamic":true,"providerExecuted":false,"toolName":"ai_input_required","toolCallId":"arbitrary-id","providerMetadata":{"relay":{"token":"opaque"}},"input":{"mode":"{{{{(action == "invalid" ? "url" : "form")}}}}","message":"Choose a decision","requestedSchema":{"type":"object","properties":{"decision":{"type":"string","enum":["approve","deny"]}},"required":["decision"]}}}""",
                    """{"type":"tool-approval-request","toolCallId":"arbitrary-id","approvalId":"fixture-id","signature":"fixture-signature"}""",
                    """{"type":"finish","finishReason":"tool-calls"}""") : Stream(
                    """{"type":"text-start","id":"text"}""",
                    """{"type":"text-delta","id":"text","delta":"continued"}""",
                    """{"type":"text-end","id":"text"}""",
                    """{"type":"finish","finishReason":"stop"}""");
            }));
            var api = new StreaikApi(http, new Uri("https://fixture.test/"), (_, _, _) => ValueTask.CompletedTask);
            var conversation = new Conversation { Target = ChatTarget.Gateway, Messages = [PortableConversations.TextMessage(Role.user, "Ask")] };
            try
            {
                await foreach (var _ in api.StreamChatAsync(ChatProtocol.ApiChat, model, conversation, token,
                    approveTool: (_, _) => throw new InvalidOperationException("A provider input must not use the execution approval callback."),
                    elicitProvider: (form, _) =>
                    {
                        opened++;
                        Check(form.Message == "Choose a decision" && form.Fields.Single().Choices?.Count == 2, "received the real form schema");
                        return Task.FromResult(new ProviderInputAnswer(action, new Dictionary<string, JsonElement>
                        { ["decision"] = JsonSerializer.SerializeToElement("approve") }));
                    })) { }
                Check(action != "invalid", "malformed provider input failed closed");
            }
            catch (ClientFailure) when (action == "invalid")
            {
                Check(opened == 0 && requests.Count == 1, "malformed provider input did not open or continue");
                continue;
            }
            Check(opened == 1 && requests.Count == 2, "form is answered once and continues without a new user message");
            var result = requests[1].GetProperty("messages").EnumerateArray().Last().GetProperty("parts").EnumerateArray()
                .Single(part => PortableConversations.String(part, "toolCallId") == "arbitrary-id");
            Check(result.GetProperty("toolName").ValueEquals("ai_input_required") && result.GetProperty("state").ValueEquals("output-available") &&
                result.GetProperty("approval").GetProperty("signature").ValueEquals("fixture-signature") &&
                result.GetProperty("callProviderMetadata").GetProperty("relay").GetProperty("token").ValueEquals("opaque"), "signed request and metadata survived replay");
            var output = result.GetProperty("output");
            Check(output.GetProperty("action").ValueEquals(action), "preserved the standard MCP action");
            Check(action == "accept" ? output.GetProperty("content").GetProperty("decision").ValueEquals("approve") : !output.TryGetProperty("content", out _),
                "only acceptance sends field values");
            conversation.Messages.Add(PortableConversations.TextMessage(Role.user, "Another turn"));
            await foreach (var _ in api.StreamChatAsync(ChatProtocol.ApiChat, model, conversation, token)) { }
            Check(!requests[2].GetRawText().Contains("arbitrary-id", StringComparison.Ordinal), "answered forms stay out of later prompts");
        }

        foreach (var protocol in new[] { ChatProtocol.ApiChat, ChatProtocol.ChatCompletions, ChatProtocol.Responses, ChatProtocol.Messages })
            await HostedFormAsync(protocol, model, token);
    }

    internal static async Task ReplayProviderSessionsAsync(CancellationToken token)
    {
        foreach (var (provider, id) in new[] { ("everruns", "agent_fixture"), ("t0", "core"), ("audome", "agent") })
        {
            var model = new CatalogItem($"{provider}/{id}", provider, null, [], "language");
            var toolName = provider == "audome" ? "audome_conversation" : $"{provider}_session";
            var toolCallId = provider == "audome" ? "audome-conversation-fixture" : $"{provider}-session-fixture";
            var calls = 0;
            using var http = new HttpClient(new Handler(async (request, ct) =>
            {
                var body = await request.Content!.ReadAsStringAsync(ct);
                if (++calls == 1)
                    return Stream("""{"type":"start","messageId":"first"}""", """{"type":"start-step"}""",
                        JsonSerializer.Serialize(new { type = "tool-input-available", toolCallId, toolName, input = new { }, providerExecuted = true, dynamic = true }),
                        JsonSerializer.Serialize(new { type = "tool-output-available", toolCallId, output = provider == "audome"
                            ? (object)new { receipt = "opaque-fixture-session" } : new { session_id = "session_fixture", receipt = "opaque-fixture-session" }, providerExecuted = true, dynamic = true }),
                        """{"type":"finish","finishReason":"stop"}""");
                Check(body.Contains("opaque-fixture-session", StringComparison.Ordinal) == (calls == 2), $"{provider}: only the same gateway and model replay the protected session");
                return Stream("""{"type":"finish","finishReason":"stop"}""");
            }));
            var api = new StreaikApi(http, new Uri("https://fixture.test/"), (_, _, _) => ValueTask.CompletedTask);
            var conversation = new Conversation { Target = ChatTarget.Gateway, Messages = [PortableConversations.TextMessage(Role.user, "First")] };
            var reply = new ReplyAccumulator(model, conversation.Target, DateTimeOffset.UtcNow);
            await foreach (var _ in api.StreamChatAsync(ChatProtocol.ApiChat, model, conversation, token, reply: reply)) { }
            conversation.Messages.Add(reply.Snapshot(completed: true));
            conversation.Messages.Add(PortableConversations.TextMessage(Role.user, "Continue"));
            await foreach (var _ in api.StreamChatAsync(ChatProtocol.ApiChat, model, conversation, token)) { }
            conversation.Messages.Add(PortableConversations.TextMessage(Role.user, "Different model"));
            await foreach (var _ in api.StreamChatAsync(ChatProtocol.ApiChat, new CatalogItem("fixture/other", "Other", null, [], "language"), conversation, token)) { }
            Check(calls == 3, $"{provider}: all requests completed without a local tool execution");
        }
    }

    private static async Task HostedFormAsync(ChatProtocol protocol, CatalogItem model, CancellationToken token)
    {
        const string id = "call_streaik_form_fixture_0";
        const string name = "ai_input_required";
        var input = JsonSerializer.Deserialize<JsonElement>("""{"mode":"form","message":"Hosted review","requestedSchema":{"type":"object","properties":{}}}""");
        var provider_metadata = new { streaik = new { form_continuation = "protected-fixture" } };
        string Frame(object value) => JsonSerializer.Serialize(value);
        var item = new { type = "function_call", id = "fc_fixture", call_id = id, name, arguments = input.GetRawText(), status = "completed", provider_metadata };
        var count = 0;
        var opened = 0;
        using var http = new HttpClient(new Handler(async (request, ct) =>
        {
            var body = await request.Content!.ReadAsStringAsync(ct);
            if (++count == 2)
            {
                Check(body.Contains("protected-fixture") && body.Contains(id) && body.Contains("cancel"), $"{protocol}: unchanged form answer and ticket were sent");
                return protocol switch
                {
                    ChatProtocol.ApiChat => Stream("""{"type":"finish","finishReason":"stop"}"""),
                    ChatProtocol.Responses => Stream("""{"type":"response.completed","response":{"id":"resp_final","status":"completed","output":[]}}"""),
                    ChatProtocol.Messages => Stream("""{"type":"message_delta","delta":{"stop_reason":"end_turn"}}""", """{"type":"message_stop"}"""),
                    _ => Stream("""{"choices":[{"index":0,"finish_reason":"stop","delta":{}}]}""")
                };
            }
            return protocol switch
            {
                ChatProtocol.ApiChat => Stream(Frame(new { type = "tool-input-available", toolCallId = id, toolName = name, input, dynamic = true, providerMetadata = provider_metadata }),
                    """{"type":"finish","finishReason":"tool-calls"}"""),
                ChatProtocol.Responses => Stream(Frame(new { type = "response.completed", response = new { id = "resp_fixture", status = "completed", output = new[] { item } } })),
                ChatProtocol.Messages => Stream(Frame(new { type = "content_block_start", index = 0, content_block = new { type = "tool_use", id, name, input, provider_metadata } }),
                    """{"type":"content_block_stop","index":0}""", """{"type":"message_delta","delta":{"stop_reason":"tool_use"}}""", """{"type":"message_stop"}"""),
                _ => Stream(Frame(new { choices = new[] { new { index = 0, finish_reason = "tool_calls", delta = new { tool_calls = new[] {
                    new { index = 0, id, type = "function", function = new { name, item.arguments }, provider_metadata } } } } } }))
            };
        }));
        var api = new StreaikApi(http, new Uri("https://fixture.test/"), (_, _, _) => ValueTask.CompletedTask);
        var context = new ChatMcpTurn(ChatTarget.Gateway, protocol, new() { DateTime = new(true, true) }, []);
        var conversation = new Conversation { Target = ChatTarget.Gateway, Messages = [PortableConversations.TextMessage(Role.user, "Review")] };
        await foreach (var _ in api.StreamChatAsync(protocol, model, conversation, token, modelContext: context, elicitProvider: (form, _) =>
        {
            opened++;
            Check(form.Message == "Hosted review", $"{protocol}: the hosted form is displayed");
            return Task.FromResult(new ProviderInputAnswer("cancel"));
        })) { }
        Check(opened == 1 && count == 2, $"{protocol}: the hosted form is answered once");
    }

    private static HttpResponseMessage Stream(params string[] frames) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(string.Concat(frames.Select(frame => $"data: {frame}\n\n")) + "data: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
    };

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request, token);
    }
}

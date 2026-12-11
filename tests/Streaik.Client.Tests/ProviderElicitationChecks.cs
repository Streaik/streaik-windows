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

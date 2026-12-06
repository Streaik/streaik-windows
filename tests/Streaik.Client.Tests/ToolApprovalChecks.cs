using System.Net;
using System.Text;
using System.Text.Json;
using Streaik.Client;
using Streaik.Vercel.Models;

internal static class ToolApprovalChecks
{
    private static readonly CatalogItem Model = new("openai/gpt-4.1-mini", "GPT-4.1 mini", null, ["openai"], "language");
    private const string Input = """{"sku":"A1"}""";
    private const string ApprovalId = "mcpr_inventory";
    private const string Approvals = "streaik_mcp_approvals";
    private const string History = "streaik_mcp_history";

    internal static async Task RunAsync()
    {
        foreach (var approved in new[] { true, false })
        {
            await ApiMcpAsync(ApiChatApprovals.Provider, approved);
            await ApiMcpAsync(ApiChatApprovals.Hosted, approved);
            await ApiMcpAsync(ApiChatApprovals.Review, approved);
            await ResponsesAsync(gateway: true, approved);
            await ResponsesAsync(gateway: false, approved);
        }
        await InvalidResponsesAsync();
        await ResponsesDecisionsAreNotRetriedAsync();
        await OtherDirectResponsesAsync();
    }

    private static async Task ApiMcpAsync(string name, bool approve)
    {
        var chat = Chat(ChatTarget.Gateway);
        var isResult = name == ApiChatApprovals.Review;
        var input = JsonSerializer.Deserialize<JsonElement>(Input);
        var preview = new { value = "private-preview" };
        using var fixture = new Fixture((round, _request, body) =>
        {
            if (round == 1)
            {
                Require(body.GetProperty("tools").GetArrayLength() == 0, "MCP approval should not need local tools.");
                return Sse(new { type = "tool-input-available", toolName = name, toolCallId = "mcp-check", input, providerExecuted = true,
                        dynamic = true, toolMetadata = isResult ? (object)new { mcpReviewOutput = preview } : new { streaikMcpArguments = Input } },
                    new { type = "tool-approval-request", toolCallId = "mcp-check", approvalId = "approval-from-gateway", signature = "original-signature",
                        approvalDescriptor = new { name = "lookup", server = "inventory" } },
                    new { type = "finish", finishReason = "tool-calls" });
            }
            var part = body.GetProperty("messages").EnumerateArray().SelectMany(message => message.GetProperty("parts").EnumerateArray())
                .FirstOrDefault(part => part.TryGetProperty("toolCallId", out var id) && id.GetString() == "mcp-check");
            if (round == 2 || isResult)
            {
                var approval = part.GetProperty("approval");
                Require(approval.GetProperty("id").GetString() == "approval-from-gateway" && approval.GetProperty("signature").GetString() == "original-signature"
                    && approval.GetProperty("approved").GetBoolean() == approve, "The gateway did not receive the original approval with its decision.");
                Require(part.GetProperty("state").GetString() == (isResult && approve ? "output-available" : "approval-responded"), "Incorrect approval state.");
                Require(body.GetRawText().Contains("private-preview") == (isResult && approve), "An unapproved result leaked or an approved result was omitted.");
                if (isResult) Require(!part.TryGetProperty("toolMetadata", out _), "The result preview is not wire history.");
            }
            else Require(part.ValueKind == JsonValueKind.Undefined, "An execution decision was replayed on a later turn.");
            return Sse(new { type = "finish", finishReason = "stop" });
        });
        using var http = new HttpClient(fixture, disposeHandler: false);
        var api = Gateway(http);
        var prompts = 0;
        Task<bool> Prompt(ChatToolApproval approval, CancellationToken _)
        {
            prompts++;
            Require(fixture.Calls == 1 && approval.Name == "lookup" && approval.Server == "inventory"
                && JsonElement.DeepEquals(approval.Input, input) && (approval.Result is not null) == isResult, "MCP review lost the input or context.");
            return Task.FromResult(approve);
        }
        await Drain(api.StreamChatAsync(ChatProtocol.ApiChat, Model, chat, default, approveTool: Prompt,
            onLocalToolActivity: _ => throw new InvalidOperationException("Provider MCP ran locally.")));
        chat.Messages.Add(PortableConversations.TextMessage(Role.user, "Follow up"));
        await Drain(api.StreamChatAsync(ChatProtocol.ApiChat, Model, chat, default, approveTool: Prompt));
        Require(prompts == 1 && fixture.Calls == 3, "API Chat did not complete exactly one approval.");
    }

    private static async Task ResponsesAsync(bool gateway, bool approve)
    {
        var target = gateway ? ChatTarget.Gateway : ChatTarget.Direct;
        var chat = Chat(target);
        var reply = new ReplyAccumulator(Model, target, DateTimeOffset.UtcNow);
        var original = JsonSerializer.SerializeToElement(Request());
        var resultId = gateway ? "mcp_streaik_inventory" : "mcp_inventory";
        var completed = new { type = "mcp_call", id = resultId, name = "lookup", server_label = "inventory", arguments = Input,
            approval_request_id = ApprovalId, output = "found", status = "completed" };
        using var fixture = new Fixture((round, request, body) =>
        {
            Require(request.RequestUri!.AbsoluteUri == (gateway ? "https://gateway.invalid/v1/responses" : "https://api.openai.com/v1/responses"),
                "Approval went to a different endpoint.");
            var items = body.GetProperty("input").EnumerateArray().ToArray();
            if (round == 1) return ApprovalStream(gateway);
            if (round == 2)
            {
                var approval = items.Single(item => Type(item) == "mcp_approval_response");
                Require(approval.GetProperty("approve").GetBoolean() == approve && approval.GetProperty("approval_request_id").GetString() == ApprovalId
                    && JsonElement.DeepEquals(items.Single(item => Type(item) == "mcp_approval_request"), original), "Native decision did not preserve the original item.");
                Require(body.TryGetProperty(Approvals, out var proofs) == gateway, "Gateway proof missing or leaked to Direct.");
                if (gateway) Require(proofs.GetProperty(ApprovalId).GetString() == "gateway-proof", "Wrong native approval proof.");
                return Sse(new { type = "response.completed", response = new { status = "completed", output = new[] { completed }, metadata = gateway
                    ? new Dictionary<string, object> { [History] = new Dictionary<string, string> { [resultId] = "call-receipt" } } : null } });
            }
            Require(!body.TryGetProperty(Approvals, out _) && items.All(item => Type(item) is not ("mcp_approval_request" or "mcp_approval_response")),
                "Native decisions are single-use.");
            Require(items[^2].GetProperty("id").GetString() == resultId && items[^2].GetProperty("output").GetString() == "found"
                && items[^1].GetProperty("role").GetString() == "user", "MCP result was not restored before the next user turn.");
            Require(body.TryGetProperty(History, out var receipts) == gateway, "History receipt missing or leaked to Direct.");
            if (gateway) Require(receipts.GetProperty(resultId).GetString() == "call-receipt", "Wrong native history receipt.");
            return Finished();
        });
        using var http = new HttpClient(fixture, disposeHandler: false);
        using var direct = Direct(fixture);
        var api = Gateway(http);
        var prompts = 0;
        Task<bool> Prompt(ChatToolApproval review, CancellationToken _)
        {
            prompts++;
            Require(fixture.Calls == 1 && review.Name == "lookup" && review.Server == "inventory" && review.Input.GetRawText() == Input,
                "Native review did not use the model-issued tool input.");
            return Task.FromResult(approve);
        }
        IAsyncEnumerable<string> Send(Conversation conversation, ReplyAccumulator? accumulator = null) => gateway
            ? api.StreamChatAsync(ChatProtocol.Responses, Model, conversation, default, reply: accumulator, approveTool: Prompt)
            : direct.StreamChatAsync(ChatProtocol.Responses, Model, conversation, default, reply: accumulator, approveTool: Prompt);

        await Drain(Send(chat, reply));
        Require(chat.Messages.Count == 2 && PortableConversations.PartState(chat.Messages[^1].Parts.Single()) == "approval-responded", "Native approval status was not stored.");
        chat.Messages.Add(reply.Snapshot(true));
        chat = PortableConversations.Parse(PortableConversations.Write(chat));
        chat.Messages.Add(PortableConversations.TextMessage(Role.user, "Follow up"));
        await Drain(Send(chat));
        Require(prompts == 1 && fixture.Calls == 3, "Responses did not complete exactly one approval.");
    }

    private static async Task InvalidResponsesAsync()
    {
        foreach (var scenario in new[] { "missing-proof", "bad-input", "incomplete", "cancelled" })
        {
            var prompts = 0;
            using var cancel = new CancellationTokenSource();
            using var fixture = new Fixture((_, _, _) => scenario == "incomplete"
                ? Sse(new { type = "response.output_item.done", item = Request() })
                : ApprovalStream(scenario != "missing-proof", scenario == "bad-input" ? "[]" : Input));
            using var http = new HttpClient(fixture, disposeHandler: false);
            var chat = Chat(ChatTarget.Gateway);
            var rejected = false;
            try
            {
                await Drain(Gateway(http).StreamChatAsync(ChatProtocol.Responses, Model, chat, cancel.Token, approveTool: (_, _) =>
                {
                    prompts++;
                    cancel.Cancel();
                    return Task.FromResult(true);
                }));
            }
            catch (ClientFailure) when (scenario != "cancelled") { rejected = true; }
            catch (OperationCanceledException) when (scenario == "cancelled") { rejected = true; }
            Require(rejected && prompts == (scenario == "cancelled" ? 1 : 0) && chat.Messages.Count == 1 && fixture.Calls == 1,
                $"{scenario} approval requested input or sent a decision unexpectedly.");
        }
    }

    private static async Task ResponsesDecisionsAreNotRetriedAsync()
    {
        using var fixture = new Fixture((round, _, body) =>
        {
            if (round == 1) return ApprovalStream(true);
            if (round == 2) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            Require(!body.GetRawText().Contains(ApprovalId), "An uncertain native approval outcome retried a prior decision.");
            return Finished();
        });
        using var http = new HttpClient(fixture, disposeHandler: false);
        var api = Gateway(http);
        var chat = Chat(ChatTarget.Gateway);
        var uncertain = false;
        try { await Drain(api.StreamChatAsync(ChatProtocol.Responses, Model, chat, default, approveTool: (_, _) => Task.FromResult(true))); }
        catch (ClientFailure error) { uncertain = error.Message == ResponsesMcp.UnknownOutcome; }
        Require(uncertain && fixture.Calls == 2, "The approved native operation did not report an uncertain outcome.");
        chat.Messages.Add(PortableConversations.TextMessage(Role.user, "New turn"));
        await Drain(api.StreamChatAsync(ChatProtocol.Responses, Model, chat, default, approveTool: (_, _) => throw new InvalidOperationException("A prior approval reopened.")));
    }

    private static async Task OtherDirectResponsesAsync()
    {
        using var fixture = new Fixture((_, _, _) => ApprovalStream(false));
        var profile = ProviderDirectory.All.Single(profile => profile.Id == "openai") with { ApiBaseUrl = "https://compatible.invalid" };
        using var direct = new DirectChatClient(_ => "test-key", [profile], fixture);
        await Drain(direct.StreamChatAsync(ChatProtocol.Responses, Model, Chat(ChatTarget.Direct), default,
            approveTool: (_, _) => throw new InvalidOperationException("A compatible Direct provider requested an approval.")));
        Require(fixture.Calls == 1, "An unsupported Direct route continued an approval.");
    }

    private static HttpResponseMessage ApprovalStream(bool gateway, string input = Input) => Sse(
        new { type = "response.output_item.done", item = Request(input) },
        new { type = "response.completed", response = new { status = "completed", output = new[] { Request(input) }, metadata = gateway
            ? new Dictionary<string, object> { [Approvals] = new Dictionary<string, string> { [ApprovalId] = "gateway-proof" } } : null } });
    private static object Request(string input = Input) => new { type = "mcp_approval_request", id = ApprovalId, name = "lookup", server_label = "inventory", arguments = input };
    private static HttpResponseMessage Finished() => Sse(new { type = "response.completed", response = new { status = "completed", output = Array.Empty<object>() } });
    private static string? Type(JsonElement item) => item.TryGetProperty("type", out var kind) ? kind.GetString() : null;
    private static StreaikApi Gateway(HttpClient http) => new(http, new Uri("https://gateway.invalid"), (_, _, _) => ValueTask.CompletedTask);
    private static DirectChatClient Direct(Fixture fixture) => new(_ => "test-key", ProviderDirectory.All.Where(profile => profile.Id == "openai"), fixture);
    private static Conversation Chat(ChatTarget target) => new() { Target = target, Messages = [PortableConversations.TextMessage(Role.user, "Look up A1")] };
    private static async Task Drain(IAsyncEnumerable<string> input) { await foreach (var _ in input) { } }
    private static void Require(bool condition, string reason) { if (!condition) throw new InvalidOperationException(reason); }
    private static HttpResponseMessage Sse(params object[] frames) => new(HttpStatusCode.OK)
    { Content = new StringContent(string.Concat(frames.Select(frame => $"data: {JsonSerializer.Serialize(frame)}\n\n")), Encoding.UTF8, "text/event-stream") };
    private sealed class Fixture(Func<int, HttpRequestMessage, JsonElement, HttpResponseMessage> response) : HttpMessageHandler
    {
        internal int Calls { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            return response(++Calls, request, body.RootElement);
        }
    }
}

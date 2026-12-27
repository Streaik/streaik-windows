using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Client;
using Streaik.Vercel.Models;
using DecisionRequest = Streaik.Client.DecisionRequest;

internal static class DecisionChecks
{
    private const string Selector = "openai/gpt-6-luna";
    private static readonly CatalogItem First = new(Selector, "Luna", null, ["openai"], "language");
    private static readonly CatalogItem Second = new("anthropic/fixture", "Fixture", "Another model", ["anthropic"], "language");
    private static readonly CatalogItem[] Candidates = [First, Second];

    public static async Task RunAsync(CancellationToken token)
    {
        var conversation = PortableConversations.Parse("""
            {"id":"fixture","messages":[
              {"id":"system","role":"system","parts":[{"type":"text","text":"system settings"}]},
              {"id":"request","role":"user","parts":[{"type":"text","text":"request"},
                {"type":"text","text":"attachment contents","providerMetadata":{"streaik":{"attachmentName":"sample.txt"}}}]},
              {"id":"answer","role":"assistant","parts":[{"type":"reasoning","text":"private reasoning"},
                {"type":"dynamic-tool","toolCallId":"call","toolName":"example","state":"output-available","output":{"value":"tool output"}},
                {"type":"text","text":"answer"}]}]}
            """);
        var evidence = ChatDecisions.ConversationInput(conversation.Messages);
        Check(evidence.GetRawText() == """[{"role":"user","text":"request"},{"role":"assistant","text":"answer"}]""", "Decisions should only receive conversational text.");

        foreach (var endpoint in new[] { DecisionEndpoint.V1, DecisionEndpoint.Api })
        {
            var invalid = false;
            var calls = 0;
            using var client = new HttpClient(new FakeHandler(async (message, ct) =>
            {
                calls++;
                Check(message.RequestUri?.AbsolutePath == "/gateway" + endpoint.Path(), "The Decisions endpoint must be relative to the Gateway root.");
                using var request = JsonDocument.Parse(await message.Content!.ReadAsStringAsync(ct));
                var body = request.RootElement;
                Check(body.GetProperty("model").GetString() == Selector, "The selector must be the request model.");
                var questions = body.GetProperty("questions");
                var selected = invalid ? "openai/unoffered" : Second.Id;
                if (endpoint == DecisionEndpoint.V1)
                {
                    Check(body.GetProperty("input").GetString() == evidence.GetRawText() && questions.GetArrayLength() == 1
                        && questions[0].GetProperty("name").GetString() == "chat_model" && questions[0].GetProperty("choices").GetArrayLength() == 2,
                        "V1 Decisions must use named array questions and choice descriptions.");
                    return Json($$"""{"answers":[{"type":"choice","name":"chat_model","choice":"{{selected}}","confidence":0.8,"probabilities":[{"value":"{{Second.Id}}","probability":0.9},{"value":"{{Second.Id}}","probability":0.1},{"value":"unknown","probability":0.3},{"value":"{{First.Id}}","probability":1.1}]}]}""");
                }
                var question = questions.GetProperty("chat_model");
                var part = body.GetProperty("state")[0];
                Check(part.GetProperty("type").ValueEquals("json") && JsonElement.DeepEquals(part.GetProperty("value"), evidence)
                    && question.GetProperty("instructions").GetString() == "Choose one."
                    && question.GetProperty("criteria").TryGetProperty(Second.Id, out _), "API Decisions must use keyed questions and criteria.");
                return Json($$$$$"""{"answers":{"chat_model":{"type":"choice","choice":"{{{{{selected}}}}}","probabilities":{"{{{{{Second.Id}}}}}":0.9,"unknown":0.3,"{{{{{First.Id}}}}}":1.1}}}}""");
            }));
            var api = new StreaikApi(client, new Uri("https://fixture.invalid/gateway/"), (_, access, _) =>
            {
                Check(access is { Operation: ApiOperation.Decision, Provider: "openai", Item: null, CandidateProviders: null },
                    "Client decisions must authenticate only as the selector provider.");
                return ValueTask.CompletedTask;
            });
            var request = ModelDecision(endpoint, evidence);
            var result = await api.DecideAsync(request, token);
            Check(result.Choice == Second.Id && result.Confidence == (endpoint == DecisionEndpoint.V1 ? 0.8 : null)
                && result.Probabilities is [{ Probability: 0.9 } score] && score.Value == Second.Id,
                "Only offered, valid and unique scores may be shown.");
            invalid = true;
            await RejectAsync(() => api.DecideAsync(request, token));
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            try { await api.DecideAsync(request, cancelled.Token); throw new InvalidOperationException("Decisions ignored cancellation."); }
            catch (OperationCanceledException) { }
            Check(calls == 2, "Cancelled decisions should not dispatch.");
        }

        var localSettings = new Dictionary<string, JsonObject> { ["openai"] = JsonNode.Parse("""{"includeEncryptedReasoning":false}""")!.AsObject() };
        var route = ChatDecisions.RouteRequest(DecisionEndpoint.V1, Selector, "Select a route", ChatProtocol.ApiChat,
            First.Id, conversation.Messages, localSettings, true)!;
        Check(route.Choices.Select(choice => choice.Value).SequenceEqual(["/api/chat", "/v1/responses"]),
            "A route decision must not offer protocols that discard effective provider options.");
        var routeInput = route.Input;
        Check(routeInput.GetProperty("model").GetString() == First.Id && routeInput.GetProperty("browserTools").GetBoolean()
            && routeInput.GetProperty("nativeEndpointHints").EnumerateArray().Select(hint => hint.GetString())
                .SequenceEqual(["/v1/responses", "/v1/chat/completions"]),
            "The route selector must see the final model, provider hints, and tool requirement.");
        Check(ProviderDirectory.Find("openai")?.Endpoints?.GetValueOrDefault("image")?.Contains("/v1/images/edits") == true,
            "The bundled provider profile must preserve non-language endpoint metadata.");
        var noBase = ChatDecisions.RouteRequest(DecisionEndpoint.V1, Selector, "Select a route", ChatProtocol.ApiChat,
            "pyrois/fixture", [], null, false)!;
        var noBaseInput = noBase.Input;
        Check(ProviderDirectory.Find("pyrois")?.Endpoints?.GetValueOrDefault("language")?.Contains("/v1/chat/completions") == true
            && noBaseInput.GetProperty("nativeEndpointHints").GetArrayLength() == 0
            && noBase.Choices.Select(choice => choice.Value).SequenceEqual(["/api/chat", "/v1/responses", "/v1/messages", "/v1/chat/completions"]),
            "A provider without an API base keeps its metadata without adding hints or limiting gateway routes.");
        foreach (var model in new[] { ChatDecisions.InteractiveModel, "openai/agent/sample", "anthropic/agent/agent_test/env_test", "copilot/copilot" })
            Check(ChatDecisions.RouteRequest(DecisionEndpoint.V1, Selector, "Select a route", ChatProtocol.ApiChat, model, [], null, false) is null,
                "Managed and special targets must not run a protocol decision.");
        Check(ChatDecisions.RouteRequest(DecisionEndpoint.Off, Selector, "Select a route", ChatProtocol.ApiChat, First.Id, [], null, false) is null,
            "Off must prevent route decisions.");

        var win = new DecisionResult(Second.Id, 0.9, [new(Second.Id, 0.8)]);
        var decision = ChatDecisions.Activity(DecisionKind.Model, ModelDecision(DecisionEndpoint.V1, "not for export"), Second.Id, win);
        var routeDecision = ChatDecisions.Activity(DecisionKind.Route, route, "/api/chat", fallback: true);
        var failure = ChatDecisions.Activity(DecisionKind.Agent, ModelDecision(DecisionEndpoint.Api, "not for export"), null);
        conversation.Messages.Add(new UIMessage { Id = "routing", Role = Role.assistant, Parts = [decision, routeDecision, failure] });
        var effective = new AgentChatRoute(ChatTarget.Gateway, ChatProtocol.Responses);
        conversation.SetChatSelection(effective, "sample:winner", Second.Id, [First.Id, Second.Id], ["sample:first", "sample:winner"],
            ChatProtocol.ApiChat, agentRouteDefault: true);
        var exchange = PortableConversations.Write(conversation);
        var imported = PortableConversations.Parse(exchange);
        var saved = imported.Messages[^1];
        var cards = ChatTranscript.Group(saved, showDecisions: true, foldTrailingActivity: true).OfType<ReplyActivity>().Single().Pages;
        Check(!exchange.Contains("not for export") && cards.Select(card => card.Title).SequenceEqual(["Decision", "Route decision", "Decision"])
            && cards[1].Status == "Fallback used" && cards[2].Error == "No agent could be selected."
            && ChatTranscript.Group(saved, showDecisions: false, foldTrailingActivity: true).Count == 0,
            "Decision activities must round-trip, preserve ordering/error/fallback, and respect the display preference.");
        Check(imported.Model == Second.Id && imported.AgentKey == "sample:winner" && imported.ModelCandidates!.SequenceEqual([First.Id, Second.Id])
            && imported.AgentCandidates!.SequenceEqual(["sample:first", "sample:winner"]) && imported.RequestedAgentRoute is null,
            "The candidate set and manual route must not be overwritten by the last winner.");
        var forwarded = await CaptureReplyAsync(imported, token);
        Check(!forwarded.Contains("streaik_decision_") && !forwarded.Contains("\"routing\""), "Decision-only messages must not be replayed to the Gateway.");

        await HostedAsync(ChatProtocol.ApiChat, token);
        await HostedAsync(ChatProtocol.Responses, token);
        await CatalogAsync(token);
    }

    private static async Task<string> CaptureReplyAsync(Conversation conversation, CancellationToken token)
    {
        var body = "";
        using var client = new HttpClient(new FakeHandler(async (message, ct) =>
        {
            body = await message.Content!.ReadAsStringAsync(ct);
            return Stream("""{"type":"finish"}""");
        }));
        var api = new StreaikApi(client, new Uri("https://fixture.invalid/"), (_, _, _) => ValueTask.CompletedTask);
        await foreach (var _ in api.StreamChatAsync(ChatProtocol.ApiChat, First, conversation, token)) { }
        return body;
    }

    private static async Task HostedAsync(ChatProtocol protocol, CancellationToken token)
    {
        var request = ModelDecision(DecisionEndpoint.V1, "");
        var hosted = new HostedModelSelection(request, Candidates);
        var round = 0;
        var reported = 0;
        var approvals = 0;
        var invalid = false;
        var auth = new List<ApiAccess>();
        var conversation = new Conversation { Messages = [PortableConversations.TextMessage(Role.user, "Choose the best model")] };
        var reply = new ReplyAccumulator(null, ChatTarget.Gateway, DateTimeOffset.UtcNow);
        var tools = LocalPlugins.Enabled(["local-charts"]);
        var context = new LocalToolContext(Candidates, new LocalState(Path.GetTempPath()), "fixture", conversation.Id);
        using var client = new HttpClient(new FakeHandler(async (message, ct) =>
        {
            Check(message.RequestUri?.AbsolutePath == "/" + protocol.Path(), "The protocol must stay fixed through continuation.");
            using var document = JsonDocument.Parse(await message.Content!.ReadAsStringAsync(ct));
            var body = document.RootElement;
            var offeredTool = body.GetProperty("tools").EnumerateArray().FirstOrDefault(tool => tool.TryGetProperty("name", out var name) && name.ValueEquals("select_model"));
            if (++round == 1)
            {
                var models = protocol == ChatProtocol.ApiChat ? offeredTool.GetProperty("inputSchema").GetProperty("select_model").GetProperty("models")
                    : offeredTool.GetProperty("models");
                Check(body.GetProperty("model").ValueEquals(Selector) && models.EnumerateArray().Select(value => value.GetString()).SequenceEqual([First.Id, Second.Id]),
                    "Hosted mode must submit both candidates and the selector model.");
                if (protocol == ChatProtocol.ApiChat)
                {
                    var metadata = body.GetProperty("providerMetadata");
                    Check(metadata.GetProperty("openai").GetProperty("service_tier").ValueEquals("flex")
                        && metadata.GetProperty("anthropic").GetProperty("max_tokens").GetInt32() == 128000
                        && message.Headers.GetValues("anthropic-version").Single() == "2026-10-21",
                        "Hosted API Chat must carry separate native options for both candidate providers.");
                }
                var id = invalid ? "openai/unoffered" : Second.Id;
                if (protocol == ChatProtocol.Responses)
                    return Stream($$$"""{"type":"response.completed","response":{"id":"response","status":"completed","object":"response","model":"{{{id}}}","created_at":0,"output":[]}}""");
                return Stream("""{"type":"tool-input-available","toolCallId":"fixture-call","toolName":"local_chart_instructions","input":{}}""",
                    """{"type":"tool-approval-request","toolCallId":"fixture-call","approvalId":"fixture-approval"}""",
                    $$$"""{"type":"finish","messageMetadata":{"model":"{{{id}}}"}}""");
            }
            Check(body.GetProperty("model").ValueEquals(Second.Id) && offeredTool.ValueKind == JsonValueKind.Undefined
                && body.GetRawText().Contains("output-available") && body.GetRawText().Contains("winui-chart") && !body.GetRawText().Contains("streaik_decision_"),
                "Hosted continuation must use the reported winner, omit the selector and keep the local tool result.");
            var chosen = body.GetProperty("providerMetadata");
            Check(chosen.GetProperty("anthropic").GetProperty("max_tokens").GetInt32() == 128000 && !chosen.TryGetProperty("openai", out _),
                "The continuation must send only the selected provider's options.");
            return Stream("""{"type":"finish"}""");
        }));
        var api = new StreaikApi(client, new Uri("https://fixture.invalid/"), (_, access, _) => { auth.Add(access); return ValueTask.CompletedTask; });
        await Send();
        Check(round == (protocol == ChatProtocol.ApiChat ? 2 : 1) && approvals == (protocol == ChatProtocol.ApiChat ? 1 : 0)
            && reported == 1 && PortableConversations.MetadataString(reply.Snapshot(true), "model") == Second.Id,
            "Hosted mode must bind reply identity to the reported offered model.");
        Check(auth[0] is { Operation: ApiOperation.Decision, Provider: "openai", CandidateProviders: ["openai", "anthropic"] }
            && (auth.Count == 1 || auth[1] is { Operation: ApiOperation.Chat, Item: { Id: "anthropic/fixture" }, CandidateProviders: null }),
            "Hosted credentials must be scoped to the selector and candidates first, then the actual answer provider only.");
        invalid = true;
        round = 0;
        reply = new(null, ChatTarget.Gateway, DateTimeOffset.UtcNow);
        conversation.Messages.RemoveRange(1, conversation.Messages.Count - 1);
        await RejectAsync(Send);
        Check(round == 1 && reported == 1, "An unoffered hosted winner must not authorize a continuation.");

        async Task Send()
        {
            var settings = new Dictionary<string, System.Text.Json.Nodes.JsonObject> { ["openai"] = new() { ["service_tier"] = "flex" } };
            await foreach (var _ in api.StreamChatAsync(protocol, First, conversation, token, reply: reply,
                tools: tools, toolContext: context, providerSettings: settings, hostedSelection: hosted, onModelSelected: model =>
                { reported++; reply.PrependDecision(ChatDecisions.Activity(DecisionKind.Model, request, model.Id)); }, approveTool: (_, _) =>
                {
                    Check(!invalid && reported == 1, "Hosted approval must wait for the reported winner.");
                    approvals++;
                    return Task.FromResult(true);
                })) { }
        }
    }

    private static async Task CatalogAsync(CancellationToken token)
    {
        using var client = new HttpClient(new FakeHandler((_, _) => Task.FromResult(Json($$"""
            {"data":[{"id":"{{Selector}}","type":"language"},{"id":"{{Selector}}","type":"decision"},{"id":"{{Selector}}","type":"language"}]}
            """))));
        var api = new StreaikApi(client, new Uri("https://fixture.invalid/"), (_, _, _) => ValueTask.CompletedTask);
        var catalog = await api.CatalogAsync(token);
        var agent = new AppAgentDefinition("SelectAgent", "Selects a favorite", "Choose one") { Model = new(Selector) };
        Check(catalog.Select(item => item.Type).SequenceEqual(["language", "decision"]) && ChatDecisions.Selector(agent, catalog, requireCatalog: true) == Selector,
            "Decision entries must remain available for dual-use IDs without duplicating answer candidates.");
        var configured = agent with { Models = [new(Selector, "language"), new("openai/explicit-router", "decision")] };
        Check(AgentChatRoute.GatewayRouter(configured, catalog) == "openai/explicit-router" && AgentChatRoute.GatewayRouter(agent, catalog) == Selector,
            "An explicit agent router must win even if a configured answer model is also listed for Decisions.");
    }

    private static DecisionRequest ModelDecision(DecisionEndpoint endpoint, string input) => ModelDecision(endpoint, JsonSerializer.SerializeToElement(input));

    private static DecisionRequest ModelDecision(DecisionEndpoint endpoint, JsonElement input) => new(endpoint, Selector, "Choose one.",
        Candidates.Select(ChatDecisions.ModelOption).ToArray(), input);
    private static HttpResponseMessage Json(string value) => new(HttpStatusCode.OK) { Content = new StringContent(value, Encoding.UTF8, "application/json") };
    private static HttpResponseMessage Stream(params string[] frames) => new(HttpStatusCode.OK)
        { Content = new StringContent(string.Concat(frames.Select(frame => $"data: {frame}\n\n")), Encoding.UTF8, "text/event-stream") };
    private static async Task RejectAsync(Func<Task> run)
    {
        try { await run(); throw new InvalidOperationException("An unoffered winner was accepted."); }
        catch (ClientFailure) { }
    }
    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
}

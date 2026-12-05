using System.Net;
using System.Text;
using System.Text.Json;
using Streaik.Client;
using Streaik.Vercel.Models;

internal static class AgentChatChecks
{
    public static async Task RunAsync(CancellationToken token)
    {
        var gateway = new AgentChatRoute(ChatTarget.Gateway, ChatProtocol.ApiChat);
        var responses = new AgentChatRoute(ChatTarget.Gateway, ChatProtocol.Responses);
        var hosted = new AgentChatRoute(ChatTarget.Agents, ChatProtocol.ApiChat);
        Require(AgentChatRoute.Resolve(null, true, true, null) == gateway, "Agents should default to Gateway API Chat.");
        Require(AgentChatRoute.Resolve(null, true, true, "https://other.invalid/api/chat") == gateway, "An agent cannot choose an arbitrary endpoint.");
        Require(AgentChatRoute.Resolve(null, true, true, "responses") == responses, "The legacy Responses transport was lost.");
        Require(AgentChatRoute.Resolve(hosted, true, true, "/v1/responses") == hosted, "An available explicit route must win.");
        Require(AgentChatRoute.Resolve(hosted, true, false, "/v1/responses") == responses, "An unavailable hosted route should fall back to Gateway.");
        Require(AgentChatRoute.Resolve(null, false, true, null) == hosted
            && AgentChatRoute.Resolve(null, false, false, null) is null, "Agent chat must not require a Gateway or offer an unavailable route.");

        var preferred = new CatalogItem("provider/preferred", "Preferred", null, ["provider"], "language");
        var answer = preferred with { Id = "provider/answer" };
        var configured = AppAgentDefinition.FromDetails(JsonSerializer.Deserialize<JsonElement>("""
            {"id":"Central","agent":{"name":"Central","description":"A chat agent","instructions":"Be brief.","transport":"/v1/responses",
              "models":[{"id":"provider/preferred","type":"decision"},{"id":"provider/missing"},{"id":"provider/answer","type":"language"}]}}
            """))!;
        Require(configured.Transport == "/v1/responses" && AgentChatRoute.GatewayModel(configured, [preferred, answer], preferred) == answer,
            "Gateway agent chat must choose a configured answer model, not a router or an unavailable model.");
        Require(AgentChatRoute.GatewayModel(configured, [preferred], preferred) is null, "A missing configured answer must not silently use the preferred model.");
        Require(AgentChatRoute.GatewayModel(configured with { Models = [] }, [answer, preferred], preferred) == preferred,
            "An agent without configured models should use the preferred compatible model.");
        Require(AppAgentDefinition.FromDetails(JsonSerializer.Deserialize<JsonElement>("""{"id":"Central"}""")) is null,
            "A hosted agent without a readable definition cannot run on Gateway.");

        var chat = new Conversation { Messages = [PortableConversations.TextMessage(Role.user, "Hello")] };
        var instructions = configured.Instructions;
        chat.SetChatSelection(gateway, "remote:Central", answer.Id);
        await SendAsync("gateway", gateway, answer, instructions, null, body =>
        {
            Require(body.GetProperty("model").GetString() == answer.Id && !body.TryGetProperty("agent", out _), "Gateway must receive the model ID, not an inline agent.");
            var system = body.GetProperty("messages")[0];
            Require(system.GetProperty("role").GetString() == "system" && system.GetProperty("parts")[0].GetProperty("text").GetString() == instructions,
                "Gateway agent instructions were not sent before user history.");
        });
        chat.Messages.Add(PortableConversations.TextMessage(Role.assistant, "Gateway reply"));

        var central = preferred with { Id = "Central" };
        chat.SetChatSelection(hosted, "remote:Central", central.Id);
        await SendAsync("agents", hosted, central, instructions, null, body =>
        {
            Require(body.GetProperty("model").GetString() == central.Id && !body.TryGetProperty("agent", out _), "A central agent must be sent by ID.");
            Require(body.GetProperty("messages")[0].GetProperty("role").GetString() == "user", "A hosted run must not include Gateway instructions.");
        });
        await SendAsync("agents", hosted, central, null, configured, body =>
        {
            Require(!body.TryGetProperty("model", out _) && body.GetProperty("agent").GetProperty("instructions").GetString() == instructions,
                "A bundled agent on the hosted route must be sent inline instead of as a catalog ID.");
        });
        chat.Messages.Add(PortableConversations.TextMessage(Role.assistant, "Hosted reply"));

        var saved = PortableConversations.Parse(PortableConversations.Write(chat));
        Require(saved.AgentKey == "remote:Central" && saved.AgentProtocol == hosted.Protocol && saved.Target == hosted.Target
            && saved.TargetFor(saved.Messages[1]) == ChatTarget.Gateway && saved.TargetFor(saved.Messages[2]) == ChatTarget.Agents,
            "Agent selection, route, and the original route of each reply must survive history round trips.");
        saved.SetChatSelection(gateway, null, preferred.Id);
        Require(saved.AgentKey is null && saved.AgentProtocol is null && saved.TargetFor(saved.Messages[2]) == ChatTarget.Agents,
            "Returning to model chat must clear the last agent without changing prior reply routes.");
        var legacy = new Conversation { Target = ChatTarget.Agents, Model = "Central" };
        Require(legacy.AgentKey == "remote:Central", "Legacy hosted conversations must reopen with their agent selected.");

        async Task SendAsync(string service, AgentChatRoute route, CatalogItem model, string? prompt, AppAgentDefinition? inline, Action<JsonElement> inspect)
        {
            using var http = new HttpClient(new FakeHandler(async (request, cancellation) =>
            {
                Require(request.RequestUri?.AbsolutePath == $"/{service}/{route.Protocol.Path()}", "Chat used the wrong route.");
                using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellation));
                inspect(json.RootElement);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("data: {\"type\":\"text-delta\",\"delta\":\"Reply\"}\n\ndata: {\"type\":\"finish\"}\n\n", Encoding.UTF8, "text/event-stream")
                };
            }));
            var api = new StreaikApi(http, new Uri($"https://test.invalid/{service}/"), (_, access, _) =>
            {
                Require(access.Operation == ApiOperation.Chat && access.Item == model, "Chat credentials must be resolved from the actual selection.");
                return ValueTask.CompletedTask;
            });
            var reply = new StringBuilder();
            await foreach (var part in api.StreamChatAsync(route.Protocol, model, chat, token, instructions: prompt, inlineAgent: inline)) reply.Append(part);
            Require(reply.ToString() == "Reply", "Agent replies must use the existing chat stream.");
        }
    }

    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}

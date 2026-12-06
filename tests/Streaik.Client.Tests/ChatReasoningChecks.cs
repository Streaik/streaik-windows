using System.Text.Json.Nodes;
using Streaik.Client;
using Streaik.Vercel.Models;

internal static class ChatReasoningChecks
{
    private static readonly string[] Fields = ["reasoning", "reasoning_effort", "thinking", "output_config"];

    internal static async Task RunAsync(CancellationToken token)
    {
        CheckPreferences();
        foreach (var protocol in Enum.GetValues<ChatProtocol>())
        foreach (var (level, effort) in new (ChatReasoningLevel, string?)[]
        {
            (ChatReasoningLevel.Default, null), (ChatReasoningLevel.Low, "low"),
            (ChatReasoningLevel.Medium, "medium"), (ChatReasoningLevel.High, "high")
        })
        {
            AssertMapping(await SendAsync(ChatTarget.Gateway, protocol, level, token), protocol, effort);
            if (protocol != ChatProtocol.ApiChat)
                AssertMapping(await SendAsync(ChatTarget.Direct, protocol, level, token), protocol, effort);
        }

        foreach (var protocol in Enum.GetValues<ChatProtocol>())
            AssertMapping(await SendAsync(ChatTarget.Agents, protocol, ChatReasoningLevel.High, token), protocol, null);

        foreach (var target in new[] { ChatTarget.Gateway, ChatTarget.Direct })
        {
            await CheckOptionsAsync(target, ChatProtocol.Responses, """{"reasoning":{"summary":"auto"}}""",
                """{"reasoning":{"summary":"auto","effort":"high"}}""");
            await CheckOptionsAsync(target, ChatProtocol.Responses, """{"Reasoning":{"Effort":"low","summary":"auto"}}""",
                """{"Reasoning":{"Effort":"low","summary":"auto"}}""");
            await CheckOptionsAsync(target, ChatProtocol.Responses, """{"reasoning":null}""", """{"reasoning":null}""");
            await CheckOptionsAsync(target, ChatProtocol.Messages, """{"thinking":{"type":"disabled"}}""",
                """{"thinking":{"type":"disabled"}}""");
            await CheckOptionsAsync(target, ChatProtocol.Messages,
                """{"thinking":{"type":"adaptive","display":"omitted"},"output_config":{"task_budget":{"total":5000}}}""",
                """{"thinking":{"type":"adaptive","display":"omitted"},"output_config":{"task_budget":{"total":5000},"effort":"high"}}""");
            await CheckOptionsAsync(target, ChatProtocol.Messages, """{"output_config":{"effort":"low"}}""",
                """{"thinking":{"type":"adaptive"},"output_config":{"effort":"low"}}""");
        }
        await CheckOptionsAsync(ChatTarget.Direct, ChatProtocol.ChatCompletions, """{"REASONING_EFFORT":"low"}""",
            """{"REASONING_EFFORT":"low"}""");

        var apiChat = await SendAsync(ChatTarget.Gateway, ChatProtocol.ApiChat, ChatReasoningLevel.High, token,
            """{"reasoning":{"effort":"low"}}""");
        AssertMapping(apiChat, ChatProtocol.ApiChat, "high");
        Require((string?)apiChat["providerMetadata"]?["openai"]?["reasoning"]?["effort"] == "low",
            "API Chat reasoning changed explicit provider metadata instead of passing through separately.");

        async Task CheckOptionsAsync(ChatTarget target, ChatProtocol protocol, string options, string expected)
        {
            var body = await SendAsync(target, protocol, ChatReasoningLevel.High, token, options);
            AssertFields(body, JsonNode.Parse(expected)!.AsObject(), $"{target}/{protocol} overwrote explicit settings or failed to fill missing effort.");
        }
    }

    internal static void AssertMapping(JsonObject body, ChatProtocol protocol, string? effort)
    {
        var effortConfig = new JsonObject { ["effort"] = effort };
        JsonObject expected = effort is null ? new() : protocol switch
        {
            ChatProtocol.ApiChat => new() { ["reasoning"] = effort },
            ChatProtocol.Responses => new() { ["reasoning"] = effortConfig },
            ChatProtocol.Messages => new() { ["thinking"] = new JsonObject { ["type"] = "adaptive" }, ["output_config"] = effortConfig },
            _ => new() { ["reasoning_effort"] = effort }
        };
        AssertFields(body, expected, $"Wrong reasoning fields on {protocol} for {effort ?? "Default"}.");
    }

    private static void AssertFields(JsonObject body, JsonObject expected, string failure)
    {
        var actual = new JsonObject(body.Where(entry => Fields.Contains(entry.Key, StringComparer.OrdinalIgnoreCase))
            .Select(entry => KeyValuePair.Create(entry.Key, entry.Value?.DeepClone())));
        Require(JsonNode.DeepEquals(actual, expected), $"{failure} Received {actual.ToJsonString()}");
    }

    private static async Task<JsonObject> SendAsync(ChatTarget target, ChatProtocol protocol, ChatReasoningLevel level, CancellationToken token,
        string? options = null)
    {
        var provider = protocol switch { ChatProtocol.Messages => "anthropic", ChatProtocol.ChatCompletions => "fixture", _ => "openai" };
        var model = new CatalogItem(provider + "/test", "Fixture", null, [provider], "language");
        var conversation = new Conversation { Target = target, Messages = [PortableConversations.TextMessage(Role.user, "test")] };
        var root = new Uri("https://fixture.invalid/");
        var settings = options is null ? null : new Dictionary<string, JsonObject> { [provider] = JsonNode.Parse(options)!.AsObject() };
        JsonObject? posted = null;
        using var handler = new Handler(async (request, cancellation) =>
        {
            Require(request.RequestUri?.AbsolutePath == "/" + protocol.Path(), "The reasoning level changed the request route.");
            posted = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellation))!.AsObject();
            return ChatProviderChecks.Sse(protocol);
        });

        if (target == ChatTarget.Direct)
        {
            var profile = new ProviderProfile(provider, provider, null, null, null, null, null)
                { ApiBaseUrl = root.AbsoluteUri, ChatEndpoints = ["/" + protocol.Path()] };
            using var direct = new DirectChatClient(_ => "fixture-key", [profile], handler);
            await foreach (var _ in direct.StreamChatAsync(protocol, model, conversation, token, providerSettings: settings, reasoning: level)) { }
        }
        else
        {
            using var http = new HttpClient(handler, disposeHandler: false);
            var api = new StreaikApi(http, root, (_, _, _) => ValueTask.CompletedTask);
            await foreach (var _ in api.StreamChatAsync(protocol, model, conversation, token, providerSettings: settings, reasoning: level)) { }
        }
        return posted ?? throw new InvalidOperationException("No chat request was sent.");
    }

    private static void CheckPreferences()
    {
        var dir = Directory.CreateTempSubdirectory("streaik-reasoning-");
        try
        {
            var state = new LocalState(dir.FullName);
            var path = Path.Combine(dir.FullName, "settings.json");
            File.WriteAllText(path, """{"theme":"Dark"}""");
            var saved = state.ReadPreferences();
            Require(saved is { Reasoning: ChatReasoningLevel.Default, Theme: "Dark" }, "Existing preferences should get Default reasoning.");
            foreach (var level in Enum.GetValues<ChatReasoningLevel>())
            {
                saved.Reasoning = level;
                state.Save(saved);
                Require(state.ReadPreferences().Reasoning == level, "The selected reasoning preference was not saved.");
            }
            File.WriteAllText(path, """{"reasoning":99,"theme":"Dark"}""");
            Require(state.ReadPreferences() is { Reasoning: ChatReasoningLevel.Default, Theme: "Dark" },
                "An unknown reasoning preference should fall back without discarding other settings.");
        }
        finally { dir.Delete(recursive: true); }
    }

    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
}

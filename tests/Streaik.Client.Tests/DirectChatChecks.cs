using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Client;
using Streaik.Vercel.Models;

internal static class DirectChatChecks
{
    public static async Task RunAsync(CancellationToken token)
    {
        const string openai = "openai/gpt-6-luna", anthropic = "anthropic/claude-test", router = "router/vendor/model";
        var profiles = new[]
        {
            Profile("openai", "https://first.example", "/v1/responses"),
            Profile("anthropic", "https://second.example", "/v1/messages"),
            Profile("router", "https://third.example/nested/api/", "/v1/chat/completions"),
            Profile("bad", "https://bad.example/?destination=anywhere", "/v1/responses"),
            Profile("gateway", "https://gateway.example/", "/api/chat"),
            Profile("nonlanguage", "https://media.example/", "/v1/images/generations"),
            Profile("denied", "https://denied.example/", "/v1/chat/completions")
        };
        var keys = profiles.ToDictionary(profile => profile.Id, profile => profile.Id + "-key");
        var requests = new List<string>();
        using var client = new DirectChatClient(keys.GetValueOrDefault, profiles, new Handler(async (request, ct) =>
        {
            var uri = request.RequestUri!;
            var provider = uri.Host switch
            {
                "first.example" => "openai", "second.example" => "anthropic", "third.example" => "router", "denied.example" => "denied",
                _ => throw new Exception("Request outside the catalog: " + uri)
            };
            lock (requests) requests.Add(uri.AbsoluteUri);
            Check(!request.Headers.Any(header => header.Key.StartsWith("X-", StringComparison.OrdinalIgnoreCase)
                && !header.Key.Equals("x-api-key", StringComparison.OrdinalIgnoreCase)), "Streaik service credentials leaked to Direct.");
            if (provider == "anthropic")
                Check(request.Headers.GetValues("x-api-key").Single() == "anthropic-key" && request.Headers.Authorization is null,
                    "Messages must use only the Anthropic key.");
            else Check(request.Headers.Authorization?.ToString() == $"Bearer {provider}-key", "Wrong Bearer credential.");

            if (request.Method == HttpMethod.Get)
                return provider switch
                {
                    "openai" => Json("""{"data":[{"id":"gpt-6-luna"},{"id":"gpt-image-1"}]}"""),
                    "anthropic" when uri.Query.Length == 0 => Json("""{"data":[],"has_more":true,"last_id":"page/2"}"""),
                    "anthropic" => Json("""{"data":[{"id":"claude-test","type":"model"}],"has_more":false}"""),
                    "router" => Json("""{"data":[{"id":"vendor/model","architecture":{"output_modalities":["text"]}},{"id":"vendor/image","architecture":{"output_modalities":["image"]}}]}"""),
                    _ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
                };

            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var body = json.RootElement;
            Check(body.GetProperty("stream").GetBoolean() && !body.TryGetProperty("providerMetadata", out _)
                && !body.TryGetProperty("authorization", out _) && !body.TryGetProperty("gateway", out _), "Only native options belong in Direct payloads.");
            switch (provider)
            {
                case "openai":
                    Check(uri.AbsolutePath == "/v1/responses" && body.GetProperty("model").GetString() == "gpt-6-luna"
                        && body.GetProperty("input").GetRawText().Contains("hello") && body.GetProperty("temperature").GetDouble() == .25
                        && !body.GetProperty("store").GetBoolean(), "Responses lost native options or allowed overrides.");
                    return Sse("""{"type":"response.output_text.delta","item_id":"msg","output_index":0,"content_index":0,"delta":"Responses"}""",
                        """{"type":"response.completed","response":{"id":"resp","status":"completed"}}""");
                case "anthropic":
                    Check(uri.AbsolutePath == "/v1/messages" && body.GetProperty("model").GetString() == "claude-test"
                        && body.GetProperty("max_tokens").GetInt32() == 50 && body.GetProperty("system").GetRawText().Contains("Instructions")
                        && request.Headers.GetValues("anthropic-version").Single() == "2023-06-01"
                        && request.Headers.GetValues("anthropic-beta").Single() == "example-beta" && !body.TryGetProperty("anthropic-beta", out _),
                        "Messages lost agent settings, instructions, or native headers.");
                    return Sse("""{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Messages"}}""",
                        """{"type":"message_stop"}""");
                case "router":
                    Check(uri.AbsolutePath == "/nested/api/v1/chat/completions" && body.GetProperty("model").GetString() == "vendor/model"
                        && body.GetProperty("top_p").GetDouble() == .5 && !body.TryGetProperty("stream_options", out _), "Completions lost its base path, native model ID or native options.");
                    return Sse("""{"choices":[{"index":0,"delta":{"content":"Completions"},"finish_reason":null}]}""", "[DONE]");
                default: throw new Exception("Unexpected chat request.");
            }
        }));

        var loaded = await client.CatalogAsync(keys.Keys, token);
        var rows = CatalogExport.ModelRows(loaded).ToArray();
        Check(rows.Any(row => row.GetProperty("id").GetString() == "vendor/image" && row.TryGetProperty("architecture", out _))
            && rows.Any(row => row.GetProperty("id").GetString() == "claude-test" && row.GetProperty("type").GetString() == "model"),
            "Direct export lost original IDs, native types, pagination or non-chat rows.");
        var catalog = loaded.ToDictionary(model => model.Id);
        Check(catalog.Count == 3 && catalog.ContainsKey(openai) && catalog.ContainsKey(anthropic) && catalog.ContainsKey(router)
            && requests.Contains("https://second.example/v1/models?after_id=page%2F2"), "Discovery did not apply catalog filtering or native pagination.");
        Check(client.Routes([catalog[openai]]).SequenceEqual([ChatProtocol.Responses]) && client.Routes(catalog.Values, requireAll: true).Length == 0,
            "Route compatibility didn't follow the selection.");

        var conversation = new Conversation { Target = ChatTarget.Direct, Messages = [PortableConversations.TextMessage(Role.user, "hello", "user")] };
        var settings = new Dictionary<string, JsonObject>
        {
            ["openai"] = JsonNode.Parse("""{"temperature":0.25,"model":"wrong","store":true,"stream":false,"gateway":{},"authorization":"other"}""")!.AsObject(),
            ["router"] = new() { ["top_p"] = .5 }
        };
        using var definitionJson = JsonDocument.Parse("""{"agent":{"name":"Native agent","instructions":"Instructions","models":[{"id":"openai/gpt-6-luna"},{"id":"anthropic/claude-test","providerMetadata":{"max_tokens":50,"anthropic-version":"2023-06-01","anthropic-beta":"example-beta"}}]}}""");
        var definition = AppAgentDefinition.FromDetails(definitionJson.RootElement)!;
        var answer = AgentChatRoute.DirectModel(definition, catalog.Values.Where(model => client.Supports(model, ChatProtocol.Messages)), catalog[openai]);
        Check(answer?.Id == anthropic, "Direct agent did not pick its first compatible configured answer.");
        await Stream(ChatProtocol.Responses, catalog[openai], settings, "Responses");
        await Stream(ChatProtocol.Messages, catalog[anthropic], ChatProviderSettings.AgentOptions(definition, anthropic, direct: true), "Messages", definition.Instructions);
        await Stream(ChatProtocol.ChatCompletions, catalog[router], settings, "Completions");

        var count = requests.Count;
        await Fails(ChatProtocol.Messages, catalog[openai]);
        await Fails(ChatProtocol.ApiChat, catalog[openai]);
        keys.Remove("openai");
        await Fails(ChatProtocol.Responses, catalog[openai]);
        Check(requests.Count == count, "An unavailable route or missing key still triggered an HTTP request.");

        conversation.SetChatSelection(new(ChatTarget.Direct, ChatProtocol.Messages), "native", anthropic);
        var restored = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(conversation, PortableConversations.Json), PortableConversations.Json)!;
        Check(restored.Target == ChatTarget.Direct && restored.DirectProtocol == ChatProtocol.Messages && restored.AgentKey == "native", "Direct conversation route was not portable.");
        Check(AgentChatRoute.Resolve(new(ChatTarget.Direct, ChatProtocol.Messages), true, true, null, [])?.Target == ChatTarget.Direct,
            "An explicitly requested Direct route must not fall back to a different target.");

        async Task Stream(ChatProtocol protocol, CatalogItem model, IReadOnlyDictionary<string, JsonObject>? options, string expected, string? instructions = null)
        {
            var text = new StringBuilder();
            await foreach (var delta in client.StreamChatAsync(protocol, model, conversation, token, instructions: instructions, providerSettings: options)) text.Append(delta);
            Check(text.ToString() == expected, $"{protocol} did not deliver the native text delta.");
        }

        async Task Fails(ChatProtocol protocol, CatalogItem model)
        {
            try { await foreach (var _ in client.StreamChatAsync(protocol, model, conversation, token)) { } }
            catch (ClientFailure) { return; }
            throw new Exception("The Direct request should have failed.");
        }
    }

    private static ProviderProfile Profile(string id, string root, params string[] routes) => new(id, id, null, null, null, null, null)
    { ApiBaseUrl = root, Endpoints = new Dictionary<string, IReadOnlyList<string>> { ["language"] = routes } };
    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    private static HttpResponseMessage Sse(params string[] frames) => new(HttpStatusCode.OK)
    { Content = new StringContent(string.Concat(frames.Select(data => $"data: {data}\n\n")), Encoding.UTF8, "text/event-stream") };
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handle) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => handle(request, cancellationToken);
    }
}

using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Client;
using Streaik.Vercel.Models;

internal static partial class ChatMcpChecks
{
    private const string Endpoint = "https://mcp.example.test/tools";
    private static readonly CatalogItem Model = new("openai/gpt-5", "Fixture", null, ["openai"], "language");

    private static async Task CheckOpenAiHostedSearchAsync(CancellationToken token)
    {
        var settings = new Dictionary<string, JsonObject> { ["openai"] = JsonNode.Parse("""
            {"tools":[{"type":"tool_search","execution":"client","parameters":{"type":"object","properties":{"goal":{"type":"string"}}}}]}
            """)!.AsObject() };
        foreach (var protocol in new[] { ChatProtocol.ApiChat, ChatProtocol.Responses })
        {
            Check(!OpenAIChatOptions.HasClientToolSearch(ChatProviderSettings.Prepare(ChatTarget.Gateway, protocol, Model.Id, settings)) &&
                !OpenAIChatOptions.HasClientToolSearch(ChatProviderSettings.Prepare(ChatTarget.Direct, protocol, Model.Id, settings, hostedToolSearch: true)),
                "the provider's client search is not sent without a gateway executor");
            using var noDirectMcp = new HttpClient(new Handler((_, _) => throw new InvalidOperationException("MCP belongs to the gateway")));
            var server = new McpServer(Guid.NewGuid(), "Fixture", new(Endpoint, []), null, [], []);
            var turn = new ChatMcpTurn(ChatTarget.Gateway, protocol, new() { Execution = McpExecution.Hosted, ToolSearch = new(true, true),
                Servers = new() { [Endpoint] = new(Approval: "never", DeferLoading: true) } },
                [new(server, null, new McpChatConnection(noDirectMcp, server),
                    _ => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>()))]);
            var chat = Chat(ChatTarget.Gateway);
            var reply = new ReplyAccumulator(Model, ChatTarget.Gateway, DateTimeOffset.UtcNow);
            var call = JsonSerializer.Deserialize<JsonElement>("""{"type":"tool_search_call","id":"tsc_1","call_id":"call_search","status":"completed","execution":"client","arguments":{"goal":"preview"}}""");
            var result = JsonSerializer.Deserialize<JsonElement>("""{"type":"tool_search_output","call_id":"call_search","status":"completed","execution":"client","tools":[{"type":"function","name":"preview","defer_loading":true,"parameters":{"type":"object"}}]}""");
            var thinking = JsonSerializer.Deserialize<JsonElement>("""{"type":"reasoning","id":"rs_1","summary":[],"encrypted_content":"fixture"}""");
            var marker = JsonSerializer.Deserialize<JsonElement>("""{"type":"mcp_call","id":"mcp_streaik_fixture","server_label":"fixture","name":"preview","arguments":"{}","output":"Poland","status":"completed"}""");
            var answer = JsonSerializer.Deserialize<JsonElement>("""{"type":"message","id":"msg_1","role":"assistant","status":"completed","content":[{"type":"output_text","text":"Poland","annotations":[]}]}""");
            var requests = 0;
            using var gateway = new HttpClient(new Handler(async (request, ct) =>
            {
                var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
                var nativeTools = protocol == ChatProtocol.ApiChat ? body["providerMetadata"]!["openai"]!["tools"]!.AsArray() : body["tools"]!.AsArray();
                Check(nativeTools.Any(tool => (string?)tool?["type"] == "tool_search" && (string?)tool?["execution"] == "client") &&
                    body["tools"]!.AsArray().Any(tool => (string?)tool?["name"] == "tool_search"), "both search declarations reach the gateway");
                if (++requests == 1)
                {
                    if (protocol == ChatProtocol.Responses) return Frames(
                        new { type = "response.output_text.delta", item_id = "msg_1", content_index = 0, output_index = 4, delta = "Poland" },
                        new { type = "response.completed", response = new { id = "resp_1", status = "completed", output = new[] { thinking, call, result, marker, answer },
                            metadata = new { streaik_mcp_history = new { mcp_streaik_fixture = "receipt" } } } });
                    return Frames(new { type = "tool-input-available", toolCallId = "call_search", toolName = "tool_search", providerExecuted = true, dynamic = true,
                        input = new { arguments = new { goal = "preview" }, call_id = "call_search" },
                        providerMetadata = new { openai = new { nativeItem = call, responsesHosted = true, model = Model.Id } } },
                        new { type = "tool-output-available", toolCallId = "call_search", providerExecuted = true, dynamic = true,
                            output = new { tools = result.GetProperty("tools") },
                            providerMetadata = new { openai = new { nativeItem = result, responsesReplay = new { model = Model.Id, items = new[] { thinking, call, result } } } } },
                        new { type = "finish", finishReason = "stop" });
                }
                if (protocol == ChatProtocol.ApiChat)
                {
                    var search = body["messages"]!.AsArray().Single(item => (string?)item?["role"] == "assistant")!["parts"]!.AsArray()
                        .Single(part => (string?)part?["toolCallId"] == "call_search")!;
                    Check((bool?)search["providerExecuted"] == true && (string?)search["resultProviderMetadata"]?["openai"]?["responsesReplay"]?["items"]?[2]?["call_id"] == "call_search",
                        "API Chat carries native search metadata, not a local result");
                    return Frames(new { type = "finish", finishReason = "stop" });
                }
                var replay = body["input"]!.AsArray();
                Check(replay.Select(item => (string?)item?["type"]).Skip(1).Take(5).SequenceEqual(new[] { "reasoning", "tool_search_call", "tool_search_output", "mcp_call", "message" }) &&
                    JsonNode.DeepEquals(replay[2], JsonNode.Parse(call.GetRawText())) && JsonNode.DeepEquals(replay[3], JsonNode.Parse(result.GetRawText())) &&
                    (string?)body["streaik_mcp_history"]?["mcp_streaik_fixture"] == "receipt" && (bool?)body["store"] == false,
                    "Responses replays ordered reasoning, search and signed MCP history statelessly");
                return Frames(new { type = "response.completed", response = new { status = "completed", output = Array.Empty<object>() } });
            }));
            var api = new StreaikApi(gateway, new Uri("https://gateway.example.test"), (_, _, _) => ValueTask.CompletedTask);
            await foreach (var _ in api.StreamChatAsync(protocol, Model, chat, token, reply: reply, modelContext: turn, providerSettings: settings)) { }
            var saved = reply.Snapshot(true);
            var search = LocalToolWire.Invocations(saved.Parts).Single(part => part.ToolCallId == "call_search");
            Check(search.ProviderExecuted == true && search.State == "output-available", "a completed hosted search is never handed to local execution");
            chat.Messages.Add(saved);
            chat.Messages.Add(PortableConversations.TextMessage(Role.user, "Continue the lookup"));
            await foreach (var _ in api.StreamChatAsync(protocol, Model, chat, token, modelContext: turn, providerSettings: settings)) { }
            Check(requests == 2, "no extra request for a completed hosted search");
        }

        static HttpResponseMessage Frames(params object[] frames) => new(HttpStatusCode.OK) { Content = new StringContent(
            string.Concat(frames.Select(frame => $"data: {JsonSerializer.Serialize(frame)}\n\n")), Encoding.UTF8, "text/event-stream") };
    }

    private static async Task CheckClientFormsAsync(CancellationToken token)
    {
        foreach (var resource in new[] { false, true })
        foreach (var (global, serverOverride, cancel) in new (bool, bool?, bool)[]
        {
            (false, null, false), (true, null, false), (true, false, false), (false, true, false), (true, null, true)
        })
        {
            var enabled = serverOverride ?? global;
            var prompts = 0;
            var calls = 0;
            var server = new McpServer(Guid.NewGuid(), "Forms", new(Endpoint, []), null, [], []);
            using var run = CancellationTokenSource.CreateLinkedTokenSource(token);
            using var http = new HttpClient(new Handler(async (request, ct) =>
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var json = body.RootElement;
                var parameters = json.GetProperty("params");
                var method = json.GetProperty("method").GetString();
                var result = method == "server/discover"
                    ? """{"capabilities":{"tools":{},"resources":{}},"_meta":{"io.modelcontextprotocol/serverInfo":{"name":"forms","version":"1"}}}"""
                    : Call();
                return Json($$"""{"jsonrpc":"2.0","id":{{json.GetProperty("id").GetInt32()}},"result":{{result}}}""");

                string Call()
                {
                    var capabilities = parameters.GetProperty("_meta").GetProperty("io.modelcontextprotocol/clientCapabilities");
                    Check(capabilities.TryGetProperty("elicitation", out var forms) == enabled &&
                        (!enabled || forms.TryGetProperty("form", out _)), "only enabled Client calls advertise forms");
                    Check(resource ? method == "resources/read" && parameters.GetProperty("uri").ValueEquals("fixture://report")
                            && parameters.GetProperty("_meta").GetProperty("limit").GetInt32() == 7
                        : method == "tools/call" && parameters.GetProperty("name").ValueEquals("report")
                            && parameters.GetProperty("arguments").GetProperty("id").GetInt32() == 7,
                        "continuation keeps the same MCP operation");
                    if (++calls == 1) return """
                        {"resultType":"input_required","requestState":"opaque","inputRequests":{"question":{"method":"elicitation/create",
                          "params":{"mode":"form","message":"Provide report details","requestedSchema":{"type":"object","properties":{"format":{"type":"string"}}}}}}}
                        """;
                    Check(parameters.GetProperty("requestState").GetString() == "opaque" &&
                        parameters.GetProperty("inputResponses").GetProperty("question").GetProperty("content").GetProperty("format").ValueEquals("text"),
                        "form reply returns only to the same MCP server with its opaque state");
                    return resource ? """{"resultType":"complete","contents":[{"uri":"fixture://report","text":"Report"}],"_meta":{"nextCursor":"p2"}}"""
                        : """{"resultType":"complete","content":[{"type":"text","text":"Report"}]}""";
                }
            }));
            var connection = new McpChatConnection(http, server);
            var discovery = new McpChatDiscovery(resource ? [] : [new("report", null, null,
                JsonSerializer.SerializeToElement(new { type = "object" }), JsonSerializer.SerializeToElement(new { readOnlyHint = true }))],
                [], [], resource, true);
            var options = new ChatMcpSettings { FormElicitation = global, Servers = new() { [Endpoint] = new(Elicitation: serverOverride) }, ResourceRead = new(true) };
            var projected = new ChatMcpTurn(ChatTarget.Gateway, ChatProtocol.ApiChat, options,
                [new(server, discovery, connection, _ => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>()))], elicit: Prompt);
            var tool = projected.Tools.Single();
            var context = new LocalToolContext([Model], new LocalState(Path.GetTempPath()), "fixture", "voice-chat");
            var input = resource ? JsonSerializer.SerializeToElement(new { serverId = server.Id.ToString("D"), uri = "fixture://report", limit = 7 })
                : JsonSerializer.SerializeToElement(new { id = 7 });
            try
            {
                var result = (JsonElement)await tool.Run(input, context, run.Token);
                Check(enabled && !cancel && result.GetProperty(resource ? "contents" : "content")[0].GetProperty("text").ValueEquals("Report") &&
                    !result.TryGetProperty("requestState", out _) && (!resource || result.GetProperty("nextCursor").ValueEquals("p2")),
                    "returns the completed MCP result, not private continuation data");
            }
            catch (ClientFailure) when (!enabled) { }
            catch (OperationCanceledException) when (cancel && run.IsCancellationRequested) { }
            Check(calls == (enabled && !cancel ? 2 : 1) && prompts == (enabled ? 1 : 0), "forms are prompted and resumed only when enabled and not cancelled");

            Task<ProviderInputAnswer> Prompt(ProviderInputForm form, CancellationToken _)
            {
                prompts++;
                Check(form.Message == "Provide report details", "MCP form is parsed by the existing form UI contract");
                if (cancel) run.Cancel();
                return Task.FromResult(new ProviderInputAnswer("accept", new Dictionary<string, JsonElement> { ["format"] = JsonSerializer.SerializeToElement("text") }));
            }
        }
    }

    private static async Task CheckComposerItemsAsync(CancellationToken token)
    {
        const string template = "fixture://projects/{region}/{slug}";
        foreach (var legacy in new[] { false, true })
        {
            const string capabilities = """{"resources":{},"prompts":{},"completions":{}}""";
            const string info = """{"name":"picker","version":"1"}""";
            var server = new McpServer(Guid.NewGuid(), "Picker", new(Endpoint, []), null, [], []);
            using var http = new HttpClient(new Handler(async (request, ct) =>
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var json = body.RootElement;
                var method = json.GetProperty("method").GetString();
                if (legacy && method == "server/discover") return new(HttpStatusCode.BadRequest);
                if (method == "notifications/initialized") return new(HttpStatusCode.Accepted);
                var parameters = PortableConversations.Value(json, "params");
                var result = method switch
                {
                    "server/discover" => $$$"""{"capabilities":{{{capabilities}}},"_meta":{"io.modelcontextprotocol/serverInfo":{{{info}}}}}""",
                    "initialize" => $$$"""{"protocolVersion":"2025-11-25","capabilities":{{{capabilities}}},"serverInfo":{{{info}}}}""",
                    "prompts/list" => """{"prompts":[{"name":"report","title":"Report","arguments":[{"name":"region","required":true},{"name":"slug"}]}]}""",
                    "resources/list" => """{"resources":[{"name":"Assistant only","uri":"fixture://hidden","annotations":{"audience":["assistant"]}}]}""",
                    "resources/templates/list" => $$"""{"resourceTemplates":[{"name":"Project","uriTemplate":"{{template}}"}]}""",
                    "completion/complete" => Complete(parameters),
                    "prompts/get" => parameters.GetProperty("arguments").GetProperty("slug").ValueEquals("own style")
                        ? """{"messages":[{"role":"assistant","content":{"type":"text","text":"Prompt text"}},{"role":"user","content":{"type":"resource","resource":{"text":"Embedded text"}}}]}"""
                        : throw new InvalidOperationException("Free-text argument was not forwarded."),
                    "resources/read" => parameters.GetProperty("uri").ValueEquals("fixture://projects/Europe/road%20map")
                        ? """{"contents":[{"uri":"fixture://result","text":"Resource text"},{"uri":"fixture://preview","mimeType":"image/png","blob":"aW1hZ2U="}]}"""
                        : throw new InvalidOperationException("Template was not expanded."),
                    _ => throw new InvalidOperationException(method)
                };
                return Json($$"""{"jsonrpc":"2.0","id":{{json.GetProperty("id").GetInt32()}},"result":{{result}}}""");
            }));
            var connection = new McpChatConnection(http, server);
            var discovery = await connection.DiscoverAsync(token, includeResources: false, includeManualResources: true);
            var entry = new ChatMcpServer(server, discovery, connection, _ => Task.FromResult<IReadOnlyDictionary<string, string>>(McpCatalog.ResolveHeaders(server)));
            var prompt = McpComposerItems.For(entry, prompts: true).Single();
            var resource = McpComposerItems.For(entry, prompts: false).Single();
            Check(discovery.HasCompletions && discovery.Resources.Length == 0 && discovery.Templates.Length == 0 && discovery.ResourcesDeferred &&
                prompt.Arguments[0].Required && resource.Arguments.Select(arg => arg.Name).SequenceEqual(new[] { "region", "slug" }),
                "the manual catalog keeps user-visible templates separate from model resource discovery");
            var siblings = new Dictionary<string, string> { ["region"] = "Europe" };
            foreach (var item in new[] { prompt, resource })
                Check((await connection.CompleteAsync(item.Prompt, item.Reference, "slug", "road", siblings, token)).SequenceEqual(new[] { "road map" }),
                    "prompt and template completion use the native reference and sibling arguments");
            Check(await connection.GetPromptAsync(prompt.Reference, new Dictionary<string, string>(siblings) { ["slug"] = "own style" }, token) ==
                "Prompt text\n\nEmbedded text", "prompt returns plain text for a user turn");
            var uri = resource.Uri(new Dictionary<string, string>(siblings) { ["slug"] = "road map" });
            var attachment = McpComposerItems.Attachment(resource, uri, await connection.ReadAsync(uri, null, null, token));
            var parts = await ChatAttachments.PrepareAsync("Draft", [attachment], false, token, uploadsEnabled: false);
            Check(parts is [TextUIPart { Text: "Draft" }, TextUIPart text, FileUIPart { MediaType: "image/png" }] &&
                text.Text.Contains("Resource text", StringComparison.Ordinal), "manual MCP resource text and images are regular draft context, not file uploads");
        }

        static string Complete(JsonElement parameters)
        {
            var reference = parameters.GetProperty("ref");
            Check(reference.GetProperty("type").GetString() switch
            {
                "ref/prompt" => reference.GetProperty("name").ValueEquals("report"),
                "ref/resource" => reference.GetProperty("uri").ValueEquals(template),
                _ => false
            }, "completion references a prompt or unexpanded template");
            Check(parameters.GetProperty("argument").GetProperty("name").ValueEquals("slug") &&
                parameters.GetProperty("argument").GetProperty("value").ValueEquals("road") &&
                parameters.GetProperty("context").GetProperty("arguments").GetProperty("region").ValueEquals("Europe"), "completion context matches sibling fields");
            return """{"completion":{"values":["road map","road map","", "line\nbreak"]}}""";
        }
    }

    internal static async Task RunAsync(CancellationToken token)
    {
        CheckLegacyPreferences();
        await CheckOpenAiHostedSearchAsync(token);
        await CheckComposerItemsAsync(token);
        await CheckClientFormsAsync(token);
        await CheckClientTimeoutAsync(token);
        await CheckLegacyAgentImport(token);
        var server = new McpServer(Guid.NewGuid(), "Fixture", new(Endpoint, []), null, [], [new("X-Fixture", "private-fixture")], false);
        int calls = 0, reads = 0, legacyClosed = 0, lists = 0;
        using var http = new HttpClient(new Handler(async (request, ct) =>
        {
            Check(request.RequestUri?.AbsoluteUri == Endpoint, "calls stay on the installed endpoint");
            Check(request.Headers.GetValues("X-Fixture").Single() == "private-fixture", "credentials reach MCP only");
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var json = body.RootElement;
            var method = json.GetProperty("method").GetString();
            if (method is "resources/list" or "resources/templates/list") lists++;
            var parameters = PortableConversations.Value(json, "params");
            Check(request.Headers.GetValues("Mcp-Method").Single() == method, "stateless method header");
            var result = method switch
            {
                "server/discover" => """{"capabilities":{"tools":{},"resources":{}},"instructions":"Read the fixture guide first.","_meta":{"io.modelcontextprotocol/serverInfo":{"name":"fixture","version":"1","description":"Inventory fixture"}}}""",
                "tools/list" => """{"tools":[{"name":"preview","description":"Preview a report","annotations":{"readOnlyHint":true},"inputSchema":{"type":"object"}},{"name":"change","annotations":{"destructiveHint":true},"inputSchema":{"type":"object"}}]}""",
                "resources/list" => """{"resources":[{"uri":"fixture://report","name":"Monthly report"},{"uri":"fixture://hidden","name":"User only","annotations":{"audience":["user"]}}]}""",
                "resources/templates/list" => """{"resourceTemplates":[{"uriTemplate":"fixture://reports/{id}","name":"Report template"}]}""",
                "tools/call" => Call(),
                "resources/read" => Read(),
                _ => throw new InvalidOperationException(method)
            };
            var envelope = $$"""{"jsonrpc":"2.0","id":{{json.GetProperty("id").GetInt32()}},"result":{{result}}}""";
            return method == "tools/list" ? Sse(envelope) : Json(envelope);

            string Call()
            {
                calls++;
                Check(request.Headers.GetValues("Mcp-Name").Single() == "preview" && parameters.GetProperty("name").GetString() == "preview", "call resolves the real tool name");
                return """{"content":[{"type":"text","text":"Fixture result"}],"_meta":{"private":"not forwarded","gateway":{"cost":0.0625}}}""";
            }
            string Read()
            {
                reads++;
                Check(parameters.GetProperty("uri").GetString() == "fixture://report" && parameters.GetProperty("_meta").GetProperty("limit").GetInt32() == 7,
                    "read uses opaque URI and paging arguments");
                return """{"contents":[{"uri":"fixture://report","text":"Report body"}],"_meta":{"nextCursor":"p2"}}""";
            }
        }));
        var connection = new McpChatConnection(http, server);
        var discovery = await connection.DiscoverAsync(token);
        Check(discovery.Tools.Length == 2 && discovery.Resources.Length == 2 && discovery.Templates.Length == 1 && calls == 0 && reads == 0,
            "discovery loads capabilities without invoking tools or reading resources");
        var selected = new ChatMcpServer(server, discovery, connection, _ => Task.FromResult<IReadOnlyDictionary<string, string>>(McpCatalog.ResolveHeaders(server)));
        var settings = new ChatMcpSettings { Servers = new() { [Endpoint] = new(ReadOnly: true) }, ResourceRead = new(true) };
        var previewToolId = ChatMcpTurn.ToolName(server, "preview");
        var other = server with { Id = Guid.NewGuid(), Title = "Other", Remote = new("https://other.example.test/tools", []) };
        var isolated = new ChatMcpTurn(ChatTarget.Gateway, ChatProtocol.ApiChat, settings, [selected, selected with { Server = other }]);
        Check(isolated.Tools.Any(tool => tool.Name == "preview_Other")
            && isolated.Tools.All(tool => tool.SettingsKey != ChatMcpTurn.ToolName(server, "change"))
            && isolated.Tools.Any(tool => tool.Name == "change" && tool.SettingsKey == ChatMcpTurn.ToolName(other, "change")),
            "read-only affects only the selected server and colliding tools retain their settings keys");
        var third = server with { Id = Guid.NewGuid(), Remote = new("https://provider.example.test/tools", []) };
        var mixedOptions = settings with { FormElicitation = true, Servers = new(settings.Servers)
        {
            [other.Remote.Endpoint] = new(Execution: McpExecution.Hosted),
            [third.Remote.Endpoint] = new(Execution: McpExecution.Provider, Elicitation: false)
        } };
        ChatMcpServer[] attached = [selected, selected with { Server = other, Discovery = null }, selected with { Server = third }];
        var mixed = new ChatMcpTurn(ChatTarget.Gateway, ChatProtocol.ApiChat, mixedOptions, attached);
        Check(mixed.Tools.Any(tool => tool.Name == "preview" && tool.SettingsKey == previewToolId) &&
            mixed.Tools.All(tool => tool.SettingsKey != ChatMcpTurn.ToolName(third, "preview")) &&
            mixed.Tools.Any(tool => tool.Name == ChatMcpTurn.ClientReadName) &&
            mixed.HostedPreview.Count(tool => tool.GetProperty("type").GetString() == "mcp") == 2, "one turn advertises local tools and both remote execution modes");
        var clientResource = JsonSerializer.SerializeToElement(new { serverId = server.Id.ToString("D"), uri = "fixture://report" });
        var hostedReads = new ChatMcpTurn(ChatTarget.Gateway, ChatProtocol.ApiChat, mixedOptions with { ResourceRead = new(true, "server") }, attached);
        Check(mixed.ResourceReplayScope?.Invoke(ChatMcpTurn.ReadName, clientResource) == true &&
            hostedReads.ResourceReplayScope?.Invoke(ChatMcpTurn.ReadName, clientResource) == false &&
            hostedReads.ResourceReplayScope?.Invoke(ChatMcpTurn.ClientReadName, clientResource) == true,
            "historical client names replay only when they cannot conflict with hosted resource reads");
        var remote = mixed.HostedPreview.Select(tool => tool.GetProperty("options")).ToArray();
        Check(remote.Any(tool => tool.TryGetProperty("capabilities", out _) && !tool.TryGetProperty("execution", out _)) &&
            remote.Any(tool => tool.TryGetProperty("execution", out var mode) && mode.GetString() == "server" && !tool.TryGetProperty("capabilities", out _)),
            "Hosted forms inherit the default, but Provider capability negotiation remains native");
        var roundTrip = JsonSerializer.Deserialize<ChatMcpSettings>(JsonSerializer.Serialize(mixedOptions))!.Normalized();
        Check(roundTrip.Servers[third.Remote.Endpoint].Elicitation == false && roundTrip.ForRoute(ChatTarget.Gateway, ChatProtocol.Messages, third) == McpExecution.Client &&
            roundTrip.ForRoute(ChatTarget.Gateway, ChatProtocol.Responses, third) == McpExecution.Provider,
            "preference round trip preserves explicit Off and route fallback does not overwrite Provider");
        CheckSearchAvailability(selected, settings, previewToolId);
        var context = RequestContext.Capture("Fixture", "en", false, null, TimeZoneInfo.Utc);
        var conversation = Chat(ChatTarget.Gateway);
        var state = new LocalState(Path.GetTempPath());
        var local = new LocalToolContext([Model], state, "fixture", conversation.Id);
        Check(!new ChatMcpTurn(ChatTarget.Gateway, ChatProtocol.ApiChat, settings, []).HasTools, "the clock is opt-in");
        var clock = new ChatMcpTurn(ChatTarget.Direct, ChatProtocol.Responses, settings with { DateTime = new(true) }, []);
        var clockTool = clock.Tools.Single();
        var clockResult = await LocalPlugins.ExecuteAsync(clockTool, JsonSerializer.SerializeToElement(new { }), local, token);
        var times = clockResult.Output!.Value.GetProperty("structuredContent");
        var utc = times.GetProperty("utcNow").GetDateTimeOffset();
        var localTime = times.GetProperty("localNow").GetDateTimeOffset();
        Check(clockTool.Name == "get_current_date_time" && clockResult.Error is null && utc == localTime && utc.Offset == TimeSpan.Zero &&
            localTime.Offset == TimeZoneInfo.Local.GetUtcOffset(utc), "the client tool returns the same instant in UTC and device-local time");
        var hostedClock = new ChatMcpTurn(ChatTarget.Gateway, ChatProtocol.ApiChat, settings with { DateTime = new(true, true) }, []);
        Check(hostedClock.HasHosted && hostedClock.Tools.Count == 0 && hostedClock.SearchProviders.Count == 0 &&
            hostedClock.HostedPreview.Single().GetProperty("type").ValueEquals("date_time"), "Hosted date time needs neither an MCP server nor a search model");
        var client = new ChatMcpTurn(ChatTarget.Gateway, ChatProtocol.ApiChat, settings, [selected]);
        var block = client.Apply(context)!.McpContext.Single();
        var resource = block.ToText();
        Check(client.Tools.Count == 2 && client.Tools.Any(tool => tool.DisplayName == "preview") && !client.Tools.Any(tool => tool.DisplayName == "change"), "policy filters exposed tools");
        Check(block.Instructions == "Read the fixture guide first." && block.ModelContextProtocolServer.Description == "Inventory fixture" &&
            resource.Contains("fixture://report") && !resource.Contains("fixture://hidden") && !resource.Contains("Report body"),
            "system context contains assistant-visible metadata only");
        var resourceRead = client.Tools.Single(tool => tool.Name == "read_resource");
        var input = JsonSerializer.SerializeToElement(new { serverId = server.Id.ToString("D"), uri = "fixture://report", limit = 7 });
        var noCatalog = await connection.DiscoverAsync(token, includeResources: false);
        Check(noCatalog.ResourcesDeferred && lists == 2 && noCatalog.Tools.Length == 2, "resource discovery can be disabled independently of tools");
        foreach (var policy in new ResourceReadSettings[] { new(), new(true, "server") })
        {
            var suppressed = new ChatMcpTurn(ChatTarget.Gateway, ChatProtocol.ApiChat, settings with { ResourceRead = policy, ResourceSearch = new(true) },
                [selected with { Discovery = noCatalog }]);
            Check(suppressed.Tools.Single() is { Name: "preview", SettingsKey: var key } && key == previewToolId &&
                suppressed.McpContext.Single() is { Resources: null, ResourceTemplates: null, Instructions: not null } && suppressed.ResourceInstructions is null,
                "the resource policy leaves ordinary tools but removes catalog, reads and search");
            Check(suppressed.ResourceReplayScope?.Invoke("read_resource", input) == true &&
                suppressed.ResourceReplayScope.Invoke("read_resource", JsonSerializer.SerializeToElement(new { serverId = "other" })) == false,
                "completed reads may replay only for a connected resource server");
        }
        var (output, error) = await LocalPlugins.ExecuteAsync(resourceRead, input, local, token);
        Check(output?.GetProperty("nextCursor").GetString() == "p2" && error is null && reads == 1, "read result preserves pagination");
        var hidden = JsonSerializer.SerializeToElement(new { serverId = server.Id.ToString("D"), uri = "fixture://hidden" });
        Check((await LocalPlugins.ExecuteAsync(resourceRead, hidden, local, token)).Error is not null && reads == 1, "never read user-only resources via chat");
        var searched = new ChatMcpTurn(ChatTarget.Direct, ChatProtocol.Responses, settings with
        { ResourceSearch = new(true), ToolSearch = new(true), Tools = new() { [previewToolId] = new(Search: true) } }, [selected]);
        Check(searched.McpContext.Single() is { Resources: null, ResourceTemplates: null, Instructions: not null } && searched.ResourceInstructions?.Contains("client_resource_search") == true &&
            searched.ResourceInstructions?.Contains("fixture://report") == false, "deferred mode sends instructions instead of the resource catalog");
        var searchTool = searched.Tools.Single(tool => tool.Name == "client_resource_search");
        var matches = await LocalPlugins.ExecuteAsync(searchTool, JsonSerializer.SerializeToElement(new { serverId = server.Id.ToString("D"), query = "monthly" }), local, token);
        Check(matches.Output?.GetRawText().Contains("Monthly report") == true && matches.Output?.GetRawText().Contains("User only") == false, "resource search returns matching visible records");
        var toolMatches = await LocalPlugins.ExecuteAsync(searched.Tools.Single(tool => tool.Name == "client_tool_search"),
            JsonSerializer.SerializeToElement(new { goal = "preview report" }), local, token);
        Check(toolMatches.Output?.GetProperty("structuredContent").GetProperty("selectedTools").GetArrayLength() == 1, "tool search only returns matching allowed definitions");

        foreach (var protocol in Enum.GetValues<ChatProtocol>())
        {
            using var notBrowserAccessible = new HttpClient(new Handler((_, _) => throw new InvalidOperationException("Hosted must not open a local MCP session")));
            var descriptor = selected with { Discovery = null, Connection = new McpChatConnection(notBrowserAccessible, server) };
            var hosted = new ChatMcpTurn(ChatTarget.Gateway, protocol, new() { Execution = McpExecution.Hosted,
                ToolSearch = new(true, true, "anthropic/search"), ResourceSearch = new(true, true), ResourceRead = new(true, "server"),
                Servers = new() { [Endpoint] = new(["preview"], true, "always", ["direct"], DeferLoading: true) } }, [descriptor]);
            Check(hosted.Tools.Count == 0 && hosted.McpContext.Count == 0 && hosted.HostedPreview.Length == 3 &&
                hosted.SearchProviders.SequenceEqual(["anthropic"]) && !JsonSerializer.Serialize(hosted.HostedPreview).Contains("private-fixture"), "Hosted preview is safe and separate from Client definitions");
            var wire = (JsonObject)await hosted.AddHostedAsync(new JsonObject(), protocol, conversation.Id, token);
            var declarations = wire["tools"]!.AsArray();
            Check(Options(declarations[0]!, "resource_read").AsObject().ContainsKey("execution") == false,
                "Hosted Read resources opts in without requesting provider execution");
            var options = Options(declarations[1]!, "mcp");
            JsonNode Options(JsonNode declaration, string name) => protocol switch
            {
                ChatProtocol.ApiChat => declaration["inputSchema"]![name]!, ChatProtocol.Messages => declaration["input_schema"]![name]!,
                ChatProtocol.ChatCompletions => declaration["function"]!["parameters"]![name]!, _ => declaration
            };
            Check(options["server_url"]!.GetValue<string>() == Endpoint &&
                options["headers"]!["X-Fixture"]!.GetValue<string>() == "private-fixture" && options["execution"] is null &&
                options["allowed_tools"]!["tool_names"]![0]!.GetValue<string>() == "preview" && options["defer_loading"]!.GetValue<bool>(), "route-specific Hosted wire contract");
        }

        var provider = new ChatMcpTurn(ChatTarget.Gateway, ChatProtocol.Responses, new() { Execution = McpExecution.Provider,
            ResourceSearch = new(true, true) }, [selected with { Discovery = null }]);
        Check(provider.HostedPreview.Length == 1 && provider.HostedPreview[0].GetProperty("options").GetProperty("execution").GetString() == "server",
            "Provider mode accepts a descriptor-only selection and excludes Hosted search");
        Check(!new ChatMcpTurn(ChatTarget.Gateway, ChatProtocol.Messages, new() { Execution = McpExecution.Provider }, [selected with { Discovery = null }]).HasTools,
            "Provider descriptors are not sent on Messages");

        await CheckContinuation(ChatTarget.Gateway);
        await CheckContinuation(ChatTarget.Direct);
        Check(calls == 2, "one actual call per completed client tool round");
        await CheckLateResultMetadata();
        await CheckHostedActivity();
        await CheckDeniedMutation();
        foreach (var target in new[] { ChatTarget.Gateway, ChatTarget.Direct })
        {
            await CheckContinuation(target, _ => new() { MaxToolCalls = 1 });
            await CheckContinuation(target, name => new() { StopTools = [name] });
        }
        var unavailable = new ChatToolPolicy { StopTools = ["not-enabled"] };
        Check(unavailable.EffectiveChoice(ChatToolChoice.Required, ["enabled"]) == ChatToolChoice.Automatic,
            "an unavailable stop tool does not enable Required");
        foreach (var protocol in Enum.GetValues<ChatProtocol>())
        {
            var key = protocol == ChatProtocol.ApiChat ? "toolChoice" : "tool_choice";
            var empty = new JsonObject { ["tools"] = new JsonArray() };
            ChatWire.WithRequiredToolChoice(empty, protocol);
            Check(!empty.ContainsKey(key), "Required is omitted when the request has no tools");
            var request = new JsonObject { ["tools"] = new JsonArray(new JsonObject { ["name"] = "enabled" }) };
            ChatWire.WithRequiredToolChoice(request, protocol);
            Check(protocol == ChatProtocol.Messages ? (string?)request[key]?["type"] == "any" : (string?)request[key] == "required",
                $"Required uses the native tool choice for {protocol}");
        }

        using var legacy = new HttpClient(new Handler(async (request, ct) =>
        {
            if (request.Method == HttpMethod.Delete) { legacyClosed++; return new(HttpStatusCode.NoContent); }
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var json = document.RootElement;
            var method = json.GetProperty("method").GetString();
            if (method == "server/discover") return new(HttpStatusCode.BadRequest);
            if (method == "notifications/initialized")
            {
                Check(!json.TryGetProperty("id", out _) && request.Headers.GetValues("Mcp-Session-Id").Single() == "session", "legacy initialized notification carries the session");
                return new(HttpStatusCode.Accepted);
            }
            var result = method == "initialize" ? """{"protocolVersion":"2025-11-25","capabilities":{"tools":{}},"serverInfo":{"name":"fixture"}}""" : """{"tools":[]}""";
            var response = Json($$"""{"jsonrpc":"2.0","id":{{json.GetProperty("id").GetInt32()}},"result":{{result}}}""");
            if (method == "initialize") response.Headers.Add("Mcp-Session-Id", "session");
            else Check(request.Headers.GetValues("Mcp-Session-Id").Single() == "session", "legacy discovery uses the negotiated session");
            return response;
        }));
        var legacyDiscovery = await new McpChatConnection(legacy, server).DiscoverAsync(token);
        Check(legacyDiscovery.Context?.ModelContextProtocolServer.Name == "fixture", "legacy discovery captures server identity");
        Check(legacyClosed == 1, "legacy session cleaned up");

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var blocked = new HttpClient(new Handler(async (_, ct) =>
        {
            cancellation.Cancel();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("Cancelled discovery returned a result.");
        }));
        try { await new McpChatConnection(blocked, server).DiscoverAsync(cancellation.Token); throw new InvalidOperationException("Expected cancellation."); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }

        async Task CheckLateResultMetadata()
        {
            var chat = Chat(ChatTarget.Direct);
            var config = new ChatMcpTurn(ChatTarget.Direct, ChatProtocol.Responses, settings, [selected]);
            await using var run = new ClientAsyncToolRun(ChatProtocol.Responses, Model.Id, config, chat, token);
            var reply = new ReplyAccumulator(Model, ChatTarget.Direct, DateTimeOffset.UtcNow);
            var callId = "late-fixture";
            reply.Apply(JsonSerializer.SerializeToElement(new { type = "tool-input-available", toolCallId = callId, toolName = "preview", input = new { } }));
            var call = LocalToolWire.Invocations(reply.Snapshot(false).Parts).Single();
            JsonElement? output = JsonSerializer.SerializeToElement(new { content = new[] { new { type = "text", text = "Finished" } },
                _meta = new { gateway = new { cost = 0.0625 }, client = "test" } });
            run.Launch(call, "task-fixture", _ => ValueTask.FromResult((output, (string?)null)), reply);
            var original = reply.Snapshot(true);
            chat.Messages.Add(original);
            reply.Reset();
            await run.CollectAsync(null, true, run.EarlierIds(), reply);
            var page = ChatTranscript.Group(original, true, false).OfType<ReplyActivity>().Single().Pages.Single();
            Check(page.Cost == 0.0625 && page.Output.GetProperty("_meta").GetProperty("client").ValueEquals("test"),
                "a late result preserves its metadata on the original tool card");
            run.Save(JsonSerializer.SerializeToElement(Array.Empty<object>()), reply);
            var wire = ClientAsyncToolRun.Replay(reply.Snapshot(true), ChatProtocol.Responses, Model.Id)!.Single();
            Check(wire.GetRawText().Contains("Finished") && !wire.GetRawText().Contains("_meta"), "native async replay contains only the model-facing result");
        }

        async Task CheckHostedActivity()
        {
            var chat = Chat(ChatTarget.Gateway);
            var hosted = new ChatMcpTurn(ChatTarget.Gateway, ChatProtocol.Responses, new() { Execution = McpExecution.Hosted }, [selected]);
            var reply = new ReplyAccumulator(Model, ChatTarget.Gateway, DateTimeOffset.UtcNow);
            using var gateway = new HttpClient(new Handler(async (request, ct) =>
            {
                var payload = await request.Content!.ReadAsStringAsync(ct);
                Check(request.Headers.Contains(Streaik.Tools.HostedToolActivity.ResponsesHeader), "request opts into display-only activity");
                Check(payload.Contains("private-fixture") && !payload.Contains("mcpResourceCatalog"), "Hosted round sends descriptors but not client resource metadata");
                return new(HttpStatusCode.OK) { Content = new StringContent("""
                    data: {"type":"streaik.hosted_tool_activity","activity":{"name":"preview","callId":"hosted_1","input":{}}}

                    data: {"type":"streaik.hosted_tool_activity","activity":{"name":"preview","callId":"hosted_1","input":{},"output":{"text":"Hosted result"}}}

                    data: {"type":"response.completed","response":{"status":"completed","output":[]}}


                    """, Encoding.UTF8, "text/event-stream") };
            }));
            var api = new StreaikApi(gateway, new Uri("https://gateway.example.test"), (_, _, _) => ValueTask.CompletedTask);
            await foreach (var _ in api.StreamChatAsync(ChatProtocol.Responses, Model, chat, token, reply: reply, modelContext: hosted)) { }
            var part = LocalToolWire.Invocations(reply.Snapshot(true).Parts).Single();
            Check(part.ProviderExecuted == true && part.State == "output-available" && calls == 2, "hosted activity is displayed but never executed locally");
        }

        async Task CheckDeniedMutation()
        {
            var chat = Chat(ChatTarget.Gateway);
            var config = new ChatMcpTurn(ChatTarget.Gateway, ChatProtocol.Responses, new(), [selected]);
            var tool = config.Tools.Single(tool => tool.DisplayName == "change");
            int round = 0, approvals = 0;
            using var gateway = new HttpClient(new Handler(async (request, ct) =>
            {
                var payload = await request.Content!.ReadAsStringAsync(ct);
                if (++round == 1) return Sse($$$"""{"type":"response.completed","response":{"output":[{"type":"function_call","id":"mutation_item","call_id":"mutation_call","name":"{{{tool.Name}}}","arguments":"{}"}]}}""");
                Check(payload.Contains("declined") && payload.Contains("function_call_output"), "declined mutation resumes with an error result");
                return Sse("""{"type":"response.completed","response":{"output":[]}}""");
            }));
            var api = new StreaikApi(gateway, new Uri("https://gateway.example.test"), (_, _, _) => ValueTask.CompletedTask);
            await foreach (var _ in api.StreamChatAsync(ChatProtocol.Responses, Model, chat, token,
                modelContext: config, toolContext: local with { ActiveConversation = chat.Id }, approveTool: (review, _) =>
                {
                    Check(review.Name == "change" && review.Server == "Fixture" && review.Input.GetRawText() == "{}", "approval shows remote server and tool");
                    approvals++;
                    return Task.FromResult(false);
                })) { }
            Check(approvals == 1 && round == 2 && calls == 2, "declined mutation is not sent to the MCP server");
        }

        async Task CheckContinuation(ChatTarget target, Func<string, ChatToolPolicy>? configurePolicy = null)
        {
            var chat = Chat(target);
            var config = new ChatMcpTurn(target, ChatProtocol.Responses, settings, [selected]);
            var preview = config.Tools.Single(tool => tool.DisplayName == "preview");
            var name = preview.Name;
            var policy = configurePolicy?.Invoke(ChatMcpTurn.ToolSettingsName(preview));
            var toolChoice = policy is null ? ChatToolChoice.Automatic : ChatToolChoice.Required;
            int round = 0;
            var handler = new Handler(async (request, ct) =>
            {
                var payload = await request.Content!.ReadAsStringAsync(ct);
                Check(payload.Contains(name) && payload.Contains("modelContextProtocolServer") && payload.Contains("Read the fixture guide first.") &&
                    !payload.Contains("private-fixture") && !payload.Contains("fixture://hidden"), "request matches Context and contains no credential or hidden resource");
                using var body = JsonDocument.Parse(payload);
                var noTools = body.RootElement.TryGetProperty("tool_choice", out var choice) && choice.GetString() == "none";
                if (++round == 1)
                {
                    Check(policy is null ? choice.ValueKind == JsonValueKind.Undefined : choice.GetString() == "required",
                        "the first request uses the selected tool choice");
                    var ids = policy is null ? new[] { "preview" } : new[] { "preview", "parallel" };
                    var output = ids.Select(id => new { type = "function_call", id = "item_" + id, call_id = "call_" + id, name, arguments = "{}" });
                    return Sse(JsonSerializer.Serialize(new { type = "response.completed", response = new { status = "completed", output } }));
                }
                Check(payload.Contains("function_call_output") && payload.Contains("Fixture result") && !payload.Contains("not forwarded") &&
                    !payload.Contains("0.0625"), "completed call sends its result but not its MCP metadata to the model");
                Check(noTools == (policy is not null), $"only a turn that reached its policy requests an answer without more tool calls ({target}, limit {policy?.MaxToolCalls}, tool choice: {choice.ValueKind})");
                if (policy is not null)
                {
                    var resultIds = body.RootElement.GetProperty("input").EnumerateArray()
                        .Where(item => item.TryGetProperty("type", out var kind) && kind.GetString() == "function_call_output")
                        .Select(item => item.GetProperty("call_id").GetString()).ToArray();
                    Check(resultIds.SequenceEqual(new[] { "call_preview", "call_parallel" }), "tool policy keeps all outputs from the parallel batch");
                }
                return Sse("""{"type":"response.completed","response":{"status":"completed","output":[]}}""");
            });
            var toolContext = local with { ActiveConversation = chat.Id };
            if (target == ChatTarget.Direct)
            {
                var profile = ProviderDirectory.All.Single(profile => profile.Id == "openai");
                using var direct = new DirectChatClient(_ => "inference-fixture", [profile], handler);
                await foreach (var _ in direct.StreamChatAsync(ChatProtocol.Responses, Model, chat, token, context,
                    toolChoice: toolChoice, modelContext: config, toolContext: toolContext, toolPolicy: policy)) { }
            }
            else
            {
                using var gateway = new HttpClient(handler);
                var api = new StreaikApi(gateway, new Uri("https://gateway.example.test"), (_, _, _) => ValueTask.CompletedTask);
                await foreach (var _ in api.StreamChatAsync(ChatProtocol.Responses, Model, chat, token, context,
                    toolChoice: toolChoice, modelContext: config, toolContext: toolContext, toolPolicy: policy)) { }
            }
            Check(round == 2, "client result continued exactly once");
        }
    }

    private static void CheckLegacyPreferences()
    {
        const string installed = "https://installed.example.test/mcp", later = "https://later.example.test/mcp";
        var directory = Directory.CreateTempSubdirectory("streaik-mcp-policy-");
        try
        {
            var state = new LocalState(directory.FullName);
            Check(state.ReadChatMcpSettings("fixture") is { FormElicitation: true, ToolTimeoutMinutes: 5, ResetTimeoutOnProgress: true },
                "new profiles match the web client defaults");
            state.SaveChatMcpSettings("fixture", new());
            var path = Directory.GetFiles(Path.Combine(directory.FullName, "chat-mcp")).Single();
            File.WriteAllText(path, $$"""
                {"formElicitation": false, "policy": { "readOnly": true, "openWorld": false },
                 "servers": { "{{Endpoint}}": { "allowedTools": ["preview"], "approval": "always", "elicitation": true } } }
                """);
            var settings = state.ReadChatMcpSettings("fixture", () => [installed]);
            Check(settings.Servers[Endpoint].ReadOnly && settings.Servers[Endpoint].AllowedTools?.Single() == "preview"
                && settings.Servers[Endpoint].Approval == "always" && settings.Servers[installed].ReadOnly, "migrate saved read-only and retain explicit server options");
            Check(!File.ReadAllText(path).Contains("\"policy\"") && !state.ReadChatMcpSettings("fixture", () => [later]).Servers.ContainsKey(later),
                "legacy policy is removed on disk and does not affect subsequently installed endpoints");
            Check(settings is { FormElicitation: false, ToolTimeoutMinutes: 5, ResetTimeoutOnProgress: true } &&
                settings.Servers[Endpoint].FormElicitation(settings.FormElicitation) && !new McpServerOptions(Elicitation: false).FormElicitation(true),
                "old profile values and explicit per-server overrides survive the new defaults");
            state.SaveChatMcpSettings("fixture", settings with { ToolTimeoutMinutes = 75, ResetTimeoutOnProgress = false });
            Check(state.ReadChatMcpSettings("fixture") is { FormElicitation: false, ToolTimeoutMinutes: 60, ResetTimeoutOnProgress: false } &&
                (settings with { ToolTimeoutMinutes = 0 }).Normalized().ToolTimeoutMinutes == 1,
                "timeout/reset settings round-trip with the web bounds");
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task CheckLegacyAgentImport(CancellationToken token)
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes("""
            {"name":"Fixture","description":"Inventory tools","instructions":"Find items",
             "mcpClient":{"policy":{"readOnlyHint":true}},
             "mcpServers":{"Inventory":{"url":"https://inventory.example.test/mcp","allowed_tools":["preview"]}}}
            """));
        var (definition, _) = await AppAgentImport.ReadAsync(input, 1024, token);
        var data = AgentFields.Read(definition);
        var filter = data["tools"]?[0]?["allowed_tools"];
        Check(!data.ContainsKey("mcpClient") && !data.ContainsKey("mcpServers")
            && filter?["read_only"]?.GetValue<bool>() == true && filter["tool_names"]?[0]?.GetValue<string>() == "preview",
            "legacy imported agent maps read-only and names onto its MCP descriptor");
    }

    private static void CheckSearchAvailability(ChatMcpServer selected, ChatMcpSettings settings, string previewToolId)
    {
        const ChatTarget target = ChatTarget.Gateway;
        const ChatProtocol protocol = ChatProtocol.ApiChat;
        var discovery = selected.Discovery!;
        var userOnly = selected with { Discovery = discovery with { Resources = [discovery.Resources[1]], Templates = [] } };
        var assistantTemplate = JsonSerializer.SerializeToElement(new
        { uriTemplate = "fixture://reports/{id}", name = "Assistant reports", annotations = new { audience = new[] { "assistant" } } });
        var templateOnly = userOnly with { Discovery = userOnly.Discovery! with { Templates = [assistantTemplate] } };
        var client = settings with { ToolSearch = new(true), ResourceSearch = new(true) };
        Check(Available(client) == (false, false), "search needs a connected server");
        Check(Available(client, selected) == (false, true), "an unrestricted resource qualifies, but an undeferred tool does not");
        Check(Available(client, userOnly) == (false, false) && Available(client, templateOnly) == (false, true),
            "user-only resources do not qualify, but an assistant-visible template does");
        var withoutSearch = new ChatMcpTurn(target, protocol, client, [userOnly]);
        Check(withoutSearch.Tools.All(tool => tool.Name is not ("client_tool_search" or "client_resource_search")),
            "saved search settings do not add search tools without eligible content");

        var deferred = client with { Tools = new() { [previewToolId] = new(Search: true) } };
        Check(Available(deferred, userOnly) == (true, false), "one allowed deferred tool makes client tool search available");
        var blockedTool = deferred with { Servers = new() { [Endpoint] = new(AllowedTools: ["change"]) } };
        Check(Available(blockedTool, userOnly) == (false, false), "a tool excluded by the allowlist cannot enable search");
        var policyBlocked = client with { Tools = new() { [ChatMcpTurn.ToolName(selected.Server, "change")] = new(Search: true) } };
        Check(Available(policyBlocked, userOnly) == (false, false), "a deferred tool blocked by policy cannot enable search");

        var hosted = new ChatMcpSettings { Execution = McpExecution.Hosted, ToolSearch = new(true, true), ResourceSearch = new(true, true),
            ResourceRead = new(true, "server") };
        Check(Available(hosted, selected) == (false, true), "hosted tool search requires explicit deferral");
        hosted = hosted with { Servers = new() { [Endpoint] = new(DeferLoading: true) } };
        var descriptor = selected with { Discovery = null };
        Check(Available(hosted, descriptor) == (true, true) && Available(client, descriptor) == (false, false),
            "hosted search uses descriptor options, while client search requires discovery");
        Check(new ChatMcpTurn(target, protocol, hosted, [descriptor]).HostedPreview.Select(item => item.GetProperty("type").GetString())
            .SequenceEqual(["mcp", "tool_search", "resource_search"]), "the gateway resolves searchable resources, not the client");
        var dismissed = hosted with { ToolSearch = hosted.ToolSearch with { Enabled = false } };
        var afterDismissal = new ChatMcpTurn(target, protocol, dismissed, [templateOnly]).HostedPreview;
        Check(afterDismissal.Select(item => item.GetProperty("type").GetString()).SequenceEqual(["mcp", "resource_search"]) &&
            afterDismissal[0].GetProperty("options").GetProperty("defer_loading").GetBoolean() && Available(dismissed, selected).ToolSearch,
            "disabling hosted tool search leaves resource search and the server's deferral on the wire");

        var options = new HostedToolOptions(["programmatic"], true);
        var builtIns = dismissed with
        {
            DateTime = new(true, true) { ToolOptions = options, RequireApproval = "always" },
            ResourceSearch = dismissed.ResourceSearch with { ToolOptions = options, RequireApproval = "never" },
            SkillDiscovery = new(true, true) { ToolOptions = options, RequireApproval = "always" }
        };
        var saved = JsonSerializer.Deserialize<ChatMcpSettings>(JsonSerializer.Serialize(builtIns))!;
        foreach (var policy in new ResourceReadSettings[] { new(), new(false, "server"), new(true), new(true, "server") })
        {
            var persisted = JsonSerializer.Deserialize<ChatMcpSettings>(JsonSerializer.Serialize(builtIns with { ResourceRead = policy }))!.Normalized();
            Check(persisted.ResourceRead == policy && persisted.ResourceSearch.Enabled, "Read resources round-trips without changing Resource search");
            var projected = new ChatMcpTurn(target, protocol, persisted, [templateOnly]);
            Check(projected.HostedPreview.Any(tool => tool.GetProperty("type").ValueEquals("resource_search")) == policy.Allows("server"),
                "the hosted search is dormant when resource reading is unavailable there");
        }
        var payload = new ChatMcpTurn(target, protocol, saved, [templateOnly]).HostedPreview;
        Check(payload.Select(item => item.GetProperty("type").GetString()).SequenceEqual(["date_time", "skill_discovery", "mcp", "resource_search"]),
            "configuring hosted built-ins does not turn hosted tool search on");
        foreach (var entry in payload.Where(item => item.GetProperty("type").GetString() != "mcp"))
        {
            var wire = entry.GetProperty("options");
            Check(wire.GetProperty("defer_loading").GetBoolean() && wire.GetProperty("allowed_callers")[0].GetString() == "programmatic",
                "saved hosted built-in options survive persistence and reach the request");
            var approval = entry.GetProperty("type").GetString() == "resource_search" ? "never" : "always";
            Check(wire.GetProperty("require_approval").GetString() == approval, "approval survives persistence and reaches hosted built-ins");
        }
        var clientBuiltIns = saved with
        {
            Execution = McpExecution.Client,
            ResourceRead = new(true),
            DateTime = saved.DateTime with { Hosted = false },
            ResourceSearch = saved.ResourceSearch with { Hosted = false },
            SkillDiscovery = saved.SkillDiscovery with { Hosted = false }
        };
        var clientTurn = new ChatMcpTurn(target, protocol, clientBuiltIns, [templateOnly]);
        Check(clientTurn.HostedPreview.Length == 0 && clientTurn.Tools.Any(tool => tool.Name == LocalPlugins.CurrentDateTime.Name) &&
            clientTurn.Tools.Any(tool => tool.Name == ChatMcpTurn.ResourceSearchName), "client execution does not send the saved hosted approval");
        var standalone = saved with { Execution = McpExecution.Client, ToolSearch = new(true, true) };
        Check(new ChatMcpTurn(target, protocol, standalone, []).HostedPreview.Any(item => item.GetProperty("type").GetString() == "tool_search"),
            "deferred hosted built-ins can be searched without connecting an MCP server");

        var provider = hosted with { Execution = McpExecution.Provider };
        Check(ChatMcpTurn.ConnectedServers(target, protocol, provider, [descriptor]).Length == 1 && Available(provider, descriptor) == (false, false),
            "provider selection does not qualify for hosted search");

        var localTools = LocalPlugins.Enabled(["local-charts"]);
        var chart = localTools.Single();
        var localSettings = (new ChatMcpSettings { ToolSearch = new(true), Tools = new() { [chart.Name] = new("both", Search: true) } }).Normalized();
        var localTurn = new ChatMcpTurn(ChatTarget.Direct, ChatProtocol.Messages, localSettings, [], localTools: localTools);
        Check(localTurn.Tools.Any(tool => tool.Name == chart.Name) && localTurn.Tools.Any(tool => tool.Name == ChatMcpTurn.ToolSearchName),
            "an enabled local plug-in is available for client tool search without any MCP connection");
        var chartPayload = JsonNode.Parse($$"""{"tools":[{"name":"{{chart.Name}}"}]}""")!;
        var configured = (JsonObject)localTurn.AddClientOptions(chartPayload, ChatProtocol.Messages, "anthropic/claude-sonnet");
        Check(configured["tools"]![0]?["allowed_callers"] is JsonArray callers && callers.Select(item => (string?)item).SequenceEqual(["direct", "programmatic"]) &&
            (bool?)configured["tools"]![0]?["defer_loading"] == true, "local Method and Search settings reach supported provider requests");
        var disabledLocal = new ChatMcpTurn(ChatTarget.Direct, ChatProtocol.Messages, localSettings, []);
        Check(disabledLocal.Tools.Count == 0 && disabledLocal.DeferredNames(ChatProtocol.Messages, "anthropic/claude-sonnet").Length == 0,
            "saved options do not re-enable a disabled local plug-in");

        ToolConfigurationKey chartKey = new(ToolConfigurationKind.Client, chart.Name),
            searchKey = new(ToolConfigurationKind.Client, ChatMcpTurn.ToolSearchName),
            serverKey = new(ToolConfigurationKind.HostedServer, selected.Server.Remote.Endpoint),
            clockKey = new(ToolConfigurationKind.DateTime), resourcesKey = new(ToolConfigurationKind.ResourceSearch),
            skillKey = new(ToolConfigurationKind.SkillDiscovery);
        var keys = new[] { chartKey, serverKey, clockKey, resourcesKey, skillKey };
        var starting = saved with { Tools = localSettings.Tools, UseNamespaces = true };
        var methods = ChatToolConfiguration.Patch(starting, keys.Append(searchKey), method: ToolMethods.Direct | ToolMethods.Programmatic);
        Check(keys.All(key => ChatToolConfiguration.Read(methods, key) == (ToolMethods.Direct | ToolMethods.Programmatic, true)) &&
            !methods.Tools.ContainsKey(ChatMcpTurn.ToolSearchName), "All tools Method edits preserve Search and skip the search tool itself");
        var search = ChatToolConfiguration.Patch(methods, keys, search: false);
        var serverBefore = saved.Servers[serverKey.Id];
        var temp = Directory.CreateTempSubdirectory("streaik-tool-configuration-");
        try
        {
            var store = new LocalState(temp.FullName);
            store.SaveChatMcpSettings("editor", search);
            var read = store.ReadChatMcpSettings("editor");
            Check(read.UseNamespaces && keys.All(key => ChatToolConfiguration.Read(read, key) == (ToolMethods.Direct | ToolMethods.Programmatic, false)) &&
                read.Servers[serverKey.Id].ReadOnly == serverBefore.ReadOnly && read.Servers[serverKey.Id].Approval == serverBefore.Approval &&
                read.DateTime.RequireApproval == "always" && starting.DateTime.ToolOptions?.AllowedCallers is ["programmatic"],
                "bulk preferences persist without modifying independent settings or the original snapshot");
            var localNamespaceTurn = new ChatMcpTurn(ChatTarget.Gateway, ChatProtocol.ApiChat, read, [], localTools: localTools);
            var openAi = (JsonObject)localNamespaceTurn.AddClientOptions(JsonNode.Parse($$$"""{"tools":[{"name":"{{{chart.Name}}}","inputSchema":{}}]}""")!,
                ChatProtocol.ApiChat, "openai/test");
            var group = openAi["providerMetadata"]?["openai"]?["tools"]?[0];
            Check((string?)group?["name"] == "local" && (string?)group?["tools"]?[0]?["name"] == chart.Name &&
                group?["tools"]?[0]?["allowed_callers"] is JsonArray { Count: 2 }, "the Namespace switch applies to local tools on a supported route");
            var unsupported = (JsonObject)localNamespaceTurn.AddClientOptions(JsonNode.Parse($$"""{"tools":[{"name":"{{chart.Name}}"}]}""")!,
                ChatProtocol.ApiChat, "google/test");
            Check(unsupported["providerMetadata"] is null && unsupported["tools"]?[0]?["allowed_callers"] is null,
                "unsupported providers do not receive namespace or caller options");
        }
        finally { temp.Delete(true); }

        (bool ToolSearch, bool ResourceSearch) Available(ChatMcpSettings value, params ChatMcpServer[] entries) =>
            ChatMcpTurn.SearchAvailability(target, protocol, value, entries);
    }

    private static Conversation Chat(ChatTarget target) => new() { Id = Guid.NewGuid().ToString("N"), Target = target,
        Messages = [PortableConversations.TextMessage(Role.user, "Preview the report", "input")] };
    private static HttpResponseMessage Json(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
    private static HttpResponseMessage Sse(string text) => new(HttpStatusCode.OK) { Content = new StringContent($"data: {text}\n\n", Encoding.UTF8, "text/event-stream") };
    private static void Check(bool condition, string expected) { if (!condition) throw new InvalidOperationException("Chat MCP: " + expected); }
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
}

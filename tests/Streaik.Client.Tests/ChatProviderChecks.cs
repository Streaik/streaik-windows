using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Client;
using Streaik.Vercel.Models;

internal static class ChatProviderChecks
{
    private static async Task CheckPersistentReasoningAsync()
    {
        var model = new CatalogItem("openai/persistent-fixture", "Fixture", null, [], "language");
        var settings = new Dictionary<string, JsonObject> { ["openai"] = JsonNode.Parse("""
            {"reasoning":{"experimental":{"persistent":{"deadline":"24h"}}},"includeEncryptedReasoning":false,
             "include":["file_search_call.results"]}
            """)!.AsObject() };
        const string output = """
            [{"type":"reasoning_deadline","id":"rd_1","deadline":"2026-12-08T14:00:00Z","reason":"activated"},
             {"type":"current_time_reminder","id":"ctr_1","current_time":"2026-12-07T14:00:00Z"},
             {"type":"reasoning","id":"rs_1","summary":[],"encrypted_content":"opaque"},
             {"type":"clock_call","id":"cc_1","call_id":"clock_1"},
             {"type":"clock_call_output","id":"cco_1","call_id":"clock_1","output":"2026-12-07T14:20:00Z"},
             {"type":"message","role":"assistant","phase":"final_answer","id":"msg_1","content":[{"type":"output_text","text":"Done","annotations":[]}]}]
            """;
        var requests = 0;
        using var http = new HttpClient(new Handler(async (request, token) =>
        {
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(token))!;
            Require((bool?)body["store"] == false && (bool?)body["background"] == false && body["previous_response_id"] is null,
                "Persistent reasoning must use stateless foreground Responses.");
            Require((string?)body["reasoning"]?["experimental"]?["persistent"]?["deadline"] == "24h" && body["reasoning"]?["effort"] is null
                && body["tools"]!.AsArray().Count(tool => (string?)tool?["type"] == "clock") == 1
                && body["include"]!.AsArray().Any(entry => (string?)entry == "reasoning.encrypted_content"), "Persistent settings did not reach Responses.");
            if (requests++ == 0)
            {
                var response = $$"""{"type":"response.completed","response":{"id":"resp_persistent","status":"completed","output":{{output.ReplaceLineEndings(" ")}}} }""";
                return new(HttpStatusCode.OK) { Content = new StringContent($"data: {response}\n\n", Encoding.UTF8, "text/event-stream") };
            }
            var input = new JsonArray(body["input"]!.AsArray().Skip(1).SkipLast(1).Select(item => item!.DeepClone()).ToArray());
            Require(JsonNode.DeepEquals(input, JsonNode.Parse(output)), "Native Persistent history did not retain the complete and ordered snapshot.");
            return Sse(ChatProtocol.Responses);
        }));
        var api = new StreaikApi(http, new Uri("https://fixture.invalid/"), (_, _, _) => ValueTask.CompletedTask);
        var conversation = new Conversation { Target = ChatTarget.Gateway, Messages = [PortableConversations.TextMessage(Role.user, "Work on this")] };
        var reply = new ReplyAccumulator(model, conversation.Target, DateTimeOffset.UtcNow);
        await foreach (var _ in api.StreamChatAsync(ChatProtocol.Responses, model, conversation, default, reply: reply,
            providerSettings: settings, reasoning: ChatReasoningLevel.High)) { }
        conversation.Messages.Add(JsonSerializer.Deserialize<UIMessage>(JsonSerializer.Serialize(reply.Snapshot(true), PortableConversations.Json), PortableConversations.Json)!);
        conversation.Messages.Add(PortableConversations.TextMessage(Role.user, "Follow up"));
        await foreach (var _ in api.StreamChatAsync(ChatProtocol.Responses, model, conversation, default, providerSettings: settings)) { }
        Require(requests == 2, "Persistent reasoning did not continue from the portable conversation.");
    }

    private static async Task CheckVideoReadAsync(LocalState state)
    {
        const string id = "video_ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
        const string data = "data:video/mp4;base64,YWJj";
        var model = new CatalogItem("openai/video-fixture", "Fixture", null, [], "language");
        var settings = new Dictionary<string, JsonObject> { ["openai"] = JsonNode.Parse("""{"tools":[{"type":"video_read","execution":"client"}]}""")!.AsObject() };
        var conversation = new Conversation { Target = ChatTarget.Gateway, Messages = [new UIMessage { Id = "video-user", Role = Role.user,
            Parts = [new FileUIPart { Filename = "fixture.mp4", MediaType = "video/mp4", Url = data }, new TextUIPart { Text = "Read this" }] }] };
        var rounds = 0;
        var reads = 0;
        var context = new LocalToolContext([], state, "default", conversation.Id)
        {
            ReadVideo = (bytes, media, call, _, _) =>
            {
                Require(bytes.SequenceEqual("abc"u8.ToArray()) && media == "video/mp4" && call.GetProperty("video_id").ValueEquals(id), "The native call did not resolve its local attachment.");
                reads++;
                return Task.FromResult(JsonSerializer.SerializeToElement(new { duration_seconds = 2, width = 16, height = 16, source_fps = 30, has_audio = false }));
            }
        };
        using var http = new HttpClient(new Handler(async (request, token) =>
        {
            var wire = await request.Content!.ReadAsStringAsync(token);
            var body = JsonNode.Parse(wire)!;
            Require(!wire.Contains(data) && (string?)body["input"]![0]!["content"]![0]!["video_id"] == id, "The video attachment did not stay local.");
            if (rounds++ == 0)
            {
                var frame = $$$"""{"type":"response.completed","response":{"id":"response-1","status":"completed","output":[{"type":"reasoning","id":"rs_1","summary":[],"encrypted_content":"opaque"},{"type":"video_metadata_call","id":"vmc_1","call_id":"call_metadata","execution":"client","video_id":"{{{id}}}"}]}}""";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"data: {frame}\n\n", Encoding.UTF8, "text/event-stream") };
            }
            var history = body["input"]!.AsArray().Skip(1).ToArray();
            Require(history.Select(item => (string?)item?["type"]).SequenceEqual(new[] { "reasoning", "video_metadata_call", "video_metadata_call_output" })
                && (string?)history[0]!["encrypted_content"] == "opaque" && (string?)history[2]!["call_id"] == "call_metadata",
                "The native video continuation did not retain the matching result and encrypted state.");
            return Sse(ChatProtocol.Responses);
        }));
        var api = new StreaikApi(http, new Uri("https://fixture.invalid/"), (_, _, _) => ValueTask.CompletedTask);
        await foreach (var _ in api.StreamChatAsync(ChatProtocol.Responses, model, conversation, default, toolContext: context, providerSettings: settings)) { }
        Require(rounds == 2 && reads == 1, "The client did not automatically execute exactly one metadata call and continue.");
    }

    private static async Task CheckInlineAsync(JsonObject options)
    {
        var settings = new Dictionary<string, JsonObject> { ["openai"] = options };
        var model = new CatalogItem("openai/test", "Fixture", null, [], "language");
        foreach (var protocol in new[] { ChatProtocol.ApiChat, ChatProtocol.Responses, ChatProtocol.ChatCompletions, ChatProtocol.Messages })
        {
            const string activity = """{"type":"streaik_openai_agent_tool","id":"session","call_id":"session","name":"create_openai_agent_session","input":{},"output":{"session_reference":"test-reference"},"provider_executed":true}""";
            var frames = protocol switch
            {
                ChatProtocol.ApiChat => """
                    data: {"type":"tool-input-available","toolCallId":"session","toolName":"create_openai_agent_session","input":{},"providerExecuted":true,"dynamic":true}

                    data: {"type":"tool-output-available","toolCallId":"session","output":{"session_reference":"test-reference"},"providerExecuted":true,"dynamic":true}
                    """ + "\n\n",
                ChatProtocol.Responses => $"data: {{\"type\":\"response.output_item.done\",\"item\":{activity}}}\n\n",
                ChatProtocol.Messages => $"data: {{\"type\":\"content_block_start\",\"index\":1,\"content_block\":{activity}}}\n\n",
                _ => $"data: {{\"choices\":[{{\"delta\":{{\"streaik_openai_agent_tools\":[{activity}]}}}}]}}\n\n"
            };
            var calls = 0;
            using var http = new HttpClient(new Handler(async (request, token) =>
            {
                Require(!request.Headers.Contains("OpenAI-Beta"), "Inline agents used a Responses-only beta header.");
                var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(token))!.AsObject();
                var session = protocol == ChatProtocol.ApiChat ? body["providerMetadata"]?["openai"] : body;
                Require(session is not null && JsonNode.DeepEquals(session["agent"], options["agent"])
                    && JsonNode.DeepEquals(session["environment"], options["environment"]), "The inline options did not reach the gateway.");
                Require(body["streaik_openai_managed_agents"] is null && session!["managed_agents"] is null && body["multi_agent"] is null,
                    "The request included a retired or unrelated wrapper.");
                Require((string?)session!["session_reference"] == (calls == 0 ? null : "test-reference"), "The client did not replay the returned session reference.");
                var response = Sse(protocol);
                if (calls++ == 0)
                {
                    var end = await response.Content.ReadAsStringAsync(token);
                    response.Content.Dispose();
                    response.Content = new StringContent(frames + end, Encoding.UTF8, "text/event-stream");
                }
                return response;
            }));
            var api = new StreaikApi(http, new Uri("https://fixture.invalid/"), (_, _, _) => ValueTask.CompletedTask);
            var conversation = new Conversation { Target = ChatTarget.Gateway, Messages = [PortableConversations.TextMessage(Role.user, "First")] };
            var reply = new ReplyAccumulator(model, ChatTarget.Gateway, DateTimeOffset.UtcNow);
            await foreach (var _ in api.StreamChatAsync(protocol, model, conversation, default, reply: reply, providerSettings: settings)) { }
            conversation.Messages.Add(reply.Snapshot(true));
            conversation.Messages.Add(PortableConversations.TextMessage(Role.user, "Next"));
            await foreach (var _ in api.StreamChatAsync(protocol, model, conversation, default, providerSettings: settings)) { }
            Require(calls == 2, "The inline run did not send two chat requests.");
        }
    }

    private static async Task CheckMansaAsync()
    {
        var model = new CatalogItem("mansa/mansa-ai", "Mansa AI", null, [], "language");
        foreach (var protocol in new[] { ChatProtocol.ApiChat, ChatProtocol.ChatCompletions })
        foreach (var value in new[] { "[]", "[{\"type\":\"web_search\"}]", "[{\"type\":\"web_fetch\"}]", "\"auto\"" })
        {
            var options = new JsonObject { ["tools"] = JsonNode.Parse(value), ["future"] = new JsonArray(false, 0, null) };
            var calls = 0;
            using var http = new HttpClient(new Handler(async (request, token) =>
            {
                calls++;
                var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(token))!;
                var sent = protocol == ChatProtocol.ApiChat ? body["providerMetadata"]?["mansa"] : body["mansa"];
                Require(JsonNode.DeepEquals(sent, options), "Mansa's native web tools must stay in the provider scope.");
                Require(body["tools"] is null or JsonArray { Count: 0 }, "Mansa web tools are not generic function declarations.");
                return Sse(protocol);
            }));
            var api = new StreaikApi(http, new Uri("https://fixture.invalid/"), (_, _, _) => ValueTask.CompletedTask);
            var conversation = new Conversation { Target = ChatTarget.Gateway, Messages = [PortableConversations.TextMessage(Role.user, "Hello")] };
            await foreach (var _ in api.StreamChatAsync(protocol, model, conversation, default, providerSettings: new Dictionary<string, JsonObject> { ["mansa"] = options })) { }
            Require(calls == 1, "Mansa should send a single stateless request per turn.");
        }
    }

    internal static async Task RunAsync(bool validateForms = false)
    {
        await CheckMansaAsync();
        var directory = Directory.CreateTempSubdirectory("streaik-chat-providers-");
        try
        {
            var state = new LocalState(directory.FullName);
            await CheckVideoReadAsync(state);
            await CheckPersistentReasoningAsync();
            var options = JsonNode.Parse("""
                {
                  "reasoning":{"effort":"max","summary":"detailed","context":"all_turns","mode":"pro"},
                  "includeEncryptedReasoning":false, "include":["reasoning.encrypted_content","web_search_call.action.sources"],
                  "context_management":[{"type":"compaction","compact_threshold":4000},{"type":"compaction","compact_threshold":2000}],
                  "prompt_cache_options":{"mode":"explicit","ttl":"12h"},
                  "moderation":{"model":"omni-moderation-latest","policy":{"input":{"mode":"block"}}},
                  "multi_agent":{"enabled":true,"max_concurrent_subagents":4},
                  "service_tier":"flex","text":{"verbosity":"high"},"parallel_tool_calls":false,
                  "agent":{"text":{"format":{"type":"json_schema","schema":{"type":"object"}}}},
                  "environment":{"type":"openai_hosted","desktop":{"enabled":true}},
                  "tools":[
                    {"type":"web_search","filters":{"allowed_domains":["example.org"]}},
                    {"type":"future_tool","unknown":[0,false,null]},
                    {"type":"image_generation","output_format":"gif","frame_count":5,"frame_duration_ms":100},
                    {"type":"file_search","vector_store_ids":[]},
                    {"type":"code_interpreter","container":{"type":"auto","network_policy":{"type":"allowlist","domain_secrets":[
                      {"domain":"example.org","name":"FIXTURE","value":"fixture-secret"},{"name":"incomplete","value":"drop-it"}]}},"allowed_callers":["direct","programmatic"]},
                    {"type":"programmatic_tool_calling"},
                    {"type":"shell","environment":{"type":"container_auto","skills":[
                      {"type":"inline","name":"fixture","description":"Fixture","source":{"type":"base64","media_type":"application/zip","data":"inline-fixture"}},
                      {"type":"skill_reference","skill_id":"skill_fixture"},{"type":"skill_reference","skill_id":""}]}},
                    {"type":"tool_search","execution":"client"},
                    {"type":"apply_patch"}
                  ], "future_options":{"MixedCase":[null,0,false]}, "MODEL":"wrong", "Store":true, "tool_choice":"required"
                }
                """)!.AsObject();
            var saved = new Dictionary<string, JsonObject> { ["openai"] = options, ["future-provider"] = new() { ["flag"] = false } };
            var untouched = options.DeepClone();
            state.SaveChatProviderSettings("profile-one", saved);
            var persisted = File.ReadAllText(Directory.EnumerateFiles(directory.FullName, "*.json", SearchOption.AllDirectories).Single());
            Require(!persisted.Contains("fixture-secret") && !persisted.Contains("drop-it") && !persisted.Contains("inline-fixture"), "Transient provider options reached disk.");
            var loaded = state.ReadChatProviderSettings("profile-one");
            Require(loaded.Count == 2 && (bool?)loaded["future-provider"]["flag"] == false && state.ReadChatProviderSettings("profile-two").Count == 0,
                "Provider preferences lost provider/profile isolation.");
            Require(JsonNode.DeepEquals(loaded["openai"]["agent"], options["agent"]) && JsonNode.DeepEquals(loaded["openai"]["environment"], options["environment"])
                && JsonNode.DeepEquals(loaded["openai"]["context_management"], options["context_management"])
                && JsonNode.DeepEquals(loaded["openai"]["future_options"], options["future_options"])
                && (string?)loaded["openai"]["tools"]![6]!["environment"]!["skills"]![0]!["skill_id"] == "skill_fixture",
                "Persistence changed native settings beyond transient data.");

            var ordinary = (JsonObject)options.DeepClone();
            ordinary.Remove("agent");
            var ordinarySettings = new Dictionary<string, JsonObject> { ["openai"] = ordinary };
            await CheckInlineAsync(options);
            foreach (var (target, protocol, model, supported) in new[]
            {
                (ChatTarget.Gateway, ChatProtocol.ApiChat, "openai/test", true),
                (ChatTarget.Gateway, ChatProtocol.Responses, "openai/test", true),
                (ChatTarget.Gateway, ChatProtocol.ChatCompletions, "openai/test", false),
                (ChatTarget.Gateway, ChatProtocol.Messages, "openai/test", false),
                (ChatTarget.Gateway, ChatProtocol.ApiChat, "another/openai/test", false),
                (ChatTarget.Agents, ChatProtocol.ApiChat, "openai/test", false)
            })
            {
                var conversation = new Conversation { Target = target, Messages = [PortableConversations.TextMessage(Role.user, "test")] };
                using var http = new HttpClient(new Handler(async (request, token) =>
                {
                    Require(request.RequestUri!.AbsolutePath == "/" + protocol.Path(), "The provider form changed the route.");
                    Require(request.Headers.TryGetValues("OpenAI-Beta", out var beta) == supported
                        && (!supported || beta!.Single() == "responses_multi_agent=v1"), "The beta header was missing or leaked to another route.");
                    var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(token))!.AsObject();
                    Require((string?)body["model"] == model, "The form changed the request model.");
                    var native = protocol == ChatProtocol.ApiChat ? body["providerMetadata"]?["openai"]?.AsObject() : body;
                    if (!supported)
                    {
                        Require(body["providerMetadata"] is null && body["prompt_cache_options"] is null && body["openai"] is null,
                            "Provider options leaked to an unrelated model or route.");
                    }
                    else
                    {
                        Require(native is not null, "Missing native OpenAI configuration.");
                        foreach (var field in new[] { "reasoning", "context_management", "prompt_cache_options", "moderation", "multi_agent",
                            "service_tier", "text", "parallel_tool_calls", "future_options" })
                            Require(JsonNode.DeepEquals(options[field], native![field]), "Changed native field: " + field);
                        Require(native!["agent"] is null && native["environment"] is null && native["includeEncryptedReasoning"] is null
                            && native["include"]!.ToJsonString() == "[\"web_search_call.action.sources\"]", "Wrong session/include projection.");
                        var tools = native["tools"]!.AsArray();
                        Require(tools.Select(tool => (string?)tool?["type"]).SequenceEqual(new[]
                            { "web_search", "future_tool", "image_generation", "code_interpreter", "programmatic_tool_calling", "shell", "apply_patch" }),
                            "Tool order, unknown tools or execution capability gating is wrong.");
                        Require(JsonNode.DeepEquals(tools[1], options["tools"]![1]) && JsonNode.DeepEquals(tools[2], options["tools"]![2])
                            && tools[3]!["container"]!["network_policy"]!["domain_secrets"]!.AsArray().Count == 1
                            && (string?)tools[3]!["container"]!["network_policy"]!["domain_secrets"]![0]!["value"] == "fixture-secret"
                            && tools[5]!["environment"]!["skills"]!.AsArray().Count == 2, "Native settings or in-memory attachments were altered.");
                        if (protocol == ChatProtocol.Responses)
                            Require(body["providerMetadata"] is null && !body.ContainsKey("MODEL") && !body.ContainsKey("Store") && (bool?)body["store"] == false
                                && (string?)body["tool_choice"] == "none", "Native options replaced an application-owned Responses field.");
                        if (validateForms)
                            ProviderFormSchemas.AssertOutput("openai", "language", model, new
                            {
                                reasoning = native["reasoning"], prompt_cache_options = native["prompt_cache_options"],
                                context_management = native["context_management"], service_tier = native["service_tier"],
                                parallel_tool_calls = native["parallel_tool_calls"], include = native["include"]
                            }, request.RequestUri.AbsolutePath);
                    }
                    return Sse(protocol);
                }));
                var api = new StreaikApi(http, new Uri("https://fixture.invalid/"), (_, _, _) => ValueTask.CompletedTask);
                await foreach (var _ in api.StreamChatAsync(protocol, new(model, "Fixture", null, [], "language"), conversation,
                    default, toolChoice: ChatToolChoice.None, providerSettings: ordinarySettings)) { }
            }

            Require(JsonNode.DeepEquals(untouched, options), "Persistence or request preparation mutated the draft.");
            await CheckAnthropicAsync(state, validateForms);
            await CheckSkillsAsync();
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task CheckAnthropicAsync(LocalState state, bool validateForms)
    {
        const string profile = "anthropic-profile";
        var model = new CatalogItem("anthropic/test", "Fixture", null, ["anthropic"], "language");
        var options = JsonNode.Parse("""
            {
              "Anthropic-Version":" 2023-06-01 ", "ANTHROPIC-BETA":"manual-beta, advisor-tool-2026-03-01, manual-beta",
              "max_tokens":6144, "cache_control":{"type":"ephemeral","ttl":"1h"},
              "thinking":{"type":"adaptive","block_binding":{"prefix_mismatch_behavior":"drop_block"}},
              "output_config":{"task_budget":{"type":"tokens","total":5000},"format":null},
              "budget":{"type":"limit","max_list_cost":{"amount":"125","currency":"USD"}},
              "container":{"skills":[{"type":"anthropic","skill_id":"pdf","version":"latest"}]},
              "context_management":{"edits":[{"type":"clear_tool_uses_20250919","clear_tool_inputs":false}]},
              "future_option":{"MixedCase":[null,0,false,{}]},
              "MODEL":"not-selected", "stream":false, "messages":[], "system":[], "tool_choice":{"type":"any"}, "headers":{},
              "tools":[
                {"type":"custom","name":"local_chart_instructions","input_schema":{"type":"object"}},
                {"type":"web_fetch_20260318","name":"web_fetch","citations":{"enabled":false}},
                {"type":"advisor_20260301","name":"advisor","model":"claude-sonnet-5-5"}
              ]
            }
            """)!.AsObject();
        state.SaveChatProviderSettings(profile, new() { ["anthropic"] = options });
        var saved = state.ReadChatProviderSettings(profile);
        Require(JsonNode.DeepEquals(options, saved["anthropic"]) && state.ReadChatProviderSettings("profile-one").ContainsKey("openai"),
            "Anthropic preferences did not round-trip as native JSON or changed another profile.");
        var fresh = state.ReadChatProviderSettings("unconfigured");
        Require(fresh.Count == 0, "Anthropic defaults should not be persisted.");

        foreach (var protocol in new[] { ChatProtocol.ApiChat, ChatProtocol.Messages })
        {
            await Send(protocol, ChatTarget.Gateway, model, null, async request =>
            {
                var body = await Body(request);
                var native = protocol == ChatProtocol.ApiChat ? body["providerMetadata"]?["anthropic"]?.AsObject() : body;
                Require(request.Headers.GetValues("anthropic-version").Single() == "2026-10-21"
                    && !request.Headers.Contains("anthropic-beta") && (int?)native?["max_tokens"] == 128000,
                    "A fresh Anthropic request must carry the two Web defaults.");
                var optionNames = protocol == ChatProtocol.ApiChat ? native!.Select(entry => entry.Key)
                    : native!.Select(entry => entry.Key).Except(["model", "messages", "system", "stream"]);
                Require(optionNames.SequenceEqual(["max_tokens"]), "Unexpected defaults on a fresh Anthropic request.");
            });

            await Send(protocol, ChatTarget.Gateway, model, saved, async request =>
            {
                Require(request.Headers.GetValues("anthropic-version").Single() == "2023-06-01"
                    && request.Headers.GetValues("anthropic-beta").Single() == "manual-beta,advisor-tool-2026-03-01,context-management-2025-06-27",
                    "Saved and feature-required Anthropic headers were not combined correctly.");
                var body = await Body(request);
                var native = protocol == ChatProtocol.ApiChat ? body["providerMetadata"]!["anthropic"]!.AsObject() : body;
                Require(!native.Any(entry => entry.Key.StartsWith("anthropic-", StringComparison.OrdinalIgnoreCase)), "HTTP headers escaped into the native body.");
                foreach (var field in new[] { "max_tokens", "cache_control", "thinking", "output_config", "budget", "container", "context_management", "future_option" })
                    Require(JsonNode.DeepEquals(options[field], native[field]), "Changed Anthropic field: " + field);
                if (validateForms)
                    ProviderFormSchemas.AssertOutput("anthropic", "language", model.Id, new JsonObject
                    {
                        ["max_tokens"] = native["max_tokens"]!.DeepClone(), ["cache_control"] = native["cache_control"]!.DeepClone(),
                        ["anthropic-version"] = request.Headers.GetValues("anthropic-version").Single(),
                        ["anthropic-beta"] = request.Headers.GetValues("anthropic-beta").Single()
                    }, request.RequestUri!.AbsolutePath);
                Require((string?)body["model"] == model.Id && body["messages"]!.AsArray().Count > 0, "Provider settings changed routing or replaced the conversation.");
                if (protocol == ChatProtocol.Messages)
                {
                    var tools = body["tools"]!.AsArray();
                    Require((bool?)body["stream"] == true && !body.ContainsKey("MODEL") && !body.ContainsKey("headers")
                        && body["tool_choice"] is null && body["providerMetadata"] is null && body["system"]!.AsArray().Count > 0,
                        "Native Messages settings replaced application-owned fields.");
                    Require(tools.Count == 3 && tools[0]?["input_schema"] is not null && JsonNode.DeepEquals(tools[2], options["tools"]![2]),
                        "Native tools did not merge behind existing local definitions.");
                }
                else Require(JsonNode.DeepEquals(native["tools"], options["tools"]), "The API Chat envelope lost native tool options.");
            }, localTools: true);
        }

        await Send(ChatProtocol.Messages, ChatTarget.Gateway, model, saved, async request =>
        {
            var body = await Body(request);
            Require(body["tools"] is null && (string?)body["tool_choice"]?["type"] == "none", "The provider form bypassed tool choice.");
        }, toolChoice: ChatToolChoice.None);

        var compaction = new JsonObject { ["compaction"] = new JsonObject { ["type"] = "summarize" } };
        await Send(ChatProtocol.ApiChat, ChatTarget.Gateway, model, new Dictionary<string, JsonObject> { ["anthropic"] = compaction }, request =>
        {
            Require(request.Headers.GetValues("anthropic-beta").Single() == "compact-2026-09-04", "Compaction beta was not derived.");
            return Task.CompletedTask;
        });

        foreach (var (target, protocol, selected) in new[]
        {
            (ChatTarget.Gateway, ChatProtocol.ApiChat, model with { Id = "other/test" }),
            (ChatTarget.Agents, ChatProtocol.ApiChat, model),
            (ChatTarget.Gateway, ChatProtocol.Responses, model),
            (ChatTarget.Gateway, ChatProtocol.ChatCompletions, model)
        })
            await Send(protocol, target, selected, saved, async request =>
            {
                var body = await Body(request);
                Require(!request.Headers.Contains("anthropic-version") && !request.Headers.Contains("anthropic-beta")
                    && body["providerMetadata"] is null && body["cache_control"] is null, "Anthropic settings leaked outside supported Gateway routes.");
            });

        var routes = ChatDecisions.RouteRequest(DecisionEndpoint.V1, "fixture/router", "Choose", ChatProtocol.ApiChat,
            model.Id, [], saved, localTools: false);
        Require(routes?.Choices.Select(choice => choice.Value).SequenceEqual(["/api/chat", "/v1/messages"]) == true,
            "The route picker could discard saved Anthropic settings.");

        Require(JsonNode.DeepEquals(options, saved["anthropic"]), "Request assembly mutated saved Anthropic options.");
        state.SaveChatProviderSettings(profile, []);
        var reset = state.ReadChatProviderSettings(profile);
        Require(reset.Count == 0, "Reset saved default Anthropic overrides.");
        await Send(ChatProtocol.ApiChat, ChatTarget.Gateway, model, reset, async request =>
        {
            var body = await Body(request);
            Require((int?)body["providerMetadata"]?["anthropic"]?["max_tokens"] == 128000
                && request.Headers.GetValues("anthropic-version").Single() == "2026-10-21" && !request.Headers.Contains("anthropic-beta"),
                "Reset did not restore the two request defaults.");
        });
        foreach (var protocol in new[] { ChatProtocol.Messages, ChatProtocol.ApiChat })
            foreach (var max in new[] { 0, 1 }) await Resume(protocol, max);
        await Resume(ChatProtocol.Messages, 1, useDirect: true);

        async Task Resume(ChatProtocol protocol, int max, bool useDirect = false)
        {
            const string thinking = """{"type":"thinking","thinking":"","signature":"opaque"}""";
            const string detail = """{"type":"max_tokens","resumption":{"type":"available","token":"next"}}""";
            var all = new List<JsonObject>();
            var compatibility = protocol == ChatProtocol.ApiChat;
            var conversation = new Conversation { Target = useDirect ? ChatTarget.Direct : ChatTarget.Gateway, Messages = [PortableConversations.TextMessage(Role.user, "test")] };
            var reply = new ReplyAccumulator(model, conversation.Target, DateTimeOffset.UtcNow);
            var handler = new Handler(async (request, _) =>
            {
                var body = await Body(request);
                all.Add(body);
                Require(request.Headers.GetValues(useDirect ? "x-api-key" : "x-fixture-auth").Single() == "authorized",
                    "A continuation must authenticate once with fresh request headers.");
                var native = compatibility ? body["providerMetadata"]!["anthropic"]! : body;
                Require(native["max_resumptions"] is null && request.Headers.GetValues("anthropic-beta").Single()
                    == "thinking-token-count-2026-05-13,resumption-2026-10-08", "Client limit leaked or a beta header was lost.");
                if (all.Count > 1)
                {
                    Require((string?)native["resumption"]!["token"] == "next" && (string?)native["container"] == "box", "Lost latest continuation token or container.");
                    var assistant = body["messages"]!.AsArray().Last()!;
                    var prefix = compatibility ? assistant["parts"]![0]!["providerMetadata"]!["anthropic"]!["resumptionContent"] : assistant["content"];
                    Require(prefix!.AsArray().Count == 1 && JsonNode.DeepEquals(prefix[0], JsonNode.Parse(thinking)), "Incomplete or altered blocks were replayed.");
                    return compatibility ? Events("""{"type":"text-start","id":"m2/0"}""", Control("""{"id":"m2/0","replayed":true}"""),
                        """{"type":"text-delta","id":"m2/0","delta":"Hel"}""", """{"type":"text-delta","id":"m2/0","delta":"lo"}""",
                        """{"type":"text-end","id":"m2/0"}""", Control("""{"stop_reason":"end_turn","usage":{"input_tokens":8,"output_tokens":2},"content":[{"type":"text","text":"Hello"}]}"""),
                        """{"type":"finish","finishReason":"stop"}""") : Events("""{"type":"message_start","message":{"id":"m2","content":[],"usage":{"input_tokens":8}}}""",
                        """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}""",
                        """{"type":"content_block_delta","index":0,"replayed":true,"delta":{"type":"text_delta","text":"Hel"}}""",
                        """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"lo"}}""",
                        """{"type":"content_block_stop","index":0}""", """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":2}}""",
                        """{"type":"message_stop"}""");
                }
                return compatibility ? Events("""{"type":"start","messageId":"m1"}""", """{"type":"text-start","id":"m1/1"}""",
                    """{"type":"text-delta","id":"m1/1","delta":"Hel"}""", Control("""{"id":"m1/1","incomplete":true}"""),
                    """{"type":"text-end","id":"m1/1"}""",
                    Control($$"""{"stop_reason":"max_tokens","stop_details":{{detail}},"container":{"id":"box"},"usage":{"input_tokens":5,"output_tokens":3},"content":[{{thinking}}]}"""),
                    """{"type":"finish","finishReason":"length"}""") : Events("""{"type":"message_start","message":{"id":"m1","content":[],"usage":{"input_tokens":5}}}""",
                    $$"""{"type":"content_block_start","index":0,"content_block":{{thinking}} }""", """{"type":"content_block_stop","index":0}""",
                    """{"type":"content_block_start","index":1,"content_block":{"type":"text","text":""}}""",
                    """{"type":"content_block_delta","index":1,"delta":{"type":"text_delta","text":"Hel"}}""",
                    """{"type":"content_block_stop","index":1,"incomplete":true}""",
                    $$$"""{"type":"message_delta","delta":{"stop_reason":"max_tokens","stop_details":{{{detail}}},"container":{"id":"box"}},"usage":{"output_tokens":3}}""",
                    """{"type":"message_stop"}""");
            });
            using var http = useDirect ? null : new HttpClient(handler);
            using var direct = useDirect ? new DirectChatClient(_ => "authorized", [new ProviderProfile("anthropic", "Anthropic", null, null, null, null, null)
            {
                ApiBaseUrl = "https://fixture.invalid/", Endpoints = new Dictionary<string, IReadOnlyList<string>> { ["language"] = ["/v1/messages"] }
            }], handler) : null;
            var api = http is null ? null : new StreaikApi(http, new Uri("https://fixture.invalid/"), (request, _, _) =>
            {
                request.Headers.Add("x-fixture-auth", "authorized");
                return ValueTask.CompletedTask;
            });
            var text = new System.Text.StringBuilder();
            var resumable = JsonNode.Parse($$"""{"resumption":{"type":"enabled"},"max_resumptions":{{max}},"anthropic-beta":"thinking-token-count-2026-05-13"}""")!.AsObject();
            var settings = new Dictionary<string, JsonObject> { ["anthropic"] = resumable };
            var stream = direct is null ? api!.StreamChatAsync(protocol, model, conversation, default, reply: reply, providerSettings: settings)
                : direct.StreamChatAsync(protocol, model, conversation, default, reply: reply, providerSettings: settings);
            await foreach (var token in stream) text.Append(token);
            var usage = JsonSerializer.SerializeToElement(reply.Snapshot(true));
            Require(all.Count == max + 1 && text.ToString() == (max == 0 ? "Hel" : "Hello"), "Unexpected number of resumptions or replayed display text.");
            Require(usage.GetProperty("metadata").GetProperty("usage").GetProperty("promptTokens").GetInt32() == (max == 0 ? 5 : 13),
                "Billed usage was not aggregated across Anthropic requests.");
        }

        static string Control(string payload) => "{\"type\":\"message-metadata\",\"messageMetadata\":{\"providerMetadata\":{\"anthropic\":{\"resumptionEvent\":" + payload + "}}}}";
        static HttpResponseMessage Events(params string[] values) => new(System.Net.HttpStatusCode.OK)
        { Content = new StringContent(string.Concat(values.Select(value => $"data: {value}\n\n")), System.Text.Encoding.UTF8, "text/event-stream") };

        static async Task<JsonObject> Body(HttpRequestMessage request) => JsonNode.Parse(await request.Content!.ReadAsStringAsync())!.AsObject();

        async Task Send(ChatProtocol protocol, ChatTarget target, CatalogItem selected, IReadOnlyDictionary<string, JsonObject>? settings,
            Func<HttpRequestMessage, Task> inspect, bool localTools = false, ChatToolChoice toolChoice = ChatToolChoice.Automatic)
        {
            var conversation = new Conversation { Target = target, Messages = [PortableConversations.TextMessage(Role.user, "test")] };
            using var http = new HttpClient(new Handler(async (request, _) =>
            {
                Require(request.RequestUri!.AbsolutePath == "/" + protocol.Path(), "Anthropic options changed the route.");
                await inspect(request);
                return Sse(protocol);
            }));
            var api = new StreaikApi(http, new Uri("https://fixture.invalid/"), (_, _, _) => ValueTask.CompletedTask);
            await foreach (var _ in api.StreamChatAsync(protocol, selected, conversation, default, instructions: "test instructions",
                toolChoice: toolChoice, providerSettings: settings, tools: localTools ? LocalPlugins.Enabled(["local-charts"]) : null,
                toolContext: localTools ? new([selected], state, profile, conversation.Id) : null)) { }
        }
    }

    private static async Task CheckSkillsAsync()
    {
        var draft = new SkillDraft("fixture", "A fixture skill", "Read the guide.", "MIT", "", "", [new("refs/guide.txt", [65])]);
        var inline = await OpenAIShellSkills.InlineLocalAsync(draft, default);
        var bytes = Convert.FromBase64String((string)inline["source"]!["data"]!);
        var requests = 0;
        using var http = new HttpClient(new Handler((request, _) =>
        {
            requests++;
            Require(request.RequestUri!.AbsolutePath == "/v1/skills/echo/fixture/content" && request.Headers.Accept.Single().MediaType == "application/zip",
                "Wrong central skill download endpoint.");
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
            response.Content.Headers.ContentType = new("application/zip");
            return Task.FromResult(response);
        }));
        var api = new StreaikApi(http, new Uri("https://fixture.invalid/"), (_, access, _) =>
        {
            Require(access.Operation == ApiOperation.Skill && access.Provider == "echo", "The download did not scope credentials to the skill provider.");
            return ValueTask.CompletedTask;
        });
        Require(JsonNode.DeepEquals(await api.PrepareShellSkillAsync(new("echo/fixture", "Registry name", "", null, null), default), inline),
            "Downloaded archive did not become a native inline skill using its manifest metadata.");
        Require((string?) (await api.PrepareShellSkillAsync(new("openai/skill_123", "OpenAI fixture", "", null, null), default))["skill_id"] == "skill_123"
            && requests == 1, "OpenAI references should not download an archive.");
    }

    internal static HttpResponseMessage Sse(ChatProtocol protocol)
    {
        var frame = protocol switch
        {
            ChatProtocol.ApiChat => """{"type":"finish","finishReason":"stop"}""",
            ChatProtocol.Responses => """{"type":"response.completed","response":{"status":"completed","output":[]}}""",
            ChatProtocol.Messages => """{"type":"message_stop"}""",
            _ => "[DONE]"
        };
        return new(HttpStatusCode.OK) { Content = new StringContent($"data: {frame}\n\n", Encoding.UTF8, "text/event-stream") };
    }

    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
}

using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Client;
using Streaik.Vercel.Models;

internal static class ChatProviderChecks
{
    internal static async Task RunAsync()
    {
        var directory = Directory.CreateTempSubdirectory("streaik-chat-providers-");
        try
        {
            var state = new LocalState(directory.FullName);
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
                    }
                    return Sse(protocol);
                }));
                var api = new StreaikApi(http, new Uri("https://fixture.invalid/"), (_, _, _) => ValueTask.CompletedTask);
                await foreach (var _ in api.StreamChatAsync(protocol, new(model, "Fixture", null, [], "language"), conversation,
                    default, toolChoice: ChatToolChoice.None, providerSettings: saved)) { }
            }

            Require(JsonNode.DeepEquals(untouched, options), "Persistence or request preparation mutated the draft.");
            await CheckSkillsAsync();
        }
        finally { directory.Delete(recursive: true); }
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

    private static HttpResponseMessage Sse(ChatProtocol protocol)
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

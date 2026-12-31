using System.Net;
using System.Text;
using System.Text.Json;
using Streaik.Client;
using Streaik.Vercel.Models;

internal static class ChatActivityChecks
{
    private const string MixedOutput = """
        {"structuredContent":{"matches":[1,2]},"_meta":{"kept":true},"content":[
          {"type":"text","text":"Weather today"},
          {"type":"resource_link","uri":"https://example.test/help","mimeType":"image/png"},
          {"type":"image","mimeType":"image/png","data":"aW1hZ2U="},
          {"type":"resource","resource":{"uri":"urn:rain","mimeType":"text/csv","text":"city,mm\nUtrecht,2"}},
          {"type":"resource","resource":{"uri":"urn:rain","mimeType":"text/csv","blob":"Y2l0eSxtbQ=="}},
          {"type":"resource","resource":{"uri":"urn:manual","mimeType":"application/pdf","blob":"cGRm"}}]}
        """;

    public static async Task RunAsync(CatalogItem model, CancellationToken token)
    {
        VerifyContinuationGrouping();
        await VerifyLyriaReplayAsync(token);
        await VerifyOpenAIAudioReplayAsync(token);
        var saved = PortableConversations.Parse("""
            {"id":"fixture","messages":[{"id":"assistant","role":"assistant","parts":[
              {"type":"reasoning","text":"I should check the forecast."},
              {"type":"step-start"},
              {"type":"dynamic-tool","toolName":"streaik_client_route_decision","toolCallId":"streaik_decision_fixture","state":"output-available","providerExecuted":true},
              {"type":"tool-forecast","title":"Forecast","toolCallId":"lookup","state":"output-available","input":{"city":"Utrecht"},"output":{"content":[],"isError":true}},
              {"type":"text","text":"Here is "},
              {"type":"data-future","data":12},
              {"type":"text","text":"the result."},
              {"type":"reasoning","text":"  "},
              {"type":"dynamic-tool","toolName":"check","toolCallId":"check","state":"output-denied"}
            ],"metadata":{"usage":{"promptTokens":23,"completionTokens":"7"},"providerMetadata":{"gateway":{"ttft":"0.15","tps":12}},"gateway":{"cost":0.0001}}}]}
            """);
        var message = saved.Messages.Single();
        var original = PortableConversations.Write(saved);
        var groups = ChatTranscript.Group(message, showDecisions: false, foldTrailingActivity: false);
        Check(groups is [ReplyActivity first, ReplyText { Text: "Here is the result." }, ReplyActivity trailing]
            && first.Pages.Select(p => p.Title).SequenceEqual(["Reasoning", "Forecast"])
            && first.Pages[1] is { Status: "Tool failed" } && trailing.Pages.Single().Status == "Declined", "Live activity grouping differs from web rules.");
        var reopened = PortableConversations.Parse(original);
        var folded = ChatTranscript.Group(reopened.Messages.Single(), showDecisions: true, foldTrailingActivity: true);
        Check(folded is [ReplyActivity activity, ReplyText] && activity is { Start: 0 }
            && activity.Pages.Select(page => page.Title).SequenceEqual(["Reasoning", "Route decision", "Forecast", "check"])
            && original == PortableConversations.Write(saved), "Settled activity changed display order or wrote to history.");
        Check(ReplyUsage.From(message) == new ReplyUsage(23, 7, 30, 0.0001, 0.15, 12), "Badge fallbacks lost token, cost or performance values.");
        var invalidMetadata = new UIMessage { Id = "invalid", Role = Role.assistant, Parts = [],
            Metadata = new() { ["cost"] = "-2", ["totalTokens"] = "NaN", ["gateway"] = Parse("""{"ttft":0,"tps":"Infinity"}""") } };
        Check(ReplyUsage.From(invalidMetadata) == new ReplyUsage(null, null, null, null, 0, null), "Invalid badges should be omitted and valid zero preserved.");

        var wrapped = JsonSerializer.SerializeToElement(new { type = "mcp_call", server_label = "example", output = MixedOutput });
        var result = ToolOutputView.From(wrapped);
        var remainder = result.Output.GetProperty("content");
        Check(result.Structured.GetProperty("matches").GetArrayLength() == 2
            && result.Text.SequenceEqual(["Weather today"]) && result.Images.Single().MimeType == "image/png"
            && result.Csv.Single() is { Uri: "urn:rain", Text: "city,mm\nUtrecht,2", Base64: "Y2l0eSxtbQ==" }
            && result.Output.GetProperty("_meta").GetProperty("kept").GetBoolean() && remainder.GetArrayLength() == 4
            && remainder[0].GetProperty("type").GetString() == "resource_link"
            && remainder[3].GetProperty("resource").GetProperty("blob").GetString() == "cGRm", "Mixed MCP output lost specialized tabs or unsupported content.");
        Check(ToolOutputView.From(Parse("""{"content":[{"type":"text","text":"Only text"}]}""")).Output.ValueKind == JsonValueKind.Undefined,
            "Output should not repeat content in the Text tab.");
        Check(ToolOutputView.From(Parse("""{"content":[{"type":"image","mimeType":"image/svg+xml","data":"YQ=="}]}""")).Images.Count == 0,
            "Unsupported image media must remain raw.");

        using var allActivity = new HttpClient(new FakeHandler((_, _) => Task.FromResult(Sse(
            """{"type":"reasoning-delta","id":"thought","delta":"Let me check."}""",
            """{"type":"tool-input-available","dynamic":true,"toolCallId":"call","toolName":"forecast","input":{}}""",
            """{"type":"tool-output-available","toolCallId":"call","providerExecuted":true,"output":{"content":[{"type":"text","text":"Sunny"}]}}""",
            """{"type":"finish","messageMetadata":{"usage":{"totalTokens":38}}}"""))));
        var accumulator = new ReplyAccumulator(model, ChatTarget.Gateway, DateTimeOffset.UtcNow);
        var seen = new List<IReadOnlyList<ReplyGroup>>();
        var chat = new Conversation { Messages = [PortableConversations.TextMessage(Role.user, "Forecast?")] };
        await foreach (var _ in Api(allActivity).StreamChatAsync(ChatProtocol.ApiChat, model, chat, token, reply: accumulator,
            onProgress: () => seen.Add(ChatTranscript.Group(accumulator.Snapshot(false), false, false))))
            throw new Exception("A tool-only turn must not fabricate assistant text.");
        Check(seen.Count == 4 && seen[0] is [ReplyActivity { Pages.Count: 1 }] && seen[1] is [ReplyActivity { Pages.Count: 2 }]
            && ((ReplyActivity)seen[2][0]).Pages[1].Status == "Completed" && ReplyUsage.From(accumulator.Snapshot(true)).Total == 38,
            "Non-text stream updates were dropped or a captured page was mutated.");

        using var responses = new HttpClient(new FakeHandler((_, _) => Task.FromResult(Sse(
            """{"type":"response.output_item.added","item":{"type":"mcp_call","id":"mcp-1","name":"forecast","arguments":"{}"}}""",
            """{"type":"response.output_item.done","item":{"type":"mcp_call","id":"mcp-1","name":"forecast","output":"{\"content\":[{\"type\":\"text\",\"text\":\"Sunny\"}]}"}}""",
            """{"type":"response.completed","response":{"usage":{"input_tokens":18,"output_tokens":9,"total_tokens":27}}}"""))));
        accumulator = new ReplyAccumulator(model, ChatTarget.Gateway, DateTimeOffset.UtcNow);
        await foreach (var _ in Api(responses).StreamChatAsync(ChatProtocol.Responses, model, chat, token, reply: accumulator)) { }
        var native = accumulator.Snapshot(true);
        Check(ChatTranscript.Group(native, false, true) is [ReplyActivity { Pages.Count: 1 } card]
            && ToolOutputView.From(card.Pages[0].Output).Text.SequenceEqual(["Sunny"]) && ReplyUsage.From(native).Total == 27,
            "Native MCP result display or reported tokens were lost.");

        await VerifyStreamedMarkdownAsync(model, token);
        await VerifyNativeMetricsAsync(model, token);
        await VerifyPreferencesAndReplayAsync(model, token);
    }

    private static void VerifyContinuationGrouping()
    {
        var chat = PortableConversations.Parse("""
            {"id":"rounds","messages":[
              {"id":"prompt","role":"user","parts":[{"type":"text","text":"Latest updates?"}]},
              {"id":"clock","role":"assistant","metadata":{"totalTokens":10,"cost":0.125},"parts":[
                {"type":"dynamic-tool","toolName":"get_current_date_time","toolCallId":"date","state":"output-available"}]},
              {"id":"lookup","role":"assistant","parts":[
                {"type":"step-start"},{"type":"reasoning","text":"Check the sources."},
                {"type":"tool-web_search","toolCallId":"search1","state":"output-available"},
                {"type":"text","text":""},{"type":"reasoning","text":"Compare results."}]},
              {"id":"answer","role":"assistant","metadata":{"totalTokens":20,"cost":0.25},"parts":[
                {"type":"tool-open_page","toolCallId":"page","state":"output-available"},
                {"type":"tool-web_search","toolCallId":"search2","state":"output-available"},
                {"type":"text","text":"The updates."}]}
            ]}
            """);
        var saved = PortableConversations.Write(chat);
        var rounds = chat.Messages[1..];
        var runs = new ConversationRuns();
        var run = runs.Start(new Conversation { Messages = [chat.Messages[0]] }, CancellationToken.None)!;
        run.Reply = new(null, ChatTarget.Gateway, DateTimeOffset.UtcNow);
        run.Conversation.Messages.Add(rounds[0]);
        Check(ChatTranscript.Group(run.ReplyRounds(rounds[1]), false, false) is [ReplyActivity { Pages.Count: 4 }],
            "An intermediate request split the live activity pager.");
        run.Conversation.Messages.Add(rounds[1]);
        VerifyPages(ChatTranscript.Group(run.ReplyRounds(rounds[2]), false, false));
        run.Reply = null;
        run.Conversation.Messages.Add(rounds[2]);
        VerifyPages(ChatTranscript.Group(run.ReplyRounds(), false, true));
        Check(run.Conversation.Messages.SequenceEqual(chat.Messages), "A live snapshot leaked into replay history.");
        runs.Finish(run);
        var turns = ChatTranscript.Turns(PortableConversations.Parse(saved).Messages).ToList();
        Check(turns is [{ Count: 1 }, { Count: 3 }], "Reopening created a separate reply header per request.");
        VerifyPages(ChatTranscript.Group(turns[1], false, true));
        Check(ReplyUsage.ForRounds(turns[1]) is { Total: 30, Cost: 0.375 } && saved == PortableConversations.Write(chat),
            "Grouping lost request usage or modified replay history.");

        var progress = PortableConversations.TextMessage(Role.assistant, "Still checking.");
        Check(ChatTranscript.Group([rounds[0], progress, rounds[1], rounds[2]], false, true) is
            [ReplyActivity { Pages.Count: 1 }, ReplyText { Text: "Still checking." }, ReplyActivity { Pages.Count: 5 }, ReplyText],
            "Activity crossed intervening assistant text.");
        Check(ChatTranscript.Turns([rounds[0], chat.Messages[0], rounds[1]]).Count() == 3,
            "Activity crossed a user prompt.");

        static void VerifyPages(IReadOnlyList<ReplyGroup> groups) => Check(
            groups is [ReplyActivity { Start: 0 } activity, ReplyText { Start: 8, Text: "The updates." }]
            && activity.Pages.Select(page => page.Index).SequenceEqual([0, 2, 3, 5, 6, 7])
            && activity.Pages.Select(page => page.Title).SequenceEqual(
                ["get_current_date_time", "Reasoning", "web_search", "Reasoning", "open_page", "web_search"]),
            "Expected one six-page activity group with stable part indices before the answer.");
    }

    private static async Task VerifyStreamedMarkdownAsync(CatalogItem model, CancellationToken token)
    {
        const string markdown = "| Kenmerk | Anguilla | Antarctica |\r\n| --- | --- | --- |\n| **Hoofdstad** | The Valley | Geen |\n\n**Belangrijkste verschillen:** Antarctica is groter.";
        string[] chunks = ["| Kenmerk | Anguilla | Antarctica |\r", "\n", "| --- | --- | --- |\n| **Hoofd",
            "stad** | The Valley | Geen |", "\n\n", "**Belangrijkste verschillen:** Antarctica is groter."];
        var frames = chunks.Select(delta => JsonSerializer.Serialize(new { type = "text-delta", id = "table", delta }));
        using var http = new HttpClient(new FakeHandler((_, _) => Task.FromResult(Sse([
            """{"type":"text-start","id":"table"}""", .. frames,
            """{"type":"text-end","id":"table"}""", """{"type":"finish"}"""]))));
        var chat = new Conversation { Messages = [PortableConversations.TextMessage(Role.user, "Compare Anguilla with Antarctica.")] };
        var accumulator = new ReplyAccumulator(model, ChatTarget.Gateway, DateTimeOffset.UtcNow);
        var streamed = new StringBuilder();
        await foreach (var delta in Api(http).StreamChatAsync(ChatProtocol.ApiChat, model, chat, token, reply: accumulator)) streamed.Append(delta);
        var completed = accumulator.Snapshot(true);
        Check(streamed.ToString() == markdown && ChatTranscript.Group(completed, false, false) is [ReplyText { Text: markdown }],
            "Markdown row boundaries were lost during streaming or transcript grouping.");

        var dir = Directory.CreateTempSubdirectory("streaik-markdown-");
        try
        {
            chat.Messages.Add(completed);
            new LocalState(dir.FullName).Save("fixture", chat);
            var reopened = new LocalState(dir.FullName).History("fixture").Single().Messages[^1];
            Check(ChatTranscript.Group(reopened, false, false) is [ReplyText { Text: markdown }] && PortableConversations.Text(reopened) == markdown,
                "Reopening or copying the reply did not preserve the original Markdown.");
        }
        finally { dir.Delete(recursive: true); }
    }

    private static async Task VerifyLyriaReplayAsync(CancellationToken token)
    {
        const string id = "mcp_google_lyria_fixture";
        const string meta = """{"google/lyria-4":{"thoughtSignature":"c2ln","inlineData":{"mimeType":"audio/mp3"}}}""";
        const string content = """[{"type":"audio","mimeType":"audio/mpeg","data":"SUQz"}]""";
        var output = "{\"content\":" + content + ",\"_meta\":" + meta + "}";
        var call = "{\"type\":\"mcp_call\",\"id\":\"" + id + "\",\"name\":\"audio_generation\",\"server_label\":\"google\",\"status\":\"completed\",\"arguments\":\"{}\",\"output\":" + output + "}";
        var model = new CatalogItem("google/lyria-4", "Lyria 4", null, ["google"], "language");
        foreach (var protocol in new[] { ChatProtocol.ApiChat, ChatProtocol.ChatCompletions, ChatProtocol.Messages, ChatProtocol.Responses })
        {
            var count = 0;
            using var http = new HttpClient(new FakeHandler(async (request, ct) =>
            {
                var wire = await request.Content!.ReadAsStringAsync(ct);
                if (count++ == 1)
                {
                    Check(wire.Contains("c2ln") && wire.Contains("SUQz") && wire.Contains("Change the bridge") && !wire.Contains("Create a song"),
                        $"{protocol} lost the signed Lyria song after save and reload.");
                }
                return protocol switch
                {
                    ChatProtocol.ApiChat => Sse(
                        """{"type":"tool-input-available","toolName":"audio_generation","toolCallId":"mcp_google_lyria_fixture","dynamic":true,"providerExecuted":true,"input":{}}""",
                        "{\"type\":\"tool-output-available\",\"toolCallId\":\"" + id + "\",\"dynamic\":true,\"providerExecuted\":true,\"output\":" + output + "}",
                        """{"type":"finish"}"""),
                    ChatProtocol.ChatCompletions => Sse("{\"choices\":[{\"delta\":{\"mcp_call\":" + call + "},\"finish_reason\":\"stop\"}]}", "[DONE]"),
                    ChatProtocol.Messages => Sse("{\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"mcp_tool_result\",\"tool_use_id\":\"" + id +
                        "\",\"content\":" + content + ",\"_meta\":" + meta + "}}", """{"type":"message_stop"}"""),
                    _ => Sse("{\"type\":\"response.output_item.done\",\"output_index\":0,\"item\":" + call + "}", """{"type":"response.completed","response":{}}"""),
                };
            }));
            var conversation = new Conversation { Target = ChatTarget.Gateway, Messages = [PortableConversations.TextMessage(Role.user, "Create a song")] };
            var reply = new ReplyAccumulator(model, ChatTarget.Gateway, DateTimeOffset.UtcNow);
            await foreach (var _ in Api(http).StreamChatAsync(protocol, model, conversation, token, reply: reply)) { }
            conversation.Messages.Add(reply.Snapshot(true));
            conversation = PortableConversations.Parse(PortableConversations.Write(conversation));
            conversation.Messages.Add(PortableConversations.TextMessage(Role.user, "Change the bridge"));
            await foreach (var _ in Api(http).StreamChatAsync(protocol, model, conversation, token)) { }
            Check(count == 2, $"{protocol} did not send both Lyria turns.");
        }
    }

    private static async Task VerifyOpenAIAudioReplayAsync(CancellationToken token)
    {
        const string modelId = "openai/gpt-audio-1.5", callId = "mcp_openai_audio_fixture";
        const string output = """
            {"content":[{"type":"audio","mimeType":"audio/wav","data":"UklGRg=="}],"_meta":{"openai":{"audio":{"id":"audio_1","expires_at":4102444800,"transcript":"Hi"}}}}
            """;
        var call = $$"""{"type":"mcp_call","id":"{{callId}}","server_label":"openai","name":"audio_generation","status":"completed","arguments":"{}","output":{{output}}}""";
        Check(ProviderDirectory.Form("openai", "language", "/api/chat", modelId)?.Id == "forms/openai/language/model/gpt-audio-1.5.json",
            "OpenAI audio form missing from Windows catalog.");
        var settings = new Dictionary<string, System.Text.Json.Nodes.JsonObject> { ["openai"] = System.Text.Json.Nodes.JsonNode.Parse("""
            {"modalities":["text","audio"],"audio":{"voice":{"id":"voice_fixture"},"format":"pcm16"},"reasoning":{"effort":"low"}}
            """)!.AsObject() };
        var unrelated = ChatProviderSettings.Prepare(ChatTarget.Gateway, ChatProtocol.ApiChat, "openai/gpt-6.2", settings)!.Options;
        Check(!unrelated.TryGetProperty("audio", out _) && unrelated.GetProperty("reasoning").GetProperty("effort").ValueEquals("low"),
            "Audio form settings leaked to a different OpenAI model.");
        var model = new CatalogItem(modelId, "GPT Audio", null, ["openai"], "language");
        foreach (var protocol in new[] { ChatProtocol.ApiChat, ChatProtocol.Responses })
        {
            var count = 0;
            using var http = new HttpClient(new FakeHandler(async (request, ct) =>
            {
                var body = Parse(await request.Content!.ReadAsStringAsync(ct));
                var native = protocol == ChatProtocol.ApiChat ? body.GetProperty("providerMetadata").GetProperty("openai") : body;
                Check(native.GetProperty("audio").GetProperty("voice").GetProperty("id").ValueEquals("voice_fixture") && !native.TryGetProperty("reasoning", out _),
                    "Windows did not send the model's native audio settings.");
                if (count++ == 1) Check(body.GetRawText().Contains("4102444800") && body.GetRawText().Contains(callId), $"{protocol} dropped native audio history.");
                return protocol == ChatProtocol.ApiChat ? Sse(
                    $$$"""{"type":"tool-input-available","toolName":"audio_generation","toolCallId":"{{{callId}}}","dynamic":true,"providerExecuted":true,"input":{}}""",
                    $$"""{"type":"tool-output-available","toolCallId":"{{callId}}","dynamic":true,"providerExecuted":true,"output":{{output}}}""",
                    """{"type":"finish"}""") : Sse(
                    $$"""{"type":"response.output_item.done","output_index":0,"item":{{call}}}""", """{"type":"response.completed","response":{}}""");
            }));
            var conversation = new Conversation { Target = ChatTarget.Gateway, Messages = [PortableConversations.TextMessage(Role.user, "Hello")] };
            var reply = new ReplyAccumulator(model, ChatTarget.Gateway, DateTimeOffset.UtcNow);
            await foreach (var _ in Api(http).StreamChatAsync(protocol, model, conversation, token, reply: reply, providerSettings: settings)) { }
            var message = reply.Snapshot(true);
            Check(ChatTranscript.Group(message, false, false) is [ReplyActivity { Pages.Count: 1 } activity]
                && ToolOutputView.From(activity.Pages[0].Output).Audio is [{ MimeType: "audio/wav", Base64: "UklGRg==" }],
                $"{protocol} did not project the provider's audio into playback.");
            conversation.Messages.Add(message);
            conversation = PortableConversations.Parse(PortableConversations.Write(conversation));
            conversation.Messages.Add(PortableConversations.TextMessage(Role.user, "Again"));
            await foreach (var _ in Api(http).StreamChatAsync(protocol, model, conversation, token, providerSettings: settings)) { }
            Check(count == 2, $"{protocol} did not complete the audio replay turn.");
        }
    }

    private static async Task VerifyNativeMetricsAsync(CatalogItem model, CancellationToken token)
    {
        using var http = new HttpClient(new FakeHandler((request, _) => Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/v1/responses" => Sse(
                """{"type":"response.output_text.delta","delta":"Hi"}""",
                """{"type":"response.completed","response":{"usage":{"input_tokens":5,"output_tokens":2},"metadata":{"gateway":{"cost":0.125,"ttft":0.25,"tps":8}}}}"""),
            "/v1/messages" => Sse(
                """{"type":"message_start","message":{"usage":{"input_tokens":5},"metadata":{"gateway":{"ttft":0.25}}}}""",
                """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Hi"}}""",
                """{"type":"message_delta","usage":{"output_tokens":2},"metadata":{"gateway":{"tps":8,"ttft":"bad"}}}""",
                """{"type":"message_stop","metadata":{"gateway":{"cost":-1,"tps":null}}}"""),
            "/v1/chat/completions" => Sse(
                """{"choices":[{"delta":{"content":"Hi"}}]}""",
                """{"choices":[{"finish_reason":"stop","delta":{}}],"metadata":{"gateway":{"ttft":0.25}}}""",
                """{"choices":[],"usage":{"prompt_tokens":5,"completion_tokens":2,"total_tokens":7,"cost":1},"metadata":{"gateway":{"cost":0,"tps":8}}}""",
                "[DONE]"),
            "/api/chat" => Sse("""{"type":"text-delta","delta":"Hi"}""", """{"type":"finish"}"""),
            _ => throw new InvalidOperationException("Unexpected route in metrics fixture.")
        })));
        var chat = new Conversation();
        var turns = new (ChatProtocol Protocol, ReplyUsage Expected)[]
        {
            (ChatProtocol.Responses, new(5, 2, 7, 0.125, 0.25, 8)),
            (ChatProtocol.Messages, new(5, 2, 7, null, 0.25, 8)),
            (ChatProtocol.ChatCompletions, new(5, 2, 7, 0, 0.25, 8)),
            (ChatProtocol.ApiChat, new(null, null, null, null, null, null))
        };
        foreach (var (protocol, expected) in turns)
        {
            chat.Messages.Add(PortableConversations.TextMessage(Role.user, "Hi"));
            var accumulator = new ReplyAccumulator(model, ChatTarget.Gateway, DateTimeOffset.UtcNow);
            await foreach (var _ in Api(http).StreamChatAsync(protocol, model, chat, token, reply: accumulator)) { }
            var reply = accumulator.Snapshot(true);
            Check(PortableConversations.Text(reply) == "Hi" && ReplyUsage.From(reply) == expected, $"{protocol} missed native metrics or changed reply text.");
            chat.Messages.Add(reply);
        }

        var dir = Directory.CreateTempSubdirectory("streaik-chat-metrics-");
        try
        {
            var state = new LocalState(dir.FullName);
            state.Save("fixture", chat);
            var restored = state.History("fixture").Single();
            Check(restored.Messages.Where(message => message.Role == Role.assistant).Select(ReplyUsage.From)
                .SequenceEqual(turns.Select(turn => turn.Expected)), "Switching routes or reopening history lost per-reply metrics.");
        }
        finally { dir.Delete(recursive: true); }
    }

    private static async Task VerifyPreferencesAndReplayAsync(CatalogItem model, CancellationToken token)
    {
        var dir = Directory.CreateTempSubdirectory("streaik-chat-activity-");
        try
        {
            File.WriteAllText(Path.Combine(dir.FullName, "settings.json"), """{"theme":"Dark","toolOutput":{"links":false}}""");
            var localState = new LocalState(dir.FullName);
            var settings = localState.ReadPreferences();
            Check(settings.Theme == "Dark" && settings.ShowMessageTokens && settings.ShowContextSize && settings.ShowProviderLogo
                && settings.ShareSystemContext && settings.ShareUserContext && settings.Dictate == DictationMode.Windows && !settings.ShowDecisions && !settings.ShowMetrics && settings.ToolOutput.Text
                && !settings.ToolOutput.Links && !settings.ToolOutput.Images && !settings.ToolOutput.Audio && !settings.ToolOutput.Video && !settings.ToolOutput.Documents,
                "Existing settings must inherit all missing web defaults.");
            settings.ShowMetrics = true;
            settings.ShareSystemContext = false;
            settings.ToolOutput.Text = false;
            localState.Save(settings);
            var restored = localState.ReadPreferences();
            Check(restored.ShowMetrics && !restored.ShareSystemContext && restored.ShareUserContext && !restored.ToolOutput.Text, "Chat preferences did not round-trip.");

            var local = LocalPlugins.Enabled(["local-charts"]);
            foreach (var protocol in new[] { ChatProtocol.ApiChat, ChatProtocol.ChatCompletions })
            {
                var part = new ToolInvocationPart { Type = "dynamic-tool", ToolName = local.Single().Name, ToolCallId = "existing", State = "output-available",
                    Input = Parse("{}"), Output = Parse(MixedOutput), Approval = new() { Id = "approval", Approved = true } };
                var chat = new Conversation { Messages = [PortableConversations.TextMessage(Role.user, "Weather?"), new UIMessage
                {
                    Id = "trusted", Role = Role.assistant, Metadata = new() { ["model"] = model.Id, ["streaikWindowsToolProtocol"] = protocol.Path() }, Parts = [part]
                }] };
                using var http = new HttpClient(new FakeHandler(async (request, ct) =>
                {
                    var body = await request.Content!.ReadAsStringAsync(ct);
                    foreach (var category in new[] { "Link", "Text", "Image", "Document" })
                        Check(body.Contains($"{category} content omitted by user settings."), "Tool output was not filtered on replay.");
                    Check(body.Contains("structuredContent") && !body.Contains("Y2l0eSxtbQ==") && !body.Contains("Weather today"), "Replay keeps structured data but should remove disabled and duplicate blocks.");
                    using var json = JsonDocument.Parse(body);
                    if (protocol == ChatProtocol.ChatCompletions)
                        Check(json.RootElement.GetProperty("stream_options").GetProperty("include_usage").GetBoolean(),
                            "Native requests with local tools must also ask for final usage.");
                    return Sse(protocol == ChatProtocol.ApiChat ? """{"type":"finish"}""" : "[DONE]");
                }));
                var ctx = new LocalToolContext([model], localState, "fixture", chat.Id);
                await foreach (var _ in Api(http).StreamChatAsync(protocol, model, chat, token, tools: local, toolContext: ctx, toolOutput: restored.ToolOutput)) { }
                Check(((JsonElement)part.Output).GetRawText() == MixedOutput && chat.Messages.Count == 2,
                    "Filtering modified the original local result or ran tools from history.");
            }
        }
        finally { dir.Delete(recursive: true); }
    }

    private static JsonElement Parse(string value) => JsonSerializer.Deserialize<JsonElement>(value);
    private static StreaikApi Api(HttpClient http) => new(http, new Uri("https://fixture.invalid/"), (_, _, _) => ValueTask.CompletedTask);
    private static HttpResponseMessage Sse(params string[] frames) => new(HttpStatusCode.OK)
    { Content = new StringContent(string.Concat(frames.Select(frame => $"data: {frame}\n\n")), Encoding.UTF8, "text/event-stream") };

    private static void Check(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }
}

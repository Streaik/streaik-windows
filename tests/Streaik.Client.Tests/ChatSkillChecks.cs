using System.Text.Json;
using Streaik.Client;
using Streaik.Vercel.Models;

internal static class ChatSkillChecks
{
    private const string CentralId = "anthropic/skill_digest";
    private const string PathInBundle = "references/guide.md";
    private const string RemoteInstructions = "Apply the central instructions.";
    private const string RemoteGuide = "Central guide text.";
    private static readonly CatalogItem Model = new("openai/test", "Test", null, ["openai"], "language");
    private static readonly CentralSkill Central = new(CentralId, "digest", "Prepare a digest.", "1", "1");

    internal static async Task RunAsync(CancellationToken ct)
    {
        var dir = Directory.CreateTempSubdirectory("streaik-chat-skills-");
        try
        {
            var state = new LocalState(dir.FullName);
            var draft = new SkillDraft("local-digest", "Local description.", "Local instructions must not be in the initial prompt.", "", "", "",
                [new(PathInBundle, "Local guide"u8.ToArray())]);
            var local = state.ChangeSkills("profile", items => LocalSkills.SaveVersion(items, draft)).Single();
            Check(local.Enabled, "Newly authored skill must start enabled.");
            var legacy = JsonSerializer.Deserialize<LocalSkill>(JsonSerializer.Serialize(new { local.Id, local.DefaultVersion, local.Versions }))!;
            Check(!legacy.Enabled, "Existing skill without an enablement field must start disabled.");
            var library = state.ChangeSkills("profile", items => LocalSkills.Import(items, [draft with { Name = "imported-digest" }]));
            Check(library.Count == 2 && !library.Single(item => item.Id != local.Id).Enabled, "Imported skills must start disabled.");
            state.ChangeSkills("profile", items => LocalSkills.SetEnabled(items, local.Id, false));
            state.ChangeSkills("profile", items => LocalSkills.SaveVersion(items, draft with { Instructions = "A new version" }, local.Id));
            Check(!state.ReadSkills("profile").Single(item => item.Id == local.Id).Enabled, "Version edits must preserve enablement.");
            state.SaveChatSkillPreferences("profile", "gateway", new(SkillExecution.Hosted, [CentralId, CentralId, "invalid"]));
            var stored = state.ReadChatSkillPreferences("profile", "gateway");
            Check(stored.Execution == SkillExecution.Hosted && stored.SelectedIds().SequenceEqual([CentralId])
                && state.ReadChatSkillPreferences("profile", "other").Execution == SkillExecution.Default
                && state.ReadChatSkillPreferences("other", "gateway").SelectedIds().Length == 0, "Skill settings did not persist or were not scoped.");

            var remote = draft with { Name = "digest", Description = Central.Description, Instructions = RemoteInstructions,
                Files = [new(PathInBundle, "Central guide text."u8.ToArray())] };
            var inline = await OpenAIShellSkills.InlineLocalAsync(remote, ct);
            var archive = Convert.FromBase64String((string)inline["source"]!["data"]!);
            await DiscoverAsync(state, local, archive, ct);
            foreach (var protocol in Enum.GetValues<ChatProtocol>())
            {
                await ClientAsync(state, protocol, [local, library.Single(item => item.Id != local.Id)], archive, ct);
                await HostedAsync(protocol, local, ChatTarget.Gateway, ChatToolChoice.Automatic, ct);
            }
            await HostedAsync(ChatProtocol.ApiChat, local, ChatTarget.Agents, ChatToolChoice.Automatic, ct);
            await HostedAsync(ChatProtocol.ApiChat, local, ChatTarget.Gateway, ChatToolChoice.None, ct);
        }
        finally { dir.Delete(recursive: true); }
    }

    private static async Task DiscoverAsync(LocalState state, LocalSkill local, byte[] archive, CancellationToken ct)
    {
        var posts = 0;
        var listings = 0;
        var downloads = 0;
        var approvals = 0;
        var conversation = Chat(ChatTarget.Gateway);
        var context = new LocalToolContext([Model], state, "profile", conversation.Id, (_, _) => Task.FromResult(false));
        const ChatProtocol protocol = ChatProtocol.ApiChat;
        using var http = new HttpClient(new FakeHandler(async (request, token) =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/v1/skills")
            {
                Check(approvals == 1 && downloads == 0, "Catalog discovery ran before the normal API Chat approval.");
                listings++;
                return new() { Content = new StringContent($$"""{"data":[{"id":"{{CentralId}}","name":"digest","description":"Prepare a digest.","default_version":"1"}],"has_more":false}""") };
            }
            if (request.Method == HttpMethod.Get)
            {
                Check(request.RequestUri!.AbsolutePath == $"/v1/skills/{CentralId}/versions/1/content" && approvals == 2 && listings == 1,
                    "The archive did not use the catalog's ID and version, or ran before activation approval.");
                downloads++;
                var content = new ByteArrayContent(archive);
                content.Headers.ContentType = new("application/zip");
                return new() { Content = content };
            }
            var body = await request.Content!.ReadAsStringAsync(token);
            Check(body.Contains("activate_skill") && body.Contains(ChatSkillTurn.ActivateDiscovered), "Configured and catalog skills did not coexist.");
            switch (++posts)
            {
                case 1:
                    Check(listings == 0 && !body.Contains(CentralId), "Discovery was eager or leaked the catalog into the initial prompt.");
                    return LocalToolChecks.Sse(LocalToolChecks.Call(protocol, ChatSkillTurn.Discover, "{}"));
                case 2:
                    Check(body.Contains(CentralId) && !body.Contains(RemoteInstructions) && downloads == 0, "Discovery should replay metadata only.");
                    return LocalToolChecks.Sse(LocalToolChecks.Call(protocol, ChatSkillTurn.ActivateDiscovered, JsonSerializer.Serialize(new { skill_id = CentralId }), callId: "activate"));
                case 3:
                    Check(body.Contains(RemoteInstructions) && downloads == 1, "Activated skill instructions did not reach the model.");
                    return LocalToolChecks.Sse(LocalToolChecks.Call(protocol, ChatSkillTurn.ReadDiscovered, JsonSerializer.Serialize(new { skill_id = CentralId, path = PathInBundle }), callId: "read"));
                default:
                    Check(body.Contains(RemoteGuide) && downloads == 1, "Activated skill resources were not reused.");
                    return LocalToolChecks.Sse(LocalToolChecks.Final(protocol));
            }
        }));
        var api = new StreaikApi(http, new("https://gateway.example.test/"), (_, _, _) => ValueTask.CompletedTask);
        var skills = ChatSkillTurn.Create(SkillExecution.Client, [local], [], api, discover: true);
        await foreach (var _ in api.StreamChatAsync(protocol, Model, conversation, ct, toolContext: context, skills: skills,
            approveTool: (_, _) => { approvals++; return Task.FromResult(true); })) { }
        Check((posts, approvals, listings, downloads) == (4, 3, 1, 1), "Skill Discovery did not complete its normal approval and execution rounds.");

        var hosted = new ChatMcpTurn(ChatTarget.Gateway, protocol, new() { SkillDiscovery = new(true, true, "anthropic/decide") }, []);
        var descriptor = hosted.HostedPreview.Single();
        Check(descriptor.GetProperty("type").GetString() == "skill_discovery" && hosted.SearchProviders.SequenceEqual(["anthropic"]),
            "The gateway descriptor and ranking-model credential were not included for hosted discovery.");
    }

    private static async Task ClientAsync(LocalState state, ChatProtocol protocol, IReadOnlyList<LocalSkill> local, byte[] archive, CancellationToken ct)
    {
        var conversation = Chat(ChatTarget.Gateway);
        var context = new LocalToolContext([Model], state, "profile", conversation.Id, (_, _) => Task.FromResult(false));
        var posts = 0;
        var downloads = 0;
        var approvals = 0;
        var id = $"local:{local[0].Id}";
        const string marker = "Local instructions must not be in the initial prompt.";
        var expected = $$"""{"skills":[{"name":"local-digest","skill_id":"{{id}}","description":"Local description."},{"name":"digest","skill_id":"{{CentralId}}","description":"Prepare a digest."}]}""";
        using var http = new HttpClient(new FakeHandler(async (request, token) =>
        {
            if (request.Method == HttpMethod.Get)
            {
                Check(request.RequestUri!.AbsolutePath == $"/v1/skills/{CentralId}/content" && posts == 1
                    && (protocol != ChatProtocol.ApiChat || approvals == 1), "The central archive was fetched before activation or approval.");
                downloads++;
                var content = new ByteArrayContent(archive);
                content.Headers.ContentType = new("application/zip");
                return new() { Content = content };
            }
            var bodyText = await request.Content!.ReadAsStringAsync(token);
            using var document = JsonDocument.Parse(bodyText);
            var body = document.RootElement;
            var firstSystem = protocol switch
            {
                ChatProtocol.ApiChat => body.GetProperty("messages")[0].GetProperty("parts")[0].GetProperty("text"),
                ChatProtocol.Messages => body.GetProperty("system")[0].GetProperty("text"),
                ChatProtocol.Responses => body.GetProperty("input")[0].GetProperty("content"),
                _ => body.GetProperty("messages")[0].GetProperty("content")
            };
            Check(firstSystem.GetString() == expected && !bodyText.Contains(marker) && !bodyText.Contains("imported-digest"), "The skill catalog leaked or changed shape.");
            AssertClientTools(body.GetProperty("tools"), protocol);
            switch (++posts)
            {
                case 1:
                    Check(!bodyText.Contains(RemoteInstructions) && !bodyText.Contains(RemoteGuide) && downloads == 0,
                        "The first request sent bundled data instead of metadata.");
                    return LocalToolChecks.Sse(LocalToolChecks.Call(protocol, ChatSkillTurn.Activate, JsonSerializer.Serialize(new { skill_id = CentralId })));
                case 2:
                    Check(bodyText.Contains(RemoteInstructions) && bodyText.Contains("resourcePaths") && downloads == 1,
                        "Activation did not continue with the web result.");
                    return LocalToolChecks.Sse(LocalToolChecks.Call(protocol, ChatSkillTurn.ReadResource,
                        JsonSerializer.Serialize(new { skill_id = CentralId, path = PathInBundle }), callId: "call_resource"));
                default:
                    Check(bodyText.Contains(RemoteGuide) && bodyText.Contains("skillResource") && downloads == 1,
                        "Resource reading did not reuse the activated archive or return the expected result.");
                    return LocalToolChecks.Sse(LocalToolChecks.Final(protocol));
            }
        }));
        var api = new StreaikApi(http, new("https://gateway.example.test/"), (_, access, _) =>
        {
            Check(access.Operation != ApiOperation.Skill || access.Provider == "anthropic", "The skill request did not scope its credentials.");
            return ValueTask.CompletedTask;
        });
        var skills = ChatSkillTurn.Create(protocol == ChatProtocol.ApiChat ? SkillExecution.Default : SkillExecution.Client, local, [Central], api);
        await foreach (var _ in api.StreamChatAsync(protocol, Model, conversation, ct, toolContext: context, skills: skills,
            approveTool: (_, _) => { approvals++; return Task.FromResult(true); })) { }
        Check(posts == 3 && downloads == 1 && approvals == (protocol == ChatProtocol.ApiChat ? 2 : 0), "Unexpected skill rounds, downloads, or approvals.");
    }

    private static void AssertClientTools(JsonElement tools, ChatProtocol protocol)
    {
        Check(tools.GetArrayLength() == 2, "Only the two web skill definitions should be declared.");
        var activate = protocol == ChatProtocol.ChatCompletions ? tools[0].GetProperty("function") : tools[0];
        var read = protocol == ChatProtocol.ChatCompletions ? tools[1].GetProperty("function") : tools[1];
        Check(activate.GetProperty("name").GetString() == ChatSkillTurn.Activate && read.GetProperty("name").GetString() == ChatSkillTurn.ReadResource,
            "The web skill tool names or order changed.");
        var schema = protocol switch { ChatProtocol.ApiChat => "inputSchema", ChatProtocol.Messages => "input_schema", _ => "parameters" };
        using var activateExpected = JsonDocument.Parse("""{"type":"object","properties":{"skill_id":{"type":"string","description":"Exact skill ID from the system context or search_skills."}},"required":["skill_id"]}""");
        using var readExpected = JsonDocument.Parse("""
            {"type":"object","properties":{"skill_id":{"type":"string","description":"Exact enabled skill ID that owns the resource. Reuse the skill_id passed to activate_skill."},"path":{"type":"string","description":"Relative path within the skill directory, for example references/REFERENCE.md or scripts/run.py."}},"required":["skill_id","path"]}
            """);
        Check(JsonElement.DeepEquals(activate.GetProperty(schema), activateExpected.RootElement)
            && JsonElement.DeepEquals(read.GetProperty(schema), readExpected.RootElement), "The web skill schemas changed.");
    }

    private static async Task HostedAsync(ChatProtocol protocol, LocalSkill local, ChatTarget target, ChatToolChoice choice, CancellationToken ct)
    {
        var sendSkills = target == ChatTarget.Gateway && choice == ChatToolChoice.Automatic;
        var sent = 0;
        using var http = new HttpClient(new FakeHandler(async (request, token) =>
        {
            Check(request.Method == HttpMethod.Post, "Hosted mode must not download central skill content on the client.");
            sent++;
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var payload = body.RootElement;
            var messages = payload.GetProperty(protocol == ChatProtocol.Responses ? "input" : "messages");
            Check(!messages.GetRawText().Contains(local.Current.Draft.Name) && !messages.GetRawText().Contains(CentralId),
                "Hosted selections should not be sent in the system prompt.");
            if (!sendSkills)
            {
                Check(!payload.TryGetProperty("tools", out var tools) || tools.GetArrayLength() == 0, "An unsupported route declared skills.");
                return LocalToolChecks.Sse(LocalToolChecks.Final(protocol));
            }
            var descriptor = payload.GetProperty("tools").EnumerateArray().Single();
            if (protocol == ChatProtocol.ChatCompletions) descriptor = descriptor.GetProperty("function");
            Check(descriptor.GetProperty("name").GetString() == "skills", "Hosted mode should use the gateway descriptor only.");
            var entries = protocol switch
            {
                ChatProtocol.Responses => descriptor.GetProperty("skills"),
                ChatProtocol.ApiChat => descriptor.GetProperty("inputSchema").GetProperty("skills").GetProperty("skills"),
                ChatProtocol.Messages => descriptor.GetProperty("input_schema").GetProperty("skills").GetProperty("skills"),
                _ => descriptor.GetProperty("parameters").GetProperty("skills").GetProperty("skills")
            };
            Check(entries.GetArrayLength() == 2 && entries[0].GetProperty("type").GetString() == "inline"
                && entries[1].GetProperty("type").GetString() == "skill_reference" && entries[1].GetProperty("skill_id").GetString() == CentralId,
                "Hosted skill entries do not match the web contract.");
            var source = entries[0].GetProperty("source");
            Check(source.GetProperty("type").GetString() == "base64" && source.GetProperty("media_type").GetString() == "application/zip", "Incorrect hosted ZIP format.");
            using var archive = new MemoryStream(source.GetProperty("data").GetBytesFromBase64());
            var parsed = await SkillImport.ReadAsync(archive, "skill.zip", LocalSkills.BundleLimit, token);
            Check(parsed.Drafts.Single().Instructions == local.Current.Draft.Instructions, "Hosted mode did not send the selected skill version.");
            return LocalToolChecks.Sse(LocalToolChecks.Final(protocol));
        }));
        var api = new StreaikApi(http, new("https://gateway.example.test/"), (_, access, _) =>
        {
            Check(sendSkills ? access.SkillProviders?.SequenceEqual(["anthropic"]) == true : access.SkillProviders is null,
                "Skill provider authentication was missing or sent to the wrong route.");
            return ValueTask.CompletedTask;
        });
        var skills = ChatSkillTurn.Create(SkillExecution.Hosted, [local], [Central], api);
        await foreach (var _ in api.StreamChatAsync(protocol, Model, Chat(target), ct, toolChoice: choice, skills: skills)) { }
        Check(sent == 1, "Hosted execution should not require a client continuation.");
    }

    private static Conversation Chat(ChatTarget target) => new() { Target = target, Model = Model.Id,
        Messages = [PortableConversations.TextMessage(Role.user, "Prepare a digest.")] };

    private static void Check(bool test, string message) { if (!test) throw new InvalidOperationException("Chat Skills: " + message); }
}

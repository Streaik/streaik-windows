using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Client;
using Streaik.Vercel.Models;
using Streaik.Windows;

await ConversationRunChecks.RunAsync();
if (args is ["--conversation-runs"]) return;

if (args is ["--verify-exchange", var inputPath, var outputPath, var newOutputPath])
{
    var imported = PortableConversations.Parse(File.ReadAllText(inputPath));
    File.WriteAllText(outputPath, PortableConversations.Write(imported));
    var created = await DirectMetricsChecks.ResponsesAsync(CancellationToken.None);
    created.Name = "Windows example";
    created.Pinned = true;
    created.Updated = DateTimeOffset.UtcNow;
    File.WriteAllText(newOutputPath, PortableConversations.Write(created));
    return;
}

if (args is ["--provider-forms"])
{
    ProviderFormSchemas.AssertSelection();
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
    await ProviderElicitationChecks.ReplayProviderSessionsAsync(timeout.Token);
    await ChatProviderChecks.RunAsync(validateForms: true);
    await ImageChecks.RunAsync(timeout.Token, validateForms: true);
    await RealtimeTranscriptionChecks.RunAsync(timeout.Token, validateForms: true);
    Console.WriteLine("Provider form output matches the catalog schemas.");
    return;
}

if (args is ["--fourhz"])
{
    await FourHzChecks.RunAsync();
    Console.WriteLine("4Hz voice and transcription checks passed.");
    return;
}

if (args is ["--realtime-chat"])
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    BreadTranscriptionChecks.Run();
    await RealtimeChatChecks.RunAsync(timeout.Token);
    await OpenAIRealtimeChatChecks.RunAsync(timeout.Token);
    await OmnioChatChecks.RunAsync(timeout.Token);
    await TelenowChatChecks.RunAsync(timeout.Token);
    await Db60ChatChecks.RunAsync(timeout.Token);
    await SuisseSpeechAirCapsChecks.RunAsync(timeout.Token);
    await PlotWeaverChecks.RunAsync(timeout.Token);
    await GeminiLiveInteractionChecks.RunAsync(timeout.Token);
    await FourHzChecks.RunAsync();
    Console.WriteLine("Realtime chat checks passed.");
    return;
}

if (args is ["--speech"])
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    await SpeechChecks.RunAsync(timeout.Token);
    await RealtimeSpeechChecks.RunAsync(timeout.Token);
    await AgentVoiceChecks.RunAsync(timeout.Token);
    Console.WriteLine("Speech checks passed.");
    return;
}

if (args is ["--transcription"])
{
    await FourHzChecks.RunAsync();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    await TranscriptionChecks.RunAsync(timeout.Token);
    await RealtimeTranscriptionChecks.RunAsync(timeout.Token);
    BreadTranscriptionChecks.Run();
    await SpeechallTranscriptionChecks.RunAsync(timeout.Token);
    await DictationChecks.RunAsync(timeout.Token);
    Console.WriteLine("Transcription checks passed.");
    return;
}

using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
var token = deadline.Token;
EntraConfigurationChecks.Run();
LocalizationChecks.Run();
UsageChecks.Run();
await ContentStorageChecks.RunAsync(token);
await RealtimeChatChecks.RunAsync(token);
await OpenAIRealtimeChatChecks.RunAsync(token);
await OmnioChatChecks.RunAsync(token);
await TelenowChatChecks.RunAsync(token);
await Db60ChatChecks.RunAsync(token);
await SuisseSpeechAirCapsChecks.RunAsync(token);
await PlotWeaverChecks.RunAsync(token);
await GeminiLiveInteractionChecks.RunAsync(token);
await AgentPluginPackageChecks.RunAsync(token);
await CatalogExportChecks.RunAsync(token);
await ChatConfigurationSaveChecks.RunAsync(token);
await DocumentLibraryChecks.RunAsync(token);
await ChatParityChecks.RunAsync(token);
var model = new CatalogItem("echo/test", "Fixture", null, ["echo"], "language");
var firstReply = Reply("**Hello** from the previous model", "openai/previous", "openai", "done");
var secondReply = Reply("Stopped partway", "anthropic/new", "anthropic", "streaming");
var conversation = new Conversation { Model = model.Id,
    Messages = [PortableConversations.TextMessage(Role.user, "Hello"), firstReply, PortableConversations.TextMessage(Role.user, "Again"), secondReply] };
var identity = RequestUserIdentity.FromEntra(" Taylor Smith ", " taylor@example.test ", "different@example.test", "local-id", "home-id");
var timezone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Amsterdam");
var instant = new DateTimeOffset(2026, 12, 1, 23, 4, 5, 6, TimeSpan.Zero);
var timedUser = PortableConversations.TextMessage(Role.user, "Hello", timestamp: instant);
var timedReply = new ReplyAccumulator(model, ChatTarget.Gateway, instant).Snapshot(completed: false);
var timedConversation = PortableConversations.Parse(PortableConversations.Write(new Conversation { Messages = [timedUser, timedReply] }));
Check(ChatMessageTime.Read(timedUser) == instant && ChatMessageTime.Read(timedReply) == instant
    && timedConversation.Messages.All(message => ChatMessageTime.Read(message) == instant),
    "Relative timestamps must use the same metadata for live messages and reopened history.");
Check(ChatMessageTime.Read(PortableConversations.TextMessage(Role.user, "Imported")) is null,
    "Older messages must not receive an invented timestamp.");
var importedMetadata = new Dictionary<string, object> { ["timestamp"] = JsonSerializer.SerializeToElement("2026-12-02T00:04:05.006+01:00") };
var importedTime = new UIMessage { Id = "imported", Role = Role.user, Parts = [], Metadata = importedMetadata };
Check(ChatMessageTime.Read(importedTime) == instant, "An imported timestamp with an offset did not resolve to the original instant.");
importedMetadata["timestamp"] = "12:30";
Check(ChatMessageTime.Read(importedTime) is null, "Invalid metadata must not be interpreted as today's date.");
foreach (var (age, expected) in new (TimeSpan, string)[]
{
    (TimeSpan.FromMinutes(-1), "Just now"), (TimeSpan.FromSeconds(59), "Just now"),
    (TimeSpan.FromMinutes(1), "1 min ago"), (TimeSpan.FromMinutes(59), "59 min ago"),
    (TimeSpan.FromHours(1), "1 hr ago"), (TimeSpan.FromHours(23), "23 hr ago"),
    (TimeSpan.FromDays(1), "1 day ago"), (TimeSpan.FromDays(2), "2 days ago"),
    (TimeSpan.FromDays(7), "1 week ago"), (TimeSpan.FromDays(30), "1 month ago"), (TimeSpan.FromDays(365), "1 year ago")
}) Check(ChatMessageTime.Relative(instant, instant + age) == expected, $"Incorrect relative timestamp for age {age}.");
var context = RequestContext.Capture("Streaik", "nl", true, identity, timezone);
const string systemJson = """{"systemInformation":{"appName":"Streaik","timezone":"Europe/Amsterdam"}}""";
const string userJson = """{"preferredLanguage":"nl","darkMode":true,"name":"Taylor Smith","email":"taylor@example.test","id":"local-id"}""";
Check(context.SystemText() == systemJson && context.UserText() == userJson, "Incorrect system/user context with Entra ID.");
Check(RequestUserIdentity.FromEntra(null, null, " taylor@example.test ", "local-id", "home-id") == new RequestUserIdentity(null, "taylor@example.test", "local-id")
    && RequestUserIdentity.FromEntra("Taylor", null, "not-an-email", "local-id", "home-id") == new RequestUserIdentity("Taylor", null, "local-id")
    && RequestUserIdentity.FromEntra(null, " ", "not-an-email", "local-id", "home-id") == new RequestUserIdentity(null, null, "local-id")
    && RequestUserIdentity.FromEntra(null, null, null, " ", " home-id ") == new RequestUserIdentity(null, null, "home-id"),
    "Entra name, email or account ID fallback differs from Web.");
var fresh = RequestContext.Capture("Streaik", "en", false, null, timezone);
Check(fresh.UserText() == """{"preferredLanguage":"en","darkMode":false}"""
    && fresh.SystemText() == systemJson, "Anonymous fields or stable system metadata differ from Web.");

var providers = ProviderDirectory.All;
Check(providers.Count >= 700 && providers.Select(provider => provider.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() == providers.Count,
    "The embedded directory is incomplete or has duplicate IDs.");
Check(ProviderDirectory.SourceManifestSha256.Length == 64 && ProviderDirectory.SourceManifestSha256.All(Uri.IsHexDigit)
    && ProviderDirectory.Search("").Count == providers.Count, "The bundled directory has no provenance or truncates offline browsing.");
Check(ProviderDirectory.Search("  OPENAI  ").Any(provider => provider.Id == "openai" && provider.Name == "OpenAI")
    && ProviderDirectory.Search("Fireworks AI").Any(provider => provider.Id == "fireworks")
    && ProviderDirectory.Search("does-not-exist-fixture").Count == 0, "Offline provider search failed.");
Check(ProviderDirectory.Find("decisionsapi")?.PublicLink("homepage") is { Host: "decisions-api.dev" }
    && ProviderDirectory.Find("decisionapi") is null, "The directory must only include the canonical DecisionsAPI entry.");
Check(ProviderDirectory.Find("opencodeconsole") is { Name: "OpenCode Console", ApiBaseUrl: null }
    && ProviderDirectory.Find("opencodego") is { Name: "OpenCode Go", ApiBaseUrl: null }
    && ProviderDirectory.Find("opencode" + "zen") is null, "OpenCode must use the canonical Console and Go Gateway entries.");
Check(new[] { "span-01", "span-01-lite", "span-01-lite:free" }
    .All(model => !ChatDecisions.SupportsChoice($"decisionsapi/respan/{model}"))
    && ChatDecisions.SupportsChoice("decisionsapi/respan/span-02"), "Only DecisionsAPI Span-01 variants are predicate-only.");
var openAi = ProviderDirectory.Find("openai")!;
Check(openAi.FaviconUri() is { Host: "t0.gstatic.com", Scheme: "https", AbsolutePath: "/faviconV2" }
    && (openAi with { HomepageOrigin = "https://example.test/path?dummy=private#anchor" }).FaviconUri()!.Query.Contains("url=https%3A%2F%2Fexample.test%2F&", StringComparison.Ordinal)
    && (openAi with { HomepageOrigin = "https://user:password@example.test" }).FaviconUri() is null,
    "Favicons must use Google and only pass the public homepage origin.");
Check(openAi.PublicLink("homepage") is { Scheme: "https", Host: "openai.com" }
    && openAi.PublicLink("docs") is { Scheme: "https" }
    && openAi.PublicLink("not-listed") is null, "The directory must include available provider links without inventing missing ones.");
var linkFixture = openAi with { Urls = new Dictionary<string, string>
{
    ["docs"] = "https://example.test/docs?view=api#start", ["homepage"] = "http://example.test",
    ["pricing"] = "https://user:password@example.test", ["console"] = "/console"
} };
Check(linkFixture.PublicLink("docs")?.AbsoluteUri == "https://example.test/docs?view=api#start"
    && linkFixture.PublicLink("homepage") is null && linkFixture.PublicLink("pricing") is null && linkFixture.PublicLink("console") is null,
    "Provider links must preserve full HTTPS URLs and reject HTTP, credentials, and relative links.");
Check(ReplyIdentity.ProviderId(ChatTarget.Gateway, model) == "echo"
    && ReplyIdentity.ProviderId(ChatTarget.Agents, model with { Providers = [] }) is null
    && ReplyIdentity.ProviderId(ChatTarget.Agents, model with { Providers = ["echo", "openai"] }) is null,
    "A reply used the wrong provider or guessed the provider of an agent.");
Check(ReplyIdentity.DisplayModelId(ChatTarget.Gateway, "OpenAI/org/model", "openai", true) == "org/model"
    && ReplyIdentity.DisplayModelId(ChatTarget.Gateway, "OpenAI/org/model", "openai", false) == "OpenAI/org/model"
    && ReplyIdentity.DisplayModelId(ChatTarget.Gateway, "router/org/model", "openai", true) == "router/org/model"
    && ReplyIdentity.DisplayModelId(ChatTarget.Agents, "openai/agent-name", "openai", true) == "openai/agent-name"
    && ReplyIdentity.DisplayModelId(ChatTarget.Gateway, null, null, false) is null, "Reply header fallback or prefix handling failed.");
var routedModel = new CatalogItem("fireworks/accounts/team/model", "fireworks/accounts/team/model", null, ["openai"], "language");
Check(ModelPickerPresentation.Label(routedModel with { Name = " Model Display Name " }) == "Model Display Name"
    && ModelPickerPresentation.Label(routedModel) == "accounts/team/model"
    && ModelPickerPresentation.Label(routedModel with { Name = "  " }) == "accounts/team/model"
    && ModelPickerPresentation.Label(routedModel with { Id = "unqualified", Name = "" }) == "unqualified"
    && routedModel.Id == "fireworks/accounts/team/model", "Picker labels must not change routing IDs or strip nested ID segments.");
Check(ModelPickerPresentation.ProviderLabel(ModelPickerPresentation.ProviderId(routedModel)) == "Fireworks AI"
    && ModelPickerPresentation.ProviderLabel(ModelPickerPresentation.ProviderId(routedModel with { Id = "unqualified" })) == "OpenAI"
    && ModelPickerPresentation.ProviderLabel(ModelPickerPresentation.ProviderId(routedModel with { Id = "custom/model" })) == "custom"
    && ModelPickerPresentation.ProviderId(routedModel with { Id = "unqualified", Providers = ["openai", "fireworks"] }) is null,
    "The picker did not resolve the gateway provider or a sensible fallback.");
var tagged = model with { Tags = ["realtime"] };
var image = model with { Type = "image" };
var explicitRealtime = model with { Type = "realtime" };
var unknown = model with { Type = null };
Check(ModelCapabilities.Tabs([unknown, image, tagged, explicitRealtime]).Select(tab => tab.Key)
    .SequenceEqual(new[] { "all", "agent", "voice", "language", "image", "realtime", "other" })
    && ModelCapabilities.Tabs([]).Select(tab => tab.Key).SequenceEqual(new[] { "all", "agent", "voice", "realtime" }),
    "Model tabs must follow web capability order and keep tag filters discoverable.");
Check(ModelCapabilities.Matches(tagged, "all") && ModelCapabilities.Matches(tagged, "language")
    && ModelCapabilities.Matches(tagged, "realtime") && ModelCapabilities.Matches(explicitRealtime, "realtime")
    && !ModelCapabilities.Matches(image, "realtime") && ModelCapabilities.Matches(unknown, "other"),
    "Model capability filtering did not handle realtime tags or unknown types.");
var voicePreset = model with { Type = "speech", Tags = ["voice", "voice"] };
var voiceAgent = model with { Type = "audio", Tags = ["Agent", "voice", "realtime"] };
Check(new[] { model, voicePreset, voiceAgent, voicePreset with { Tags = [] } }.Count(item => ModelCapabilities.Matches(item, "voice")) == 1
    && new[] { model, voicePreset, voiceAgent }.Count(item => ModelCapabilities.Matches(item, "agent")) == 1
    && ModelCapabilities.Matches(voicePreset, "speech") && ModelCapabilities.Matches(voicePreset, "all")
    && ModelCapabilities.Matches(voiceAgent, "audio") && ModelCapabilities.Matches(voiceAgent, "realtime"),
    "Voice must match only tagged speech entries; Agent and other memberships must not depend on the Voice filter.");
var openAiGroups = ModelCapabilities.ProviderGroups("OPENAI", [
    tagged with { Id = "openai/chat", Tags = ["Realtime", "agent", "voice"] }, tagged with { Id = "openai/chat" },
    image with { Id = "openai/chat" }, unknown with { Id = "openai/unknown" },
    routedModel with { Type = "transcription" }
]);
Check(openAiGroups.Select(group => group.Key).SequenceEqual(new[] { "language", "image", "realtime", "other" })
    && openAiGroups.All(group => group.Models.Length == 1)
    && openAiGroups[2].Models[0].Id == "openai/chat"
    && ModelCapabilities.ProviderGroups("anthropic", [routedModel]).Length == 0,
    "Provider detail tabs must isolate ownership, deduplicate model/type entries, and only show populated capabilities.");

const string cursor = "echo/demo + &value";
using (var http = new HttpClient(new FakeHandler((request, _) =>
{
    Check(request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath == "/prefix/v1/skills"
        && request.Headers.Contains("X-Echo-Key"), "Skill listing did not reuse authenticated gateway catalog access.");
    var payload = request.RequestUri!.Query switch
    {
        "?limit=50" => """{"data":[{"id":"echo/demo + &value","name":"Demo","description":"Full description","default_version":"3","latest_version":"4"},{"id":"echo/demo + &value"}],"has_more":true,"last_id":"echo/demo + &value"}""",
        "?limit=50&after=echo%2Fdemo%20%2B%20%26value" => """{"data":[{"id":"echo/another","default_version":null}],"has_more":false,"last_id":"echo/another"}""",
        "?limit=50&after=repeat" => """{"data":[{"id":"repeat"}],"has_more":true,"last_id":"repeat"}""",
        _ => throw new InvalidOperationException("Wrong skills pagination query.")
    };
    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload, Encoding.UTF8, "application/json") });
})))
{
    var api = new StreaikApi(http, new Uri("https://test.invalid/prefix/"), (request, access, _) =>
    {
        Check(access.Operation == ApiOperation.Catalog, "Skills must use the catalog credential scope.");
        request.Headers.Add("X-Echo-Key", "fixture");
        return ValueTask.CompletedTask;
    });
    var page = await api.ListSkillsAsync(null, token);
    Check(page.NextCursor == cursor && page.Skills.Single() == new CentralSkill(cursor, "Demo", "Full description", "3", "4"),
        "The first page lost metadata, duplicated an ID, or failed to return the next cursor.");
    var next = await api.ListSkillsAsync(page.NextCursor, token);
    Check(next.NextCursor is null && next.Skills.Single() == new CentralSkill("echo/another", "echo/another", "", null, null),
        "The final skill page did not stop pagination or fall back to the ID for missing names.");
    await ThrowsAsync<ClientFailure>(() => api.ListSkillsAsync("repeat", token), "A nonadvancing skill cursor should be rejected.");
}

var fixture = new Dictionary<ChatProtocol, (string Delta, string Finish)>
{
    [ChatProtocol.ApiChat] = ("""{"type":"text-delta","delta":"Hi"}""", """{"type":"finish"}"""),
    [ChatProtocol.Responses] = ("""{"type":"response.output_text.delta","delta":"Hi"}""", """{"type":"response.completed"}"""),
    [ChatProtocol.Messages] = ("""{"type":"content_block_delta","delta":{"type":"text_delta","text":"Hi"}}""", """{"type":"message_stop"}"""),
    [ChatProtocol.ChatCompletions] = ("""{"choices":[{"delta":{"content":"Hi"}}]}""", "[DONE]")
};

foreach (var (protocol, frames) in fixture)
foreach (var target in new[] { ChatTarget.Gateway, ChatTarget.Agents })
foreach (var toolChoice in Enum.GetValues<ChatToolChoice>())
foreach (var (shareSystem, shareUser) in new[] { (true, true), (false, true), (true, false), (false, false) })
{
    var chat = new Conversation { Id = conversation.Id, Model = model.Id, Target = target, Messages = conversation.Messages };
    var captured = RequestContext.Capture("Streaik", "nl", true, identity, timezone,
        shareSystemContext: shareSystem, shareUserContext: shareUser);
    var expectedBlocks = new[] { shareSystem ? systemJson : null, shareUser ? userJson : null }.OfType<string>().ToArray();
    using var http = new HttpClient(new FakeHandler(async (request, ct) =>
    {
        Check(request.RequestUri?.AbsolutePath == "/prefix/" + protocol.Path(), "Protocol path or prefix lost.");
        Check(request.Headers.Contains("X-Echo-Key"), "Operation auth was not applied.");
        using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
        var body = json.RootElement;
        Check(body.GetProperty("model").GetString() == model.Id, "Wrong model.");
        if (target == ChatTarget.Gateway && protocol == ChatProtocol.ChatCompletions)
            Check(body.GetProperty("stream_options").GetProperty("include_usage").GetBoolean(), "Chat Completions did not request final usage.");
        else Check(!body.TryGetProperty("stream_options", out _), "Usage options leaked into other chat routes.");
        var choiceKey = protocol == ChatProtocol.ApiChat ? "toolChoice" : "tool_choice";
        if (target == ChatTarget.Gateway && toolChoice == ChatToolChoice.None)
        {
            var choice = body.GetProperty(choiceKey);
            Check((protocol == ChatProtocol.Messages ? choice.GetProperty("type") : choice).GetString() == "none",
                $"{protocol} did not serialize None in its native format.");
        }
        else Check(!body.TryGetProperty(choiceKey, out _), $"{protocol} overrode automatic or hosted tool choice.");
        var turns = body.GetProperty(protocol == ChatProtocol.Responses ? "input" : "messages");
        var firstTurn = 0;
        if (target == ChatTarget.Gateway && expectedBlocks.Length > 0)
        {
            var blocks = protocol switch
            {
                ChatProtocol.ApiChat => turns[0].GetProperty("parts").EnumerateArray().Select(part => part.GetProperty("text").GetString()),
                ChatProtocol.Messages => body.GetProperty("system").EnumerateArray().Select(part => part.GetProperty("text").GetString()),
                _ => turns.EnumerateArray().Take(expectedBlocks.Length).Select(turn => turn.GetProperty("content").GetString())
            };
            Check(blocks.SequenceEqual(expectedBlocks), $"{protocol} did not send only the enabled context blocks in order.");
            firstTurn = protocol switch { ChatProtocol.ApiChat => 1, ChatProtocol.Messages => 0, _ => expectedBlocks.Length };
            Check(turns.EnumerateArray().Take(firstTurn).All(turn => turn.GetProperty("role").GetString() == "system"),
                $"{protocol} did not put context before user/assistant history.");
            if (protocol == ChatProtocol.ApiChat)
                Check(turns[0].GetProperty("id").GetString() == "streaik-request-context"
                    && turns[firstTurn].GetProperty("id").GetString() == chat.Messages[0].Id, "API Chat context or turn IDs changed.");
        }
        else Check(!body.TryGetProperty("system", out _) && !body.GetRawText().Contains("taylor@example.test", StringComparison.Ordinal),
            $"{protocol} sent disabled context or leaked local context to hosted Agents.");

        var content = protocol == ChatProtocol.ApiChat ? turns[firstTurn].GetProperty("parts")[0].GetProperty("text") : turns[firstTurn].GetProperty("content");
        Check(turns.GetArrayLength() == firstTurn + chat.Messages.Count && content.GetString() == "Hello"
            && turns[firstTurn].GetProperty("role").GetString() == "user", "Invalid request history.");
        var reply = turns[firstTurn + 1];
        var replyText = protocol == ChatProtocol.ApiChat ? reply.GetProperty("parts")[0].GetProperty("text") : reply.GetProperty("content");
        Check(replyText.GetString() == PortableConversations.Text(firstReply) && reply.GetProperty("role").GetString() == "assistant"
            && !reply.TryGetProperty("metadata", out _) && !reply.TryGetProperty("modelId", out _) && !turns[firstTurn + 3].TryGetProperty("isPartial", out _),
            "Reply presentation metadata leaked into the request or original Markdown was changed.");
        return Sse($": keepalive\r\n\r\ndata: {frames.Delta}\r\n\r\ndata: {frames.Finish}\r\n\r\n");
    }));
    Check(await TextAsync(Api(http), protocol, model, chat, token, captured, toolChoice) == "Hi", $"{protocol} failed to stream for {target}.");
}
Check(conversation.Messages.Count == 4 && conversation.Messages.All(turn => turn.Role != Role.system), "Request context was added to saved history.");
await AttachmentChecks.RunAsync(token);
SciSpaceChecks.Run();
await LocalToolChecks.RunAsync();
await WindowsLocalToolChecks.RunAsync();
if (OperatingSystem.IsWindows()) await WindowsNativeToolChecks.RunAsync();
await EditorChecks.RunAsync();
await MemoryChecks.RunAsync();
await ToolApprovalChecks.RunAsync();
await ChatProviderChecks.RunAsync();
await ChatReasoningChecks.RunAsync(token);
await DirectChatChecks.RunAsync(token);
await DirectMetricsChecks.RunAsync(token);
await ChatActivityChecks.RunAsync(model, token);
ComposerChecks.Run();
ModelPickerChecks.Run();
CatalogFavoriteChecks.Run();
await ImageChecks.RunAsync(token);
await VideoChecks.RunAsync(token);
await SpeechChecks.RunAsync(token);
await RealtimeSpeechChecks.RunAsync(token);
await AgentVoiceChecks.RunAsync(token);
await TranscriptionChecks.RunAsync(token);
await TranscriptionSplitChecks.RunAsync(token);
await RealtimeTranscriptionChecks.RunAsync(token);
await FourHzChecks.RunAsync();
BreadTranscriptionChecks.Run();
await SpeechallTranscriptionChecks.RunAsync(token);
await DictationChecks.RunAsync(token);
AgentLaunchChecks.Run();
AgentProviderOptionsChecks.Run();
await AgentImportChecks.RunAsync(token);
await AgentChatChecks.RunAsync(token);
await ChatRetryChecks.RunAsync(token);
await DecisionChecks.RunAsync(token);
await SkillImportChecks.RunAsync(token);
await ChatSkillChecks.RunAsync(token);
await McpChecks.RunAsync(token);
await ChatMcpChecks.RunAsync(token);
await ProviderElicitationChecks.RunAsync(token);
await ProviderElicitationChecks.ReplayProviderSessionsAsync(token);

using (var http = new HttpClient(new FakeHandler((request, _) =>
{
    Check(request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath == "/prefix/v1/models/team%2Fagent%2525",
        "Hosted agent details did not preserve the endpoint prefix and escaped ID.");
    Check(request.Content is null && request.RequestUri?.Query == "", "Agent details should be a read-only catalog request.");
    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
    {
        Content = new StringContent("""{"id":"team/agent%25","owned_by":"Team","agent":{"instructions":"Be concise"}}""", Encoding.UTF8, "application/json")
    });
})))
{
    var detail = await Api(http).AgentDetailsAsync("team/agent%25", token);
    Check(detail.GetProperty("agent").GetProperty("instructions").GetString() == "Be concise",
        "The published hosted agent definition was not returned.");
}

var definition = JsonSerializer.Deserialize<AppAgentDefinition>("""
    {"name":"Fixture","description":"Example","instructions":"Be concise","tags":["writing"],"models":[{"id":"echo/test","options":{"temperature":0}}]}
    """, PortableConversations.Json)!.ToJson();
Check(definition.GetProperty("tags")[0].GetString() == "writing" && definition.GetProperty("models")[0].GetProperty("options").GetProperty("temperature").GetInt32() == 0,
    "The bundled definition lost extra metadata or provider-native model options.");

await ThrowsAsync<ClientFailure>(() => FailureAsync(Sse("data: {\"type\":\"error\",\"errorText\":\"sensitive\"}\n\n")), "An SSE error was not surfaced.");
await ThrowsAsync<ClientFailure>(() => FailureAsync(Sse("data: {\"type\":\"text-delta\",\"delta\":\"partial\"}\n\n")), "Truncated stream not flagged.");
await ThrowsAsync<ClientFailure>(() => FailureAsync(Sse("data: [DONE]\n\n")), "A bare Vercel sentinel must not finish a truncated stream.");
await ThrowsAsync<ClientFailure>(() => FailureAsync(new HttpResponseMessage(HttpStatusCode.Unauthorized)), "Unauthorized response not rejected.");
using (var cancel = new CancellationTokenSource())
using (var http = new HttpClient(new FakeHandler(async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return Sse(""); })))
{
    var pending = TextAsync(Api(http), ChatProtocol.ApiChat, model, conversation, cancel.Token);
    cancel.Cancel();
    await ThrowsAsync<OperationCanceledException>(() => pending, "Cancellation did not propagate.");
}

using (var http = new HttpClient(new FakeHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
{
    Content = new StringContent("""{"data":[{"id":"echo/test","name":"Fixture","type":"language","owned_by":"Fixture Team","tags":["realtime"],"context_window":64000,"max_tokens":4096},{"id":"echo/test","type":"language"},{"id":"echo/test","type":"speech"},{"bad":true}]}""", Encoding.UTF8, "application/json")
}))))
{
    var entries = await Api(http).CatalogAsync(token);
    var originals = CatalogExport.ModelRows(entries).ToArray();
    Check(originals.Length == 3 && originals[0].GetProperty("context_window").GetInt32() == 64000,
        "Original model rows were merged or renamed for export.");
    Check(entries.Count == 2 && entries.Single(item => item.Type == "speech").Id == model.Id,
        "The same provider-qualified ID can appear under more than one catalog type.");
    var entry = entries.Single(item => item.Type == "language");
    Check(entry.Id == model.Id && entry.OwnedBy == "Fixture Team" && entry.Tags.SequenceEqual(new[] { "realtime" })
        && entry.ContextWindow == 64000 && entry.MaxTokens == 4096,
        "Catalog projection or optional card metadata failed.");
}

using (var http = new HttpClient(new FakeHandler((_, _) => Task.FromResult(Sse(string.Concat(new[]
{
    """{"type":"start","messageId":"service-id","messageMetadata":{"extra":42}}""",
    """{"type":"start-step"}""",
    """{"type":"reasoning-delta","id":"reason","delta":"Reason"}""",
    """{"type":"text-delta","id":"first","delta":"Before"}""",
    """{"type":"tool-input-available","toolCallId":"call","toolName":"lookup","input":{"x":1}}""",
    """{"type":"tool-output-available","toolCallId":"call","output":{"x":2}}""",
    """{"type":"text-delta","id":"second","delta":"After"}""",
    """{"type":"source-url","url":"https://example.test/reference","sourceId":"s"}""",
    """{"type":"data-future","data":{"new":true}}""",
    """{"type":"file","mediaType":"text/plain","url":"data:text/plain,hi"}""",
    """{"type":"finish","finishReason":"stop"}"""
}.Select(data => $"data: {data}\n\n")))))))
{
    var assembler = new ReplyAccumulator(model, ChatTarget.Gateway, instant);
    await foreach (var _ in Api(http).StreamChatAsync(ChatProtocol.ApiChat, model, conversation, token, reply: assembler)) { }
    var message = assembler.Snapshot(true);
    Check(message.Id == "service-id" && message.Parts.Select(part => part.Type).SequenceEqual(
        new[] { "step-start", "reasoning", "text", "tool-lookup", "text", "source-url", "data-future", "file" })
        && PortableConversations.Text(message) == "Before\n\nAfter" && PortableConversations.PartState(message.Parts[3]) == "output-available"
        && ((JsonElement)message.Metadata!["extra"]).GetInt32() == 42, "The stream was flattened instead of preserving ordered Vercel parts.");
}

using var sampleStream = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "app-agents.json"));
var samples = AppAgentCatalog.Read(sampleStream);
Check(samples.Roles.Length == samples.Defaults.Length && samples.Roles.Any(role => role.Id == "structured-output")
    && samples.Roles.Count(role => role.RunsOnWindows) == 11
    && samples.Roles.Single(role => role.Id == AppAgentRole.Video).RunsOnWindows
    && samples.Roles.Single(role => role.Id == AppAgentRole.Speech).RunsOnWindows
    && samples.Roles.Single(role => role.Id == AppAgentRole.Transcription).RunsOnWindows
    && samples.Resolve(AppAgentRole.SkillDiscovery, new Dictionary<string, AppAgentChoice>())?.Definition.Name == "SkillDiscoveryAgent"
    && samples.Resolve(AppAgentRole.Welcome, new Dictionary<string, AppAgentChoice>())?.Definition.Name == "WelcomeMessageAgent"
    && samples.Defaults.Single(a => a.Id == "chat").Definition.Extra!.ContainsKey("speech"), "The Windows sample catalog lost web defaults or extension fields.");
var bundledChat = samples.Defaults.Single(a => a.Id == AppAgentRole.Chat).Definition;
var bundledIds = bundledChat.ConfiguredModels.Select(model => model.Id).ToArray();
Check(bundledIds.Length == 3 && bundledIds.Distinct(StringComparer.Ordinal).Count() == bundledIds.Length,
    "The bundled Chat agent should configure three models with unique IDs.");
var inheritedChatOptions = ChatProviderSettings.WithAgentDefaults(bundledChat, new Dictionary<string, JsonObject>(), bundledIds);
var inheritedCache = inheritedChatOptions.GetValueOrDefault("openai")?["prompt_cache_options"];
Check(new ChatMcpSettings().WithAgentDefaults(bundledChat).DateTime is { Enabled: true, Hosted: false }
    && (string?)inheritedCache?["mode"] == "implicit"
    && (string?)inheritedCache?["ttl"] == "30m"
    && ChatProviderSettings.Prepare(ChatTarget.Gateway, ChatProtocol.ApiChat, bundledIds[0], inheritedChatOptions) is not null
    && ChatProviderSettings.Prepare(ChatTarget.Gateway, ChatProtocol.Messages, bundledIds[0], inheritedChatOptions) is null,
    "The bundled Chat defaults are missing or ignored their route.");
Check(ChatProviderSettings.WithAgentDefaults(bundledChat, new Dictionary<string, JsonObject>(), [bundledIds[0], "openai/unconfigured"]).Count == 0,
    "Hosted selection inherited options for an unconfigured candidate.");
using var customStream = new MemoryStream(Encoding.UTF8.GetBytes("""
    {"defaults":[{"id":"custom","definition":{"name":"Custom welcome","description":"Fixture","instructions":"Be brief","models":[{"id":"missing"},{"id":"echo/test","type":"decision"},{"id":"echo/test"}]}}],
    "roles":[{"id":"welcome-message","label":"Welcome","defaultAgentId":"custom"},{"id":"future","label":"Future workflow","defaultAgentId":"custom"}]}
    """));
var custom = AppAgentCatalog.Read(customStream);
var customWelcome = custom.Resolve(AppAgentRole.Welcome, new Dictionary<string, AppAgentChoice>())!;
Check(customWelcome.Key == "sample:custom" && AppAgentCatalog.PickModel(customWelcome, [model]) == model && !custom.Roles[1].RunsOnWindows,
    "An alternate host catalog could not supply a default, add a role, or fall back to a compatible model.");
using (var http = new HttpClient(new FakeHandler(async (request, ct) =>
{
    using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
    var messages = payload.RootElement.GetProperty("messages");
    Check(messages.GetArrayLength() == 2 && messages[0].GetProperty("parts")[0].GetProperty("text").GetString()!.StartsWith("Be brief", StringComparison.Ordinal)
        && messages[1].GetProperty("parts")[0].GetProperty("text").GetString() == "Welcome fixture", "App agent did not use its selected definition in a separate request.");
    return Sse("data: {\"type\":\"text-delta\",\"delta\":\"Hello there\"}\n\ndata: {\"type\":\"finish\",\"finishReason\":\"stop\"}\n\n");
})))
    Check(await AppAgentText.RunAsync(AppAgentRole.Welcome, customWelcome, Api(http), model, fresh, "Welcome fixture", token) == "Hello there",
        "Welcome agent did not return valid UI text.");

using (var http = new HttpClient(new FakeHandler((_, _) => Task.FromResult(Sse(
    "data: {\"type\":\"text-delta\",\"delta\":\"A title that has far too many words\"}\n\ndata: {\"type\":\"finish\"}\n\n")))))
    Check(await AppAgentText.RunAsync(AppAgentRole.ConversationName, customWelcome, Api(http), model, fresh, "Opening message", token) is null,
        "The naming agent accepted an invalid title instead of falling back.");

var directory = Directory.CreateTempSubdirectory("streaik-tests-");
try
{
    var state = new LocalState(directory.FullName);
    var portableChat = AgentFields.ToDefinition(JsonNode.Parse("""
        {"name":"Custom Chat","description":"Fixture","instructions":"Chat",
         "model":{"id":"anthropic/fixture","providerMetadata":{"temperature":0}},
         "tools":[{"type":"resource_read","execution":"client"},
                  {"type":"resource_search","execution":"server","require_approval":"always"}]}
        """)!.AsObject());
    const string defaultsProfile = "app-agent-defaults";
    state.SaveChatMcpSettings(defaultsProfile, new ChatMcpSettings { FormElicitation = false });
    var stored = state.ReadChatMcpSettings(defaultsProfile);
    Check(stored.WithAgentDefaults(bundledChat).DateTime.Enabled && !stored.DateTime.Enabled
        && stored.WithAgentDefaults(portableChat).ResourceRead.Allows("client")
        && stored.WithAgentDefaults(portableChat).ResourceSearch is { Hosted: true, RequireApproval: "always" },
        "An unrelated saved setting blocked inherited built-in tools or changed their approval.");
    state.SaveChatMcpSettings(defaultsProfile, stored with { DateTime = new(false), ResourceRead = new(false) });
    stored = state.ReadChatMcpSettings(defaultsProfile);
    Check(!stored.WithAgentDefaults(bundledChat).DateTime.Enabled && !stored.WithAgentDefaults(portableChat).ResourceRead.Enabled,
        "An explicit off value failed to survive persistence.");
    var native = ChatProviderSettings.WithAgentDefaults(portableChat, state.ReadChatProviderSettings(defaultsProfile), ["anthropic/fixture"]);
    Check((int?)native["anthropic"]["temperature"] == 0 && state.ReadChatProviderSettings(defaultsProfile).Count == 0,
        "Native options must inherit without changing stored preferences.");
    state.SaveChatProviderSettings(defaultsProfile, new() { ["anthropic"] = new() });
    native = ChatProviderSettings.WithAgentDefaults(portableChat, state.ReadChatProviderSettings(defaultsProfile), ["anthropic/fixture"]);
    Check(native.TryGetValue("anthropic", out var cleared) && cleared.Count == 0, "An empty provider override did not survive a reload.");
    var settingsPath = Path.Combine(directory.FullName, "settings.json");
    File.WriteAllText(settingsPath, """{"theme":"Dark","enterToSend":false,"chatDelayMilliseconds":40}""");
    var legacy = state.ReadPreferences();
    Check(legacy.Theme == "Dark" && legacy.ToolChoice == ChatToolChoice.Automatic, "Legacy settings lost the theme or did not default to Automatic.");
    Check(legacy.ChatBackgroundOpacity == 25, "Legacy settings did not get the default chat background opacity.");
    Check(legacy.ToolPolicy.MaxToolCalls is null && legacy.ToolPolicy.StopTools.Length == 0, "Legacy settings enabled a tool policy.");
    state.Save(legacy);
    var persisted = File.ReadAllText(settingsPath);
    Check(!persisted.Contains("enterToSend", StringComparison.Ordinal) && !persisted.Contains("chatDelayMilliseconds", StringComparison.Ordinal),
        "Removed preferences were written back.");
    var changed = new Preferences { UseBundledRuntimes = false, PinnedPages = ["models"], GatewayProtocol = ChatProtocol.Responses, ToolChoice = ChatToolChoice.None };
    changed.ToolPolicy = new() { MaxToolCalls = 3, StopTools = [" finish ", "finish", ""] };
    state.Save(changed);
    var preferences = state.ReadPreferences();
    Check(!preferences.UseBundledRuntimes && preferences.PinnedPages.Contains("models") && preferences.GatewayProtocol == ChatProtocol.Responses
        && preferences.ToolChoice == ChatToolChoice.None,
        "Persisted settings did not round trip.");
    Check(preferences.ToolPolicy.MaxToolCalls == 3 && preferences.ToolPolicy.StopTools.SequenceEqual(new[] { "finish" }),
        "Tool policy was not restored and normalized.");
    foreach (var (value, expected) in new[] { (-1, 0), (0, 0), (60, 60), (101, 100) })
    {
        preferences.ChatBackgroundOpacity = value;
        state.Save(preferences);
        Check(state.ReadPreferences().ChatBackgroundOpacity == expected, "Chat background opacity was not restored and clamped.");
    }
    state.Save("BYOK", conversation);
    var reloaded = state.History("BYOK", "hello").Single();
    Check(reloaded.Id == conversation.Id && state.History("entra-other").Count == 0, "History isolation or search failed.");
    Check(reloaded.Model == model.Id && JsonElement.DeepEquals(JsonSerializer.SerializeToElement(reloaded.Messages[1], PortableConversations.Json),
        JsonSerializer.SerializeToElement(firstReply, PortableConversations.Json))
        && PortableConversations.PartState(reloaded.Messages[3].Parts.Single()) == "streaming",
        "Model identity, partial status or raw text failed to round-trip in a mixed-model history.");
    state.Delete("BYOK", conversation.Id);
    Check(state.History("BYOK").Count == 0, "History deletion failed.");
    var historyPartition = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("BYOK")));
    var legacyId = Guid.NewGuid();
    var legacyPath = Path.Combine(directory.FullName, "history", historyPartition, $"{legacyId:N}.json");
    File.WriteAllText(legacyPath, $$"""
        {"id":"{{legacyId:D}}","updated":"{{instant:O}}","pinned":true,"target":1,"model":"openai/current","title":"Old question",
         "messages":[{"role":"user","content":"Old question"},{"role":"assistant","content":"Old answer","isPartial":true}]}
        """);
    var migrated = state.History("BYOK").Single();
    var oldReply = migrated.Messages[1];
    Check(migrated.Id == legacyId.ToString() && migrated.Pinned && migrated.Updated == instant && migrated.Target == ChatTarget.Agents
        && oldReply.Id == $"{legacyId:D}-1" && PortableConversations.Text(oldReply) == "Old answer"
        && PortableConversations.PartState(oldReply.Parts.Single()) == "streaming" && PortableConversations.Parse(File.ReadAllText(legacyPath)).Id == migrated.Id,
        "Legacy history or interrupted reply did not migrate in place.");
    var portable = PortableConversations.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "web-conversation.json")));
    using (var http = new HttpClient(new FakeHandler(async (request, ct) =>
    {
        var body = await request.Content!.ReadAsStringAsync(ct);
        Check(!body.Contains("toolCallId", StringComparison.Ordinal), "Imported tool history must remain display-only.");
        return Sse("data: {\"type\":\"finish\",\"finishReason\":\"stop\"}\n\n");
    }))) await TextAsync(Api(http), ChatProtocol.ApiChat, model, portable, token);
    Check(state.Add("BYOK", portable) && !state.Add("BYOK", portable) && state.Add("other", portable)
        && state.Find("BYOK", portable.Id)?.Name == "Web conversation" && state.History("BYOK").Count == 2,
        "Portable IDs, non-overwriting import, or profile scope failed.");
    state.Delete("BYOK", portable.Id);
    Check(state.Find("BYOK", portable.Id) is null && state.Find("other", portable.Id) is not null, "Deleting an imported ID escaped its profile.");
    state.SaveAgentChoices("BYOK", new() { [AppAgentRole.Welcome] = new(false, "sample:custom"), [AppAgentRole.Chat] = new(true, "sample:missing") });
    var choices = new LocalState(directory.FullName).ReadAgentChoices("BYOK");
    Check(custom.Resolve(AppAgentRole.Welcome, choices) is null && choices[AppAgentRole.Welcome].AgentKey == "sample:custom"
        && samples.Resolve(AppAgentRole.Chat, choices) is null && state.ReadAgentChoices("other").Count == 0,
        "Disabled/missing assignments or profile isolation did not survive restart.");
    var original = JsonNode.Parse("""
        {"name":"Local fixture","description":"Local description","instructions":"Initial instructions",
         "model":{"id":"fixture/chat","providerMetadata":{"legacy":true}},
         "models":[{"id":"fixture/chat","providerMetadata":{"future_option":123}},{"id":"fixture/other"}],
         "speech":{"future_speech":{"mode":"fixture"}},"owned_by":"Local Team","tags":["release notes","new"],
         "mcpClient":{"capabilities":{"elicitation":{},"otherCapability":{}},"policy":{"readOnlyHint":true}},
         "tools":[{"type":"future_tool","config":{"key":42}},{"type":"tool_search","execution":"client","model":"fixture/decision"},{"type":"resource_search"}]}
        """)!.AsObject();
    var edited = AgentFields.Read(AgentFields.ToDefinition(original));
    edited["instructions"] = "Edited instructions";
    AgentFields.SetModels(edited, AgentFields.Models(edited).Reverse().ToArray());
    var local = state.ChangeAgentLibrary("BYOK", library => library.Save(custom, null, AgentFields.ToDefinition(edited)))
        .Apply(custom).Defaults.Single(agent => agent.IsLocal);
    var bundled = state.ChangeAgentLibrary("BYOK", library => library.Save(custom, customWelcome,
        customWelcome.Definition with { Name = "Attempted rename", Instructions = "Local override" }));
    state.SaveAgentChoices("BYOK", new() { [AppAgentRole.Welcome] = new(AgentKey: local.Key) });
    var restarted = new LocalState(directory.FullName);
    var library = restarted.ReadAgentLibrary("BYOK");
    var effective = library.Apply(custom);
    var savedLocal = effective.Resolve(AppAgentRole.Welcome, restarted.ReadAgentChoices("BYOK"))!;
    var savedData = AgentFields.Read(savedLocal.Definition);
    Check(savedLocal.Key == local.Key && savedLocal.Definition.Instructions == "Edited instructions"
        && savedLocal.Definition.ConfiguredModels.Select(model => model.Id).SequenceEqual(["fixture/other", "fixture/chat"])
        && JsonNode.DeepEquals(savedData["model"], original["model"])
        && JsonNode.DeepEquals(savedData["models"]?[1], original["models"]?[0])
        && AgentFields.Owner(savedLocal.Definition) == "Local Team" && AgentFields.Tags(savedLocal.Definition).SequenceEqual(["release notes", "new"])
        && !savedData.ContainsKey("mcpClient")
        && JsonNode.DeepEquals(savedData["speech"], original["speech"]) && JsonNode.DeepEquals(savedData["tools"], original["tools"]),
        "Restart must preserve agent identity, owner, tags, search settings, and unrelated fields, without re-advertising empty elicitation.");
    foreach (var mode in new[] { "form", "url" })
    {
        var elicitation = new JsonObject { [mode] = new JsonObject() };
        var capabilities = new JsonObject { ["elicitation"] = elicitation };
        var data = new JsonObject { ["mcpClient"] = new JsonObject { ["capabilities"] = capabilities, ["policy"] = new JsonObject { ["readOnlyHint"] = true } }, ["tools"] = JsonNode.Parse("""
          [{"type":"mcp","execution":"client","allowed_tools":["preview"]},{"type":"mcp","execution":"server"},{"type":"mcp","execution":"provider"},
           {"type":"mcp","capabilities":{}},{"type":"mcp","async":true}]
          """) };
        AgentFields.MigrateMcpClient(data);
        var tools = data["tools"]!.AsArray();
        Check(!data.ContainsKey("mcpClient") && AgentFields.SupportsForm(tools[0]?["capabilities"]) == (mode == "form")
            && AgentFields.SupportsForm(tools[1]?["capabilities"]) == (mode == "form") && tools.Skip(2).All(tool => !AgentFields.SupportsForm(tool?["capabilities"]))
            && tools.All(tool => tool?["allowed_tools"]?["read_only"]?.GetValue<bool>() == true)
            && tools[0]?["allowed_tools"]?["tool_names"]?[0]?.GetValue<string>() == "preview",
            "Move legacy read-only to every MCP server, and migrate only eligible form capabilities.");
    }
    var overridden = effective.Resolve(AppAgentRole.Welcome, new Dictionary<string, AppAgentChoice>())!;
    Check(overridden.IsOverride && overridden.Key == customWelcome.Key && overridden.Definition.Name == customWelcome.Definition.Name
        && overridden.Definition.Instructions == "Local override" && bundled.Local.Count == 1 && restarted.ReadAgentLibrary("other").Local.Count == 0,
        "Overrides must protect bundled identity and stay isolated to the profile.");
    var renamed = restarted.ChangeAgentLibrary("BYOK", current => current.Save(custom, savedLocal, savedLocal.Definition with { Name = "Renamed" }));
    Check(renamed.Apply(custom).Resolve(AppAgentRole.Welcome, restarted.ReadAgentChoices("BYOK")) is { Definition.Name: "Renamed" } current
        && current.Key == local.Key, "Renaming must not break existing agent assignments.");
    AgentFields.SetModels(savedData, []);
    Check(AgentFields.Models(savedData).Length == 0, "Removing the last model must not restore an obsolete legacy model.");
    var libraryFile = Directory.GetFiles(Path.Combine(directory.FullName, "agent-library")).Single();
    File.WriteAllText(libraryFile, "{}");
    try
    {
        restarted.ChangeAgentLibrary("BYOK", _ => AppAgentLibrary.Empty);
        throw new InvalidOperationException("An unreadable agent library could be overwritten.");
    }
    catch (ClientFailure) { Check(File.ReadAllText(libraryFile) == "{}", "An unreadable agent library was modified."); }

    var draft = new SkillDraft(" weekly-digest ", "Summarize notes for the week.", "# Instructions\nSummarize the notes.",
        "MIT", "", "Read", [new("references/example.bin", [0, 255, 15])]);
    var first = state.ChangeSkills("BYOK", skills => LocalSkills.SaveVersion(skills, draft)).Single();
    var second = state.ChangeSkills("BYOK", skills => LocalSkills.SaveVersion(skills,
        draft with { Name = "weekly-summary", Instructions = "# Revised", Files = [] }, first.Id)).Single();
    var restored = new LocalState(directory.FullName).ReadSkills("BYOK").Single();
    Check(first.Id == second.Id && restored.Id == first.Id && restored.DefaultVersion == 2 && restored.Current.Draft.Instructions == "# Revised"
        && restored.Versions[0].Draft.Name == "weekly-digest" && restored.Versions[0].Draft.Files.Single().Data.SequenceEqual(new byte[] { 0, 255, 15 })
        && !restored.Current.Draft.Files.Any() && state.ReadSkills("other").Count == 0,
        "Skill edits must create a new default version without changing the earlier bundle or leaking across profiles.");
    Check(state.ChangeSkills("BYOK", skills => LocalSkills.SetDefault(skills, first.Id, 1)).Single().Current.Draft.Name == "weekly-digest",
        "An older skill version could not be made default.");
    Throws<ClientFailure>(() => state.ChangeSkills("BYOK", skills => LocalSkills.SaveVersion(skills, draft)), "Skill names must be unique.");
    Throws<ClientFailure>(() => LocalSkills.SaveVersion([], draft with { Name = "Capital--name" }), "An invalid skill name was allowed.");
    Throws<ClientFailure>(() => LocalSkills.SaveVersion([], draft with { Description = " " }), "A skill must have a description.");
    Throws<ClientFailure>(() => LocalSkills.SaveVersion([], draft with { Instructions = new string('x', LocalSkills.ManifestLimit) }),
        "Oversized skill manifests must be rejected.");
    Throws<ClientFailure>(() => LocalSkills.ValidateResources([new("../outside.md", [])]), "A resource cannot escape the skill folder.");
    Throws<ClientFailure>(() => LocalSkills.ValidateResources([new("refs/skill.md", [])]), "A nested resource cannot be named SKILL.md.");
    Throws<ClientFailure>(() => LocalSkills.ValidateResources([new("ref", []), new("REF/example.md", [])]),
        "Resource paths cannot be both a file and a folder, even with different case.");
    Throws<ClientFailure>(() => LocalSkills.ValidateResources([new("ref.md", []), new("REF.md", [])]), "Duplicate resource paths must be rejected.");
    var another = state.ChangeSkills("other", skills => LocalSkills.SaveVersion(skills, draft)).Single();
    state.ChangeSkills("BYOK", skills => LocalSkills.Delete(skills, first.Id));
    Check(state.ReadSkills("BYOK").Count == 0 && state.ReadSkills("other").Single().Id == another.Id,
        "Skill deletion must remove all versions without touching other accounts.");
    var damagedPath = Path.Combine(directory.FullName, "skills", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("damage"))) + ".json");
    File.WriteAllText(damagedPath, "{invalid");
    Throws<ClientFailure>(() => state.ChangeSkills("damage", skills => LocalSkills.SaveVersion(skills, draft)), "An unreadable library must not be overwritten.");
    Check(File.ReadAllText(damagedPath) == "{invalid", "An attempted write damaged the existing library.");
    CheckRoutes(state);
    if (OperatingSystem.IsWindows())
    {
        var keys = new ProviderKeys(directory.FullName);
        keys.Set("echo", "fake-test-credential");
        Check(keys.TryGet("echo", out var secret) && secret == "fake-test-credential", "Protected key retrieval failed.");
        Check(!File.ReadAllText(Path.Combine(directory.FullName, "provider-keys.dpapi")).Contains(secret!), "Credential stored as plaintext.");
        keys.Set("echo", null);
        Check(!keys.TryGet("echo", out _), "Protected key deletion failed.");
        using var edition = new Edition(directory.FullName, preferences);
        await edition.StartAsync(token);
        Check(edition.Routes.Enabled == InferenceRoute.Direct && edition.Gateway is null && edition.Agents is null,
            "Legacy runtime opt-out must not start hosted clients.");

        preferences.BundleRuntime = BundleRuntimeSource.Hosted;
        state.Save(preferences);
        var saved = state.ReadPreferences();
        Check(saved.ResolveBundleRuntime(true) == BundleRuntimeSource.Hosted && saved.ResolveBundleRuntime(false) == BundleRuntimeSource.Off,
            "Hosted must persist and must not fall back to Local when hosted endpoints are removed.");
        await edition.StartAsync(token);
        Check(edition.OffersAgents && edition.Agents is null, "Hosted connections must wait for a provider key.");
        edition.SetKey("echo", "fake-test-credential");
        await edition.StartAsync(token);
        Check(!edition.OffersGateway && edition.Gateway is null && edition.Agents is not null,
            "An agent-only Hosted configuration must not fall back to a local Gateway.");
        preferences.EnabledBundleRoutes = BundleRoute.Direct | BundleRoute.Cloud;
        await edition.StartAsync(token);
        Check(!edition.OffersAgents && edition.Agents is null && edition.AgentDirectory is not null,
            "With Agents execution disabled, a configured and enabled Cloud directory must stay connected.");
        preferences.EnabledBundleRoutes = null;
        preferences.BundleRuntime = BundleRuntimeSource.Off;
        await edition.StartAsync(token);
        Check(edition.Gateway is null && edition.Agents is null, "Switching to Off must clear the hosted clients.");
    }
}
finally { directory.Delete(recursive: true); }

if (args.Length == 1 && OperatingSystem.IsWindows())
{
    using var local = new RuntimePair(Path.GetFullPath(args[0]));
    var (gateway, agentUrl) = await local.StartAsync(token);
    var agents = agentUrl ?? throw new InvalidOperationException("The Agents endpoint was not assigned.");
    Check(gateway.IsLoopback && agents.IsLoopback && gateway.Port != agents.Port, "Runtimes did not get independent loopback endpoints.");
    var gatewayApi = new StreaikApi(local.Client, gateway, (request, _, _) => { request.Headers.Add("X-Echo-Key", "demo"); return ValueTask.CompletedTask; });
    var agentApi = new StreaikApi(local.Client, agents, (_, _, _) => ValueTask.CompletedTask);
    var available = await gatewayApi.CatalogAsync(token);
    Check((await agentApi.CatalogAsync(token)).Count > 0, "Bundled Agents catalog was empty.");
    var echo = available.FirstOrDefault(m => m.Id.StartsWith("echo/", StringComparison.Ordinal))
        ?? throw new InvalidOperationException("This Gateway build does not expose the Echo test model.");
    foreach (var protocol in fixture.Keys)
    {
        var answer = await TextAsync(gatewayApi, protocol, echo, conversation, token, fresh);
        Check(answer.Length > 0, $"Bundled Gateway Echo did not return text using {protocol}.");
    }
    local.Stop();
    bool IsListening() => IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
        .Any(address => address.Port == gateway.Port || address.Port == agents.Port);
    for (var i = 0; i < 40 && IsListening(); i++) await Task.Delay(250, token);
    Check(!IsListening(), "A bundled runtime continued listening after stop.");
    Console.WriteLine("Bundled Gateway and Agents passed readiness, catalogs, four Echo protocols and shutdown.");
}

Console.WriteLine($"Client protocol, cancellation, settings, history, credential, skill library, model capabilities and offline directory tests passed ({providers.Count} providers).");

static void CheckRoutes(LocalState state)
{
    var defaults = new Preferences();
    var bundle = RouteAvailability.Resolve(defaults, true, true, true, true);
    Check(bundle.Enabled == bundle.Configured && bundle.Select(true, false, ChatTarget.Gateway) == InferenceRoute.LocalGateway
        && defaults.GatewayProtocol == ChatProtocol.ApiChat, "Fresh Bundle enables every configured route but defaults to Local Gateway API Chat.");
    Check(bundle.Select(true, true, ChatTarget.Gateway) == InferenceRoute.CloudGateway
        && bundle.Select(true, true, ChatTarget.Agents) == InferenceRoute.CloudAgents, "Cloud source selection must be explicit and independent.");
    Check(bundle.AgentDirectoryRoute == InferenceRoute.CloudAgents
        && bundle.Select(true, false, ChatTarget.Agents) == InferenceRoute.LocalAgents,
        "Cloud must supply the directory even when the Agents execution source is Local.");
    var azure = RouteAvailability.Resolve(new Preferences { EnabledRoutes = InferenceRoute.None }, false, false, true, true);
    Check(azure.Enabled == InferenceRoute.CloudGateway && azure.AgentDirectoryRoute == InferenceRoute.CloudAgents && !azure.CanToggle(InferenceRoute.CloudGateway)
        && azure.CanToggle(InferenceRoute.CloudAgents) && !azure.CanToggle(InferenceRoute.Direct), "Azure always requires Gateway and has no Direct route.");
    var lite = RouteAvailability.Resolve(defaults, false, true, false, false);
    Check(lite.Enabled == InferenceRoute.Direct && lite.Toggle(InferenceRoute.Direct, false) == InferenceRoute.Direct,
        "Direct-only Lite cannot lose its only route.");
    var liteWithAgents = RouteAvailability.Resolve(new Preferences { EnabledRoutes = InferenceRoute.CloudAgents }, false, true, false, true);
    Check(liteWithAgents.Enabled == (InferenceRoute.Direct | InferenceRoute.CloudAgents)
        && !liteWithAgents.CanToggle(InferenceRoute.Direct) && liteWithAgents.CanToggle(InferenceRoute.CloudAgents),
        "Recover an Agents-only profile by enabling Direct; keep Direct locked while Agents remains optional.");
    var liteExecutionOff = RouteAvailability.Resolve(new Preferences { EnabledRoutes = InferenceRoute.Direct }, false, true, false, true);
    Check(liteExecutionOff.AgentDirectoryRoute == InferenceRoute.CloudAgents && liteExecutionOff.Select(false, true, ChatTarget.Agents) == InferenceRoute.None,
        "Disabling Lite's Agents route must not hide its directory.");
    var preferences = new Preferences { EnabledRoutes = InferenceRoute.CloudGateway, PreferCloudGateway = false };
    state.Save(preferences);
    var saved = state.ReadPreferences();
    var cloudOnly = RouteAvailability.Resolve(saved, true, true, true, true);
    Check(cloudOnly.Enabled == InferenceRoute.CloudGateway && !cloudOnly.CanToggle(InferenceRoute.CloudGateway)
        && cloudOnly.Select(true, saved.PreferCloudGateway == true, ChatTarget.Gateway) == InferenceRoute.None,
        "Disabling Local persists but does not select Cloud on the user's behalf.");

    preferences.EnabledRoutes = InferenceRoute.Direct | InferenceRoute.LocalGateway | InferenceRoute.CloudAgents;
    var optedOut = RouteAvailability.Resolve(preferences, true, true, true, true);
    Check(optedOut.AgentDirectoryRoute == InferenceRoute.LocalAgents && !optedOut.Has(InferenceRoute.CloudGateway | InferenceRoute.CloudAgents),
        "Migrating separate Cloud switches must honor a configured Cloud Gateway opt-out.");
    var agentsOnlyCloud = RouteAvailability.Resolve(preferences, true, true, false, true);
    Check(agentsOnlyCloud.AgentDirectoryRoute == InferenceRoute.CloudAgents && agentsOnlyCloud.Has(InferenceRoute.CloudAgents),
        "Without a configured Cloud Gateway, migrate Cloud from the Cloud Agents setting.");

    var settings = BundleRouteAvailability.Resolve(defaults, true, true, true);
    preferences.EnabledBundleRoutes = settings.Toggle(BundleRoute.Agents, false);
    state.Save(preferences);
    saved = state.ReadPreferences();
    var executionOff = RouteAvailability.Resolve(saved, true, true, true, true);
    Check(saved.EnabledBundleRoutes == (BundleRoute.Direct | BundleRoute.Local | BundleRoute.Cloud)
        && executionOff.AgentDirectoryRoute == InferenceRoute.CloudAgents && !executionOff.Has(InferenceRoute.LocalAgents | InferenceRoute.CloudAgents),
        "The saved Agents switch disables both execution routes but preserves Cloud discovery.");
    var noCloudAgent = RouteAvailability.Resolve(saved, true, true, true, false);
    Check(noCloudAgent.AgentDirectoryRoute == InferenceRoute.LocalAgents && !noCloudAgent.Has(InferenceRoute.LocalAgents),
        "Use Local discovery when Cloud has no agent endpoint, even with execution disabled.");
    saved.EnabledBundleRoutes = BundleRoute.Direct | BundleRoute.Local;
    var localOnly = RouteAvailability.Resolve(saved, true, true, true, true);
    Check(localOnly.AgentDirectoryRoute == InferenceRoute.LocalAgents && !localOnly.Has(InferenceRoute.CloudAgents),
        "Disabling Cloud switches reads to Local without allowing Cloud execution.");
    saved.EnabledBundleRoutes = BundleRoute.Direct | BundleRoute.Cloud | BundleRoute.Agents;
    var cloud = RouteAvailability.Resolve(saved, true, true, true, true);
    Check(cloud.Select(true, false, ChatTarget.Agents) == InferenceRoute.None && cloud.AgentDirectoryRoute == InferenceRoute.CloudAgents,
        "Disabling Local must not make the Cloud directory an implicit Cloud execution route.");
}

static UIMessage Reply(string text, string modelId, string providerId, string state) => new()
{
    Id = Guid.NewGuid().ToString(), Role = Role.assistant, Parts = [new TextUIPart { Text = text, State = state }],
    Metadata = new() { ["model"] = modelId, ["provider"] = providerId }
};

static StreaikApi Api(HttpClient http) => new(http, new Uri("https://test.invalid/prefix/"), (message, access, _) =>
{
    if (access.Operation == ApiOperation.Chat) message.Headers.Add("X-Echo-Key", "fixture");
    return ValueTask.CompletedTask;
});

async Task FailureAsync(HttpResponseMessage response)
{
    using var http = new HttpClient(new FakeHandler((_, _) => Task.FromResult(response)));
    _ = await TextAsync(Api(http), ChatProtocol.ApiChat, model, conversation, token);
}

static async Task<string> TextAsync(StreaikApi api, ChatProtocol protocol, CatalogItem model, Conversation conversation, CancellationToken token,
    RequestContext? context = null, ChatToolChoice toolChoice = ChatToolChoice.Automatic)
{
    var output = new StringBuilder();
    await foreach (var text in api.StreamChatAsync(protocol, model, conversation, token, context, toolChoice: toolChoice)) output.Append(text);
    return output.ToString();
}

static HttpResponseMessage Sse(string content) => new(HttpStatusCode.OK) { Content = new StringContent(content, Encoding.UTF8, "text/event-stream") };

static async Task ThrowsAsync<T>(Func<Task> test, string message) where T : Exception
{
    try { await test(); }
    catch (T) { return; }
    throw new InvalidOperationException(message);
}

static void Throws<T>(Action test, string message) where T : Exception
{
    try { test(); }
    catch (T) { return; }
    throw new InvalidOperationException(message);
}

static void Check(bool success, string message)
{
    if (!success) throw new InvalidOperationException(message);
}

sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handle) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => handle(request, cancellationToken);
}

using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Streaik.Client;
using Streaik.Windows;

using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
var token = deadline.Token;
var model = new CatalogItem("echo/test", "Fixture", null, ["echo"], "language");
var firstReply = new Turn("assistant", "**Hello** from the previous model") { ModelId = "openai/previous", ProviderId = "openai" };
var secondReply = new Turn("assistant", "Stopped partway") { ModelId = "anthropic/new", ProviderId = "anthropic", IsPartial = true };
var conversation = new Conversation { Model = model.Id, Messages = [new("user", "Hello"), firstReply, new("user", "Again"), secondReply] };
var identity = RequestUserIdentity.FromEntra(" Taylor Smith ", " taylor@example.test ", "different@example.test", "local-id", "home-id");
var timezone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Amsterdam");
var instant = new DateTimeOffset(2026, 12, 1, 23, 4, 5, 6, TimeSpan.Zero);
var context = RequestContext.Capture("Streaik", "nl", true, identity, instant, timezone);
const string systemJson = """{"systemInformation":{"appName":"Streaik","timezone":"Europe/Amsterdam","utcNow":"2026-12-01T23:04:05.006Z","localNow":"02/12/2026, 00:04:05"}}""";
const string userJson = """{"preferredLanguage":"nl","darkMode":true,"name":"Taylor Smith","email":"taylor@example.test"}""";
Check(context.SystemText() == systemJson && context.UserText() == userJson, "The context does not match Streaik Web's JSON blocks.");
Check(RequestUserIdentity.FromEntra(null, null, " taylor@example.test ", "local-id", "home-id") == new RequestUserIdentity(null, "taylor@example.test", null)
    && RequestUserIdentity.FromEntra("Taylor", null, "not-an-email", "local-id", "home-id") == new RequestUserIdentity("Taylor", null, null)
    && RequestUserIdentity.FromEntra(null, " ", "not-an-email", "local-id", "home-id") == new RequestUserIdentity(null, null, "local-id")
    && RequestUserIdentity.FromEntra(null, null, null, null, "home-id") == new RequestUserIdentity(null, null, "home-id"),
    "Entra name, email or account ID fallback differs from Web.");
var fresh = RequestContext.Capture("Streaik", "en", false, null, instant.AddHours(1), timezone);
Check(fresh.UserText() == """{"preferredLanguage":"en","darkMode":false}"""
    && fresh.System.SystemInformation is { UtcNow: "2026-12-02T00:04:05.006Z", LocalNow: "02/12/2026, 01:04:05" }
    && context.SystemText() == systemJson, "Anonymous fields or immutable per-turn timestamps were lost.");

var providers = ProviderDirectory.All;
Check(providers.Count >= 700 && providers.Select(provider => provider.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() == providers.Count,
    "The embedded directory is incomplete or has duplicate IDs.");
Check(ProviderDirectory.SourceManifestSha256.Length == 64 && ProviderDirectory.SourceManifestSha256.All(Uri.IsHexDigit)
    && ProviderDirectory.Search("").Count == providers.Count, "The bundled directory has no provenance or truncates offline browsing.");
Check(ProviderDirectory.Search("  OPENAI  ").Any(provider => provider.Id == "openai" && provider.Name == "OpenAI")
    && ProviderDirectory.Search("Fireworks AI").Any(provider => provider.Id == "fireworks")
    && ProviderDirectory.Search("does-not-exist-fixture").Count == 0, "Offline provider search failed.");
var openAi = ProviderDirectory.Find("openai")!;
Check(openAi.FaviconUri() is { Host: "t0.gstatic.com", Scheme: "https", AbsolutePath: "/faviconV2" }
    && (openAi with { HomepageOrigin = "https://example.test/path?dummy=private#anchor" }).FaviconUri()!.Query.Contains("url=https%3A%2F%2Fexample.test%2F&", StringComparison.Ordinal)
    && (openAi with { HomepageOrigin = "https://user:password@example.test" }).FaviconUri() is null,
    "Favicons must use Google and only pass the public homepage origin.");
Check(ReplyIdentity.ProviderId(ChatTarget.Gateway, model) == "echo"
    && ReplyIdentity.ProviderId(ChatTarget.Agents, model with { Providers = [] }) is null
    && ReplyIdentity.ProviderId(ChatTarget.Agents, model with { Providers = ["echo", "openai"] }) is null,
    "A reply used the wrong provider or guessed the provider of an agent.");
Check(ReplyIdentity.DisplayModelId(ChatTarget.Gateway, "OpenAI/org/model", "openai", true) == "org/model"
    && ReplyIdentity.DisplayModelId(ChatTarget.Gateway, "OpenAI/org/model", "openai", false) == "OpenAI/org/model"
    && ReplyIdentity.DisplayModelId(ChatTarget.Gateway, "router/org/model", "openai", true) == "router/org/model"
    && ReplyIdentity.DisplayModelId(ChatTarget.Agents, "openai/agent-name", "openai", true) == "openai/agent-name"
    && ReplyIdentity.DisplayModelId(ChatTarget.Gateway, null, null, false) is null, "Reply header fallback or prefix handling failed.");
var fixture = new Dictionary<ChatProtocol, (string Delta, string Finish)>
{
    [ChatProtocol.ApiChat] = ("""{"type":"text-delta","delta":"Hi"}""", """{"type":"finish"}"""),
    [ChatProtocol.Responses] = ("""{"type":"response.output_text.delta","delta":"Hi"}""", """{"type":"response.completed"}"""),
    [ChatProtocol.Messages] = ("""{"type":"content_block_delta","delta":{"type":"text_delta","text":"Hi"}}""", """{"type":"message_stop"}"""),
    [ChatProtocol.ChatCompletions] = ("""{"choices":[{"delta":{"content":"Hi"}}]}""", "[DONE]")
};

foreach (var (protocol, frames) in fixture)
foreach (var target in Enum.GetValues<ChatTarget>())
{
    var chat = new Conversation { Id = conversation.Id, Model = model.Id, Target = target, Messages = conversation.Messages };
    using var http = new HttpClient(new FakeHandler(async (request, ct) =>
    {
        Check(request.RequestUri?.AbsolutePath == "/prefix/" + protocol.Path(), "Protocol path or prefix lost.");
        Check(request.Headers.Contains("X-Echo-Key"), "Operation auth was not applied.");
        using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
        var body = json.RootElement;
        Check(body.GetProperty("model").GetString() == model.Id, "Wrong model.");
        var turns = body.GetProperty(protocol == ChatProtocol.Responses ? "input" : "messages");
        var firstTurn = 0;
        if (target == ChatTarget.Gateway)
        {
            var blocks = protocol switch
            {
                ChatProtocol.ApiChat => turns[0].GetProperty("parts").EnumerateArray().Select(part => part.GetProperty("text").GetString()),
                ChatProtocol.Messages => body.GetProperty("system").EnumerateArray().Select(part => part.GetProperty("text").GetString()),
                _ => turns.EnumerateArray().Take(2).Select(turn => turn.GetProperty("content").GetString())
            };
            Check(blocks.SequenceEqual(new[] { systemJson, userJson }), $"{protocol} did not send the ordered Web context blocks.");
            firstTurn = protocol switch { ChatProtocol.ApiChat => 1, ChatProtocol.Messages => 0, _ => 2 };
            Check(turns.EnumerateArray().Take(firstTurn).All(turn => turn.GetProperty("role").GetString() == "system"),
                $"{protocol} did not put context before user/assistant history.");
            if (protocol == ChatProtocol.ApiChat)
                Check(turns[0].GetProperty("id").GetString() == "streaik-request-context"
                    && turns[firstTurn].GetProperty("id").GetString() == $"{chat.Id:N}-0", "API Chat context or turn IDs changed.");
        }
        else Check(!body.TryGetProperty("system", out _) && !body.GetRawText().Contains("taylor@example.test", StringComparison.Ordinal),
            $"{protocol} leaked Gateway context to hosted Agents.");

        var content = protocol == ChatProtocol.ApiChat ? turns[firstTurn].GetProperty("parts")[0].GetProperty("text") : turns[firstTurn].GetProperty("content");
        Check(turns.GetArrayLength() == firstTurn + chat.Messages.Count && content.GetString() == "Hello"
            && turns[firstTurn].GetProperty("role").GetString() == "user", "Invalid request history.");
        var reply = turns[firstTurn + 1];
        var replyText = protocol == ChatProtocol.ApiChat ? reply.GetProperty("parts")[0].GetProperty("text") : reply.GetProperty("content");
        Check(replyText.GetString() == firstReply.Content && reply.GetProperty("role").GetString() == "assistant"
            && !reply.TryGetProperty("modelId", out _) && !reply.TryGetProperty("providerId", out _) && !turns[firstTurn + 3].TryGetProperty("isPartial", out _),
            "Reply presentation metadata leaked into the request or original Markdown was changed.");
        return Sse($": keepalive\r\n\r\ndata: {frames.Delta}\r\n\r\ndata: {frames.Finish}\r\n\r\n");
    }));
    Check(await TextAsync(Api(http), protocol, model, chat, token, context) == "Hi", $"{protocol} failed to stream for {target}.");
}
Check(conversation.Messages.Count == 4 && conversation.Messages.All(turn => turn.Role != "system"), "Request context was added to saved history.");

await ThrowsAsync<ClientFailure>(() => FailureAsync(Sse("data: {\"type\":\"error\",\"errorText\":\"sensitive\"}\n\n")), "An SSE error was not surfaced.");
await ThrowsAsync<ClientFailure>(() => FailureAsync(Sse("data: {\"type\":\"text-delta\",\"delta\":\"partial\"}\n\n")), "Truncated stream not flagged.");
await ThrowsAsync<ClientFailure>(() => FailureAsync(new HttpResponseMessage(HttpStatusCode.Unauthorized)), "Unauthorized response not rejected.");
using (var cancel = new CancellationTokenSource())
using (var http = new HttpClient(new FakeHandler(async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return Sse(""); })))
{
    var pending = TextAsync(Api(http), ChatProtocol.ApiChat, model, conversation, cancel.Token);
    cancel.Cancel();
    await ThrowsAsync<OperationCanceledException>(() => pending, "Cancellation did not propagate.");
}

using (var http = new HttpClient(new FakeHandler((request, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
{
    Content = new StringContent(request.Method == HttpMethod.Get
        ? """{"data":[{"id":"echo/test","name":"Fixture","type":"language","tags":["realtime"],"context_window":64000,"max_tokens":4096},{"id":"echo/test"},{"bad":true}]}"""
        : """{"data":[{"b64_json":"AQID"}]}""", Encoding.UTF8, "application/json")
}))))
{
    var entry = (await Api(http).CatalogAsync(token)).Single();
    Check(entry.Id == model.Id && entry.Tags.SequenceEqual(new[] { "realtime" }) && entry.ContextWindow == 64000 && entry.MaxTokens == 4096,
        "Catalog projection or optional card metadata failed.");
    Check((await Api(http).GenerateImageAsync(model, "one image", token)).SequenceEqual(new byte[] { 1, 2, 3 }), "Image result not decoded.");
}

var directory = Directory.CreateTempSubdirectory("streaik-tests-");
try
{
    var state = new LocalState(directory.FullName);
    var settingsPath = Path.Combine(directory.FullName, "settings.json");
    File.WriteAllText(settingsPath, """{"theme":"Dark","enterToSend":false}""");
    var legacy = state.ReadPreferences();
    Check(legacy.Theme == "Dark" && legacy.ChatDelayMilliseconds == 40, "Legacy settings lost the theme or default chat delay.");
    state.Save(legacy);
    Check(!File.ReadAllText(settingsPath).Contains("enterToSend", StringComparison.Ordinal), "Removed composer preference was written back.");
    var changed = new Preferences { UseBundledRuntimes = false, PinnedPages = ["models"], GatewayProtocol = ChatProtocol.Responses, ChatDelayMilliseconds = 135 };
    state.Save(changed);
    var preferences = state.ReadPreferences();
    Check(!preferences.UseBundledRuntimes && preferences.PinnedPages.Contains("models") && preferences.GatewayProtocol == ChatProtocol.Responses
        && preferences.ChatDelayMilliseconds == 140,
        "Persisted settings did not round trip.");
    Check(new Preferences { ChatDelayMilliseconds = -10 }.ChatDelayMilliseconds == 0
        && new Preferences { ChatDelayMilliseconds = int.MaxValue }.ChatDelayMilliseconds == Preferences.MaxChatDelay,
        "Chat delay outside the supported range was not clamped.");
    state.Save("BYOK", conversation);
    var reloaded = state.History("BYOK", "hello").Single();
    Check(reloaded.Id == conversation.Id && state.History("entra-other").Count == 0, "History isolation or search failed.");
    Check(reloaded.Model == model.Id && reloaded.Messages[1] == firstReply && reloaded.Messages[3] == secondReply,
        "Model identity, partial status or raw text failed to round-trip in a mixed-model history.");
    state.Delete("BYOK", conversation.Id);
    Check(state.History("BYOK").Count == 0, "History deletion failed.");
    var historyPartition = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("BYOK")));
    File.WriteAllText(Path.Combine(directory.FullName, "history", historyPartition, "legacy.json"),
        """{"model":"openai/current","messages":[{"role":"user","content":"Old question"},{"role":"assistant","content":"Old answer"}]}""");
    var oldReply = state.History("BYOK").Single().Messages[1];
    Check(oldReply == new Turn("assistant", "Old answer"), "Old history was not preserved without reply metadata.");
    if (OperatingSystem.IsWindows())
    {
        var keys = new ProviderKeys(directory.FullName);
        keys.Set("echo", "fake-test-credential");
        Check(keys.TryGet("echo", out var secret) && secret == "fake-test-credential", "Protected key retrieval failed.");
        Check(!File.ReadAllText(Path.Combine(directory.FullName, "provider-keys.dpapi")).Contains(secret!), "Credential stored as plaintext.");
        keys.Set("echo", null);
        Check(!keys.TryGet("echo", out _), "Protected key deletion failed.");
        using var off = new Edition(directory.FullName, preferences);
        await off.StartAsync(token);
        Check(off.Gateway is null && off.Agents is null, "Runtime opt-out did not disable both clients.");
    }
}
finally { directory.Delete(recursive: true); }

if (args.Length == 1 && OperatingSystem.IsWindows())
{
    using var local = new RuntimePair(Path.GetFullPath(args[0]));
    var (gateway, agents) = await local.StartAsync(token);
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

Console.WriteLine($"Client protocol, cancellation, settings, history, credential and offline directory tests passed ({providers.Count} providers).");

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
    RequestContext? context = null)
{
    var output = new StringBuilder();
    await foreach (var text in api.StreamChatAsync(protocol, model, conversation, token, context)) output.Append(text);
    return output.ToString();
}

static HttpResponseMessage Sse(string content) => new(HttpStatusCode.OK) { Content = new StringContent(content, Encoding.UTF8, "text/event-stream") };

static async Task ThrowsAsync<T>(Func<Task> test, string message) where T : Exception
{
    try { await test(); }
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

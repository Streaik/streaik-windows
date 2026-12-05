using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using Streaik.Client;
using Streaik.Windows;

using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
var token = deadline.Token;
var model = new CatalogItem("echo/test", "Fixture", null, ["echo"], "language");
var conversation = new Conversation { Model = model.Id, Messages = [new("user", "Hello")] };
var fixture = new Dictionary<ChatProtocol, (string Delta, string Finish)>
{
    [ChatProtocol.ApiChat] = ("""{"type":"text-delta","delta":"Hi"}""", """{"type":"finish"}"""),
    [ChatProtocol.Responses] = ("""{"type":"response.output_text.delta","delta":"Hi"}""", """{"type":"response.completed"}"""),
    [ChatProtocol.Messages] = ("""{"type":"content_block_delta","delta":{"type":"text_delta","text":"Hi"}}""", """{"type":"message_stop"}"""),
    [ChatProtocol.ChatCompletions] = ("""{"choices":[{"delta":{"content":"Hi"}}]}""", "[DONE]")
};

foreach (var (protocol, frames) in fixture)
{
    using var http = new HttpClient(new FakeHandler(async (request, ct) =>
    {
        Check(request.RequestUri?.AbsolutePath == "/prefix/" + protocol.Path(), "Protocol path or prefix lost.");
        Check(request.Headers.Contains("X-Echo-Key"), "Operation auth was not applied.");
        using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
        var body = json.RootElement;
        Check(body.GetProperty("model").GetString() == model.Id, "Wrong model.");
        var turns = body.GetProperty(protocol == ChatProtocol.Responses ? "input" : "messages");
        var content = protocol == ChatProtocol.ApiChat ? turns[0].GetProperty("parts")[0].GetProperty("text") : turns[0].GetProperty("content");
        Check(content.GetString() == "Hello", "Invalid request turn.");
        return Sse($": keepalive\r\n\r\ndata: {frames.Delta}\r\n\r\ndata: {frames.Finish}\r\n\r\n");
    }));
    Check(await TextAsync(Api(http), protocol, model, conversation, token) == "Hi", $"{protocol} failed to stream.");
}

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
        ? """{"data":[{"id":"echo/test","name":"Fixture","type":"language"},{"id":"echo/test"},{"bad":true}]}"""
        : """{"data":[{"b64_json":"AQID"}]}""", Encoding.UTF8, "application/json")
}))))
{
    Check((await Api(http).CatalogAsync(token)).Single().Id == model.Id, "Catalog projection failed.");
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
    Check(state.History("BYOK", "hello").Single().Id == conversation.Id && state.History("entra-other").Count == 0, "History isolation or search failed.");
    state.Delete("BYOK", conversation.Id);
    Check(state.History("BYOK").Count == 0, "History deletion failed.");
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
        var answer = await TextAsync(gatewayApi, protocol, echo, conversation, token);
        Check(answer.Length > 0, $"Bundled Gateway Echo did not return text using {protocol}.");
    }
    local.Stop();
    bool IsListening() => IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
        .Any(address => address.Port == gateway.Port || address.Port == agents.Port);
    for (var i = 0; i < 40 && IsListening(); i++) await Task.Delay(250, token);
    Check(!IsListening(), "A bundled runtime continued listening after stop.");
    Console.WriteLine("Bundled Gateway and Agents passed readiness, catalogs, four Echo protocols and shutdown.");
}

Console.WriteLine("Client contract, cancellation, settings, history and credential smoke tests passed.");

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

static async Task<string> TextAsync(StreaikApi api, ChatProtocol protocol, CatalogItem model, Conversation conversation, CancellationToken token)
{
    var output = new StringBuilder();
    await foreach (var text in api.StreamChatAsync(protocol, model, conversation, token)) output.Append(text);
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

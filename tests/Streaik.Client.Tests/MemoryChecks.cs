using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Client;
using Streaik.Vercel.Models;
using static Streaik.Client.PortableConversations;

internal static class MemoryChecks
{
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jvWkAAAAASUVORK5CYII=";
    private const string Image = "/memories/pixel.png";
    private const string Notes = "/memories/project/notes.txt";
    private static readonly IReadOnlyList<LocalTool> Tools = LocalPlugins.Enabled(["local-memory"]);
    private static readonly Dictionary<string, JsonObject> Settings = new() { ["anthropic"] = JsonNode.Parse("""
        {"tools":[{"type":"memory_20250818","name":"memory"},{"type":"text_editor_20250728","name":"str_replace_based_edit_tool"}]}
        """)!.AsObject() };

    internal static async Task RunAsync()
    {
        using var root = new TestDirectory();
        var state = new LocalState(root.Directory.FullName);
        var provider = ChatProviderSettings.Prepare(ChatTarget.Direct, ChatProtocol.Messages, "anthropic/test", Settings);
        var native = MemoryTools.Native(ChatProtocol.Messages, provider, true)!;
        var context = new LocalToolContext([], state, "one", "test", (_, _) => Task.FromResult(false));
        Require((await state.ListMemoryPathsAsync("one", default)).Count == 0 && !Directory.Exists(state.MemoryDirectory("one")),
            "Listing unused memory should be empty without creating a folder.");
        var (empty, _) = await Execute(native, context, new { command = "view", path = "/memories" });
        Require(empty?.GetString()?.EndsWith("0B\t/memories") == true, "Empty root failed.");
        Require((await Execute(native, context, new { command = "create", path = Notes, file_text = "one\r\ntwo\r\n" })).Error is null, "Cannot create nested memory.");
        Require((await state.ListMemoryPathsAsync("one", default)).SequenceEqual(new[] { Notes })
            && (await state.ListMemoryPathsAsync("other", default)).Count == 0, "List only file paths belonging to the current profile.");
        Require((await Execute(native, context, new { command = "create", path = Notes, file_text = "overwrite" })).Error is not null, "Create overwrote a file.");
        var view = Tools.Single(tool => tool.Name == "local_memory_view");
        var (range, _) = await Execute(view, context, new { path = Notes, view_range = new[] { 2, -1 } });
        Require(range?.GetString()?.EndsWith("\n     2\ttwo") == true, "Generic memory did not see the same exact lines as native memory.");
        Require((await Execute(view, context with { Profile = "other" }, new { path = Notes })).Error is not null, "Memory crossed profiles.");
        Require((await Execute(native, context, new { command = "insert", path = Notes, insert_line = 0, insert_text = "head" })).Error is null, "Insert failed.");
        Require((await Execute(native, context, new { command = "str_replace", path = Notes, old_str = "two", new_str = "$&" })).Error is null, "Literal replacement failed.");
        Require((await Execute(native, context, new { command = "insert", path = Notes, insert_line = 99, insert_text = "bad" })).Error is not null, "Invalid insertion accepted.");
        Require((await File.ReadAllTextAsync(Path.Combine(state.MemoryDirectory("one"), "project", "notes.txt"))) == "head\r\none\r\n$&\r\n", "Persisted memory differs.");
        Require((await Execute(native, context, new { command = "rename", old_path = "/memories/project", new_path = "/memories/archive" })).Error is null, "Directory move failed.");
        Require((await Execute(view, context, new { path = "/memories/archive/notes.txt" })).Error is null, "Moved memory not found.");
        Require((await Execute(native, context, new { command = "delete", path = "/memories/archive" })).Error is null, "Recursive delete failed.");
        Require((await Execute(native, context, new { command = "delete", path = "/memories" })).Error is not null, "Root delete accepted.");
        var creations = await Task.WhenAll(new[] { "first", "second" }.Select(file_text => Execute(native, context,
            new { command = "create", path = "/memories/race.txt", file_text }).AsTask()));
        Require(creations.Count(result => result.Error is null) == 1, "Concurrent memory creates overwrote one another.");
        foreach (var invalid in new[] { "/memories-extra/file", "/memories/../file", "/memories/%2e%2e/file", "/memories/NUL.txt", "/memories/file:stream" })
            Require((await Execute(view, context, new { path = invalid })).Error is not null, "Invalid path accepted.");
        await File.WriteAllBytesAsync(Path.Combine(state.MemoryDirectory("one"), "pixel.png"), Convert.FromBase64String(Png));
        await File.WriteAllTextAsync(Path.Combine(state.MemoryDirectory("one"), ".streaik-memory-test.tmp"), "temporary");
        Require((await state.ListMemoryPathsAsync("one", default)).SequenceEqual(new[] { Image, "/memories/race.txt" }),
            "Listing should include images, exclude temporary files, and reflect deletions.");
        Require((await Execute(view, context, new { path = Image })).Error?.Contains("does not support image", StringComparison.Ordinal) == true, "Text-only route did not report an image error.");

        await TurnAsync(state, ChatTarget.Direct, ChatProtocol.Messages, "anthropic", native: true);
        await TurnAsync(state, ChatTarget.Gateway, ChatProtocol.Messages, "anthropic", native: true);
        await TurnAsync(state, ChatTarget.Gateway, ChatProtocol.ApiChat, "anthropic", native: true);
        await TurnAsync(state, ChatTarget.Gateway, ChatProtocol.ApiChat, "anthropic", native: true, deny: true);
        await TurnAsync(state, ChatTarget.Direct, ChatProtocol.Messages, "anthropic", native: true, missing: true);
        await TurnAsync(state, ChatTarget.Direct, ChatProtocol.Responses, "openai", native: false);
    }

    private static async Task TurnAsync(LocalState state, ChatTarget target, ChatProtocol protocol, string provider,
        bool native, bool deny = false, bool missing = false)
    {
        var model = new CatalogItem(provider + "/memory-test", "Memory", null, [provider], "language");
        var chat = new Conversation { Target = target, Messages = [TextMessage(Role.user, "Read the local image.")] };
        var context = new LocalToolContext([model], state, missing ? "missing" : "one", chat.Id, (_, _) => Task.FromResult(false));
        var name = native ? "memory" : "local_memory_view";
        var input = native ? JsonSerializer.Serialize(new { command = "view", path = Image }) : JsonSerializer.Serialize(new { path = Image });
        var frames = LocalToolChecks.Call(protocol, name, input);
        var round = 0;
        using var handler = new Fixture(async request =>
        {
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var body = document.RootElement;
            var api = protocol == ChatProtocol.ApiChat;
            var tools = Value(api ? Value(Value(body, "providerMetadata"), provider) : body, "tools");
            Require(tools.EnumerateArray().Count(tool => String(tool, "name") == name) == 1, "Missing or duplicated memory declaration.");
            if (native) Require(tools.EnumerateArray().Any(tool => String(tool, "type") == "text_editor_20250728"), "Memory dropped the native Text Editor.");
            if (++round == 1) return LocalToolChecks.Sse(frames);
            if (api)
            {
                var part = Value(body, "messages").EnumerateArray().SelectMany(message => Value(message, "parts").EnumerateArray())
                    .Single(item => String(item, "toolCallId") == "call_123");
                Require(Value(Value(part, "approval"), "approved").GetBoolean() != deny, "Approval was not preserved.");
                if (!deny)
                {
                    var image = Value(Value(part, "output"), "content")[0];
                    Require(String(image, "type") == "image" && String(image, "data") == Png, "Image lost in API Chat continuation.");
                }
                else Require(Value(part, "output").ValueKind == JsonValueKind.Undefined, "Denied read sent image data.");
            }
            else if (protocol == ChatProtocol.Messages)
            {
                var output = Value(body, "messages").EnumerateArray().SelectMany(message => Value(message, "content") is { ValueKind: JsonValueKind.Array } content
                    ? content.EnumerateArray().ToArray() : [])
                    .Single(item => String(item, "type") == "tool_result");
                Require(String(output, "tool_use_id") == "call_123" && Value(output, "is_error").GetBoolean() == missing, "Wrong call ID or error flag.");
                if (!missing) Require(String(Value(Value(output, "content")[0], "source"), "data") == Png, "Messages image was not a content block.");
            }
            else
            {
                var output = Value(body, "input").EnumerateArray().Single(item => String(item, "type") == "function_call_output");
                Require(String(Value(output, "output")[0], "image_url") == $"data:image/png;base64,{Png}", "Responses did not receive an input_image result.");
            }
            return LocalToolChecks.Sse(LocalToolChecks.Final(protocol));
        });
        var answer = new StringBuilder();
        if (target == ChatTarget.Direct)
        {
            using var direct = new DirectChatClient(_ => "fixture-key", [ProviderDirectory.All.Single(entry => entry.Id == provider)], handler);
            var config = native ? null : new ChatMcpTurn(target, protocol, new(), [], localTools: Tools);
            await foreach (var delta in direct.StreamChatAsync(protocol, model, chat, default, providerSettings: native ? Settings : null, modelContext: config, toolContext: context))
                answer.Append(delta);
        }
        else
        {
            using var http = new HttpClient(handler, disposeHandler: false);
            var api = new StreaikApi(http, new Uri("https://fixture.test"), (_, _, _) => ValueTask.CompletedTask);
            await foreach (var delta in api.StreamChatAsync(protocol, model, chat, default, providerSettings: Settings,
                approveTool: (_, _) => Task.FromResult(!deny), toolContext: context)) answer.Append(delta);
        }
        Require(round == 2 && answer.ToString() == "Here is the answer.", "The memory tool round did not complete.");
        Require(!JsonSerializer.Serialize(MemoryTools.WithoutActivity(chat.Messages[1]), Json).Contains(Image, StringComparison.Ordinal), "Raw memory activity was not redacted.");
    }

    private static ValueTask<(JsonElement? Output, string? Error)> Execute(LocalTool tool, LocalToolContext context, object args) =>
        LocalPlugins.ExecuteAsync(tool, JsonSerializer.SerializeToElement(args, Json), context, default);
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private sealed class Fixture(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }
    private sealed class TestDirectory : IDisposable
    {
        public DirectoryInfo Directory { get; } = System.IO.Directory.CreateTempSubdirectory("streaik-memory-");
        public void Dispose() => Directory.Delete(recursive: true);
    }
}

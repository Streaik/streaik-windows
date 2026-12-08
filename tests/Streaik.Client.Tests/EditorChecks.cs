using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Client;
using Streaik.Vercel.Models;
using static Streaik.Client.PortableConversations;

internal static class EditorChecks
{
    private const string Canvas = "local_canvas_create";
    private const string Patch = "apply_patch";
    private const string Anthropic = "str_replace_based_edit_tool";
    private const string FileName = "notes.md";
    private const string Body = "# Workspace\n\nBefore";
    private static readonly IReadOnlyList<LocalTool> CanvasTools = LocalPlugins.Enabled(["local-canvas"]);

    internal static async Task RunAsync()
    {
        var folder = Directory.CreateTempSubdirectory("streaik-editors-");
        try
        {
            var state = new LocalState(folder.FullName);
            await WorkspaceAsync(state);
            foreach (var (target, protocol, provider, tool) in new[]
            {
                (ChatTarget.Gateway, ChatProtocol.ApiChat, "openai", Patch),
                (ChatTarget.Gateway, ChatProtocol.ApiChat, "anthropic", Anthropic),
                (ChatTarget.Gateway, ChatProtocol.ApiChat, "google", Canvas),
                (ChatTarget.Gateway, ChatProtocol.ApiChat, "openai", Canvas),
                (ChatTarget.Gateway, ChatProtocol.ApiChat, "anthropic", Canvas),
                (ChatTarget.Gateway, ChatProtocol.Responses, "openai", Patch),
                (ChatTarget.Direct, ChatProtocol.Responses, "openai", Patch),
                (ChatTarget.Gateway, ChatProtocol.Messages, "anthropic", Anthropic),
                (ChatTarget.Direct, ChatProtocol.Messages, "anthropic", Anthropic),
                (ChatTarget.Direct, ChatProtocol.ChatCompletions, "openrouter", Canvas),
                (ChatTarget.Direct, ChatProtocol.Responses, "openai", Canvas),
                (ChatTarget.Direct, ChatProtocol.Messages, "anthropic", Canvas)
            }) await TurnAsync(state, target, protocol, provider, tool);
            await TurnAsync(state, ChatTarget.Gateway, ChatProtocol.ApiChat, "openai", Patch, declined: true);
            await TurnAsync(state, ChatTarget.Gateway, ChatProtocol.Responses, "openai", Patch, failEdit: true);
            await TurnAsync(state, ChatTarget.Direct, ChatProtocol.Messages, "anthropic", Anthropic, failEdit: true);
        }
        finally { folder.Delete(recursive: true); }
    }

    private static async Task WorkspaceAsync(LocalState state)
    {
        Require(EditorTools.Native(ChatProtocol.Responses, new("openai", JsonDocument.Parse("""{"tools":[{"type":"function","name":"apply_patch"}]}""").RootElement, null), true) is null,
            "An ordinary function declaration activated native Apply Patch.");
        Require(EditorTools.Native(ChatProtocol.Messages, new("anthropic", JsonDocument.Parse("""{"tools":[{"type":"text_editor_20250124","name":"str_replace_based_edit_tool"}]}""").RootElement, null), true) is null,
            "A mismatched Anthropic version and tool name activated the editor.");
        var library = state.Documents("shared");
        var workspace = new EditorFiles(library);
        var ctx = new LocalToolContext([], state, "shared", "chat", (_, _) => Task.FromResult(false));
        var create = new { command = "create", path = "/draft.md", file_text = "# Draft\r\n\r\nbefore\r\n" };
        var original = await workspace.EditAsync(JsonValue(create), null, null, default);
        Require(original.Preview?.Text == create.file_text, "Anthropic did not snapshot the Markdown as created.");
        var patch = await workspace.PatchAsync(JsonValue(new { operation = new { type = "update_file", path = "draft.md", diff = "@@ # Draft\n-before\n+after\n*** End of File" } }), default);
        Require(patch.Preview?.Text == "# Draft\r\n\r\nafter\r\n", "Patch did not preserve CRLF or snapshot the edited Markdown.");
        var (inserted, error) = await RunCanvas("insert", new { path = "draft", insert_line = 0, insert_text = "# Header" });
        Require(error is null && String(Value(inserted!.Value, "structuredContent"), "text") == "Updated draft.md.", "Canvas cannot insert into a native editor file.");
        Require((await RunCanvas("replace", new { path = "draft", old_str = "after", new_str = "$&" })).Error is null, "Canvas replacement failed.");
        var (read, _) = await RunCanvas("read", new { path = "draft", start_line = 4, end_line = 4 });
        Require(String(Value(read!.Value, "structuredContent"), "text") == "4: $&", "Canvas did not read the matching line verbatim.");
        Require(library.List().Single().Name == "draft.md" && state.Documents("other").List().Count == 0, "Files are not shared or not profile-isolated.");
        var list = await workspace.EditAsync(JsonValue(new { command = "view", path = "/" }), null, null, default);
        Require(list.Text == "draft.md" && list.Preview is null, "Root listing presented a Markdown preview.");

        foreach (var name in new[] { "../draft.md", "//draft.md", "C:draft.md", "draft.md:stream", "NUL.md", "draft.md.", ".streaik-import-temp.md" })
            await MustFail(() => workspace.EditAsync(JsonValue(create with { path = name }), null, null, default));
        await MustFail(() => workspace.EditAsync(JsonValue(create), null, null, default));
        await MustFail(() => workspace.PatchAsync(JsonValue(new { operation = new { type = "update_file", path = "draft.md", diff = "@@\n-absent\n+not applied" } }), default));
        await File.WriteAllBytesAsync(Path.Combine(library.Folder, "binary.md"), [0xff]);
        await MustFail(() => workspace.PatchAsync(JsonValue(new { operation = new { type = "delete_file", path = "binary.md" } }), default));
        Require(await File.ReadAllTextAsync(Path.Combine(library.Folder, "draft.md")) == "# Header\r\n# Draft\r\n\r\n$&\r\n", "A failure changed live content.");
        var deleted = await workspace.PatchAsync(JsonValue(new { operation = new { type = "delete_file", path = "draft.md" } }), default);
        Require(deleted.Preview is null && library.List().Single().Name == "binary.md", "Delete produced a preview or did not remove the Markdown file.");

        ValueTask<(JsonElement? Output, string? Error)> RunCanvas(string name, object args) =>
            LocalPlugins.ExecuteAsync(CanvasTools.Single(tool => tool.Name == "local_canvas_" + name), JsonValue(args), ctx, default);
    }

    private static async Task TurnAsync(LocalState state, ChatTarget target, ChatProtocol protocol, string provider, string name,
        bool declined = false, bool failEdit = false)
    {
        var isPatch = name == Patch;
        var isCanvas = name == Canvas;
        var apiChat = protocol == ChatProtocol.ApiChat;
        var profile = Guid.NewGuid().ToString();
        var library = state.Documents(profile);
        var model = new CatalogItem(provider + "/editor-test", "Editor", null, [provider], "language");
        var chat = new Conversation { Target = target, Messages = [TextMessage(Role.user, "Create a document.")] };
        var ctx = new LocalToolContext([model], state, profile, chat.Id, (_, _) => Task.FromResult(false));
        var toolType = isPatch ? Patch : "text_editor_20250728";
        var settings = isCanvas ? null : new Dictionary<string, JsonObject> { [provider] = JsonNode.Parse(isPatch
            ? """{"tools":[{"type":"apply_patch"}]}"""
            : """{"tools":[{"type":"text_editor_20250728","name":"str_replace_based_edit_tool"}]}""")!.AsObject() };
        var operation = JsonValue(new { type = failEdit ? "update_file" : "create_file", path = FileName, diff = failEdit ? "@@\n-absent\n+no" : "+# Workspace\n+\n+Before" });
        var item = new { type = "apply_patch_call", id = "apc_notes", call_id = "call_123", status = "completed", operation };
        var input = isPatch ? JsonValue(new { callId = item.call_id, itemId = item.id, operation }) : isCanvas ? JsonValue(new { path = "notes", file_text = Body })
            : JsonValue(new { command = failEdit ? "view" : "create", path = "/notes.md", file_text = Body });
        var frames = isPatch ? apiChat ? Frames(new { type = "tool-input-available", toolCallId = item.call_id, toolName = Patch, input,
                    providerExecuted = false, providerMetadata = new { openai = new { nativeItem = item, itemId = item.id } } },
                new { type = "tool-approval-request", toolCallId = item.call_id, approvalId = "proof", signature = "signed-by-server" },
                new { type = "finish", finishReason = "tool-calls" }) + "data: [DONE]\n\n"
            : Frames(new { type = "response.output_item.added", item = new { item.type, item.id, item.call_id, status = "in_progress" } },
                new { type = "response.output_item.done", item }, new { type = "response.completed", response = new { status = "completed", output = new[] { item } } })
            : LocalToolChecks.Call(protocol, name, input.GetRawText());
        var requests = 0;
        var reviews = 0;
        var reply = new ReplyAccumulator(model, target, DateTimeOffset.UtcNow);
        using var handler = new Fixture(async request =>
        {
            var body = await request.Content!.ReadAsStringAsync();
            using var document = JsonDocument.Parse(body);
            var json = document.RootElement;
            var definitions = Value(json, "tools");
            var providerTools = apiChat ? Value(Value(Value(json, "providerMetadata"), provider), "tools") : definitions;
            Require(!body.Contains(EditorMarkdown.Field, StringComparison.Ordinal), "A local snapshot was sent upstream.");
            if (isCanvas)
                Require(definitions.EnumerateArray().Count() == 4 && !body.Contains(Patch) && !body.Contains(Anthropic), "Canvas depended on a native editor.");
            else
                Require(providerTools.EnumerateArray().Count(tool => String(tool, "type") == toolType) == 1 && !body.Contains("local_canvas_"), "Native editor depended on Canvas or was declared incorrectly.");
            if (++requests == 1) return LocalToolChecks.Sse(frames);
            if (apiChat)
            {
                var part = Value(json, "messages").EnumerateArray().SelectMany(message => Value(message, "parts").EnumerateArray())
                    .Single(part => String(part, "toolCallId") == "call_123");
                Require(String(Value(part, "approval"), "signature") == "signed-by-server" && Value(part, "approval").GetProperty("approved").GetBoolean() != declined,
                    "Gateway approval was lost or bypassed.");
                if (isPatch) Require(JsonElement.DeepEquals(Value(Value(Value(part, "callProviderMetadata"), "openai"), "nativeItem"), JsonValue(item)),
                    "Gateway Apply Patch native call metadata was lost.");
                var output = Value(part, "output");
                Require(declined ? output.ValueKind == JsonValueKind.Undefined : isPatch ? String(output, "status") == "completed"
                    : isCanvas ? String(Value(output, "structuredContent"), "text") == "Created notes.md." : output.GetString() == "Created notes.md.",
                    "Gateway continuation did not use the editor's result format.");
            }
            else if (isPatch)
            {
                var turns = Value(json, "input").EnumerateArray().ToArray();
                Require(JsonElement.DeepEquals(turns.Single(turn => String(turn, "type") == "apply_patch_call"), JsonValue(item)), "Native Responses call was not replayed verbatim.");
                var output = turns.Single(turn => String(turn, "type") == "apply_patch_call_output");
                Require(String(output, "status") == (failEdit ? "failed" : "completed") && String(output, "call_id") == item.call_id, "Wrong Responses result/status.");
            }
            else if (!isCanvas)
            {
                var result = Value(json, "messages").EnumerateArray().SelectMany(message => Value(message, "content").ValueKind == JsonValueKind.Array
                    ? Value(message, "content").EnumerateArray().ToArray() : []).Single(block => String(block, "type") == "tool_result");
                Require(Value(result, "is_error").GetBoolean() == failEdit && String(result, "content") == (failEdit ? "File not found: notes.md" : "Created notes.md."),
                    "Messages did not return a plain tool result and the error flag.");
            }
            else Require(body.Contains("Created notes.md."), "Native function continuation omitted Canvas output.");
            return LocalToolChecks.Sse(LocalToolChecks.Final(protocol));
        });
        Task<bool> Approve(ChatToolApproval _, CancellationToken __)
        {
            Require(library.List().Count == 0, "A Gateway edit ran before approval.");
            reviews++;
            return Task.FromResult(!declined);
        }

        var text = new StringBuilder();
        if (target == ChatTarget.Direct)
        {
            var profileConfig = ProviderDirectory.All.Single(entry => entry.Id == provider);
            using var direct = new DirectChatClient(_ => "fixture-key", [profileConfig], handler);
            var config = isCanvas ? new ChatMcpTurn(target, protocol, new(), [], localTools: CanvasTools) : null;
            await foreach (var delta in direct.StreamChatAsync(protocol, model, chat, default, reply: reply, providerSettings: settings,
                approveTool: Approve, modelContext: config, toolContext: ctx)) text.Append(delta);
        }
        else
        {
            using var http = new HttpClient(handler, disposeHandler: false);
            var api = new StreaikApi(http, new Uri("https://fixture.test"), (_, _, _) => ValueTask.CompletedTask);
            await foreach (var delta in api.StreamChatAsync(protocol, model, chat, default, reply: reply, tools: isCanvas ? CanvasTools : [],
                providerSettings: settings, approveTool: Approve, toolContext: ctx)) text.Append(delta);
        }
        Require(text.ToString() == "Here is the answer." && requests == 2 && reviews == (apiChat ? 1 : 0), "The editor did not complete exactly one tool round.");
        var toolMessage = chat.Messages[1];
        var preview = Preview(toolMessage);
        if (declined || failEdit)
        {
            Require(library.List().Count == 0 && preview is null, "A declined or failed call created a file or preview.");
            return;
        }
        Require(library.List().Single().Name == FileName && preview == new EditorMarkdown(FileName, Body), "Markdown file or projected preview is missing.");
        Require(toolMessage.Parts.Any(part => String(Value(Value(Element(part), "toolMetadata"), EditorMarkdown.Field), "text") == Body),
            "The successful call did not retain its Markdown snapshot.");
        // Editing the live file cannot change the snapshot, even after persistence and reload.
        await File.WriteAllTextAsync(library.List().Single().LocalPath!, "# Later");
        state.Save(profile, chat);
        Require(Preview(state.Find(profile, chat.Id)!.Messages[1]) == preview, "History rendered the live file instead of the call's snapshot.");
    }

    private static EditorMarkdown? Preview(UIMessage message) => ChatTranscript.Group(message, true, false).OfType<ReplyActivity>().Single().Pages.Single().Markdown;
    private static JsonElement JsonValue<T>(T value) => JsonSerializer.SerializeToElement(value, Json);
    private static string Frames(params object[] frames) => string.Concat(frames.Select(frame => "data: " + JsonSerializer.Serialize(frame) + "\n\n"));
    private static async Task MustFail(Func<Task> run)
    {
        try { await run(); }
        catch (ClientFailure) { return; }
        throw new InvalidOperationException("An invalid edit was accepted.");
    }
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private sealed class Fixture(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }
}

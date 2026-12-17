using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Client;
using Streaik.Vercel.Models;

internal static class ChatParityChecks
{
    public static async Task RunAsync(CancellationToken token)
    {
        var folder = Directory.CreateTempSubdirectory("streaik-chat-parity-");
        try
        {
            var state = new LocalState(folder.FullName);
            CheckBadges(state);
            await CheckAttachmentsAsync(state, token);
        }
        finally { folder.Delete(true); }
    }

    private static void CheckBadges(LocalState state)
    {
        var settings = new Dictionary<string, JsonObject>
        {
            ["openai"] = JsonNode.Parse("""
                {"seed":0,"tools":[{"type":"file_search","vector_store_ids":[]},
                {"type":"shell","environment":{"type":"container_auto","skills":[{"type":"skill_reference","skill_id":""}]}},
                {"type":"tool_search","execution":"client"},{"type":"web_search","search_context_size":"low"},
                {"type":"web_search","search_context_size":"high"},{"type":"code_interpreter","container":{"type":"auto"}},
                {"type":"image_generation"}]}
                """)!.AsObject(),
            ["anthropic"] = JsonNode.Parse("""{"max_tokens":64,"tools":[{"type":"native_future_tool"}]}""")!.AsObject(),
            ["future"] = JsonNode.Parse("""{"tools":[{"type":"other_tool"}]}""")!.AsObject()
        };
        var badges = ChatProviderSettings.ToolBadges(ChatTarget.Gateway, ChatProtocol.ApiChat, ["openai/a", "openai/b", "anthropic/c"], settings);
        Require(badges.Select(badge => (badge.Provider, badge.Index, badge.Label)).SequenceEqual(
            new (string, int, string?)[] { ("openai", 1, "Shell"), ("openai", 3, "Web search"), ("openai", 4, "Web search"),
                ("openai", 5, "Code interpreter"), ("openai", 6, "Image generation"), ("anthropic", 0, "Native future tool") }), "effective native tool rows");
        Require(badges.Select(badge => badge.NativeType).SequenceEqual(
            ["shell", "web_search", "web_search", "code_interpreter", "image_generation", "native_future_tool"]),
            "retain the provider's exact type independently of the display label");
        Require(ChatProviderSettings.ToolBadges(ChatTarget.Gateway, ChatProtocol.Messages, ["openai/a", "anthropic/c"], settings).Single() == badges[^1]
            && ChatProviderSettings.ToolBadges(ChatTarget.Gateway, ChatProtocol.ApiChat, [], settings).Count == 0
            && ChatProviderSettings.ToolBadges(ChatTarget.Direct, ChatProtocol.ChatCompletions, ["future/x"], settings).Single().Label == "Other tool",
            "route, selection and passthrough filtering");
        var changed = ChatProviderSettings.WithoutTool(settings, badges[1])!;
        var rows = changed["openai"]["tools"]!.AsArray();
        Require(rows.Count == 6 && (string?)rows[3]?["search_context_size"] == "high" && (int?)changed["openai"]["seed"] == 0
            && ReferenceEquals(changed["anthropic"], settings["anthropic"]) && ChatProviderSettings.WithoutTool(changed, badges[1]) is null,
            "remove exact entry without applying normalized request values or touching other settings");
        Require(JsonNode.DeepEquals(rows[1], settings["openai"]["tools"]![1]) && settings["openai"]["tools"]!.AsArray().Count == 7,
            "projection or removal mutated saved options");
        changed = ChatProviderSettings.WithoutTool(changed, badges[^1])!;
        Require(changed["anthropic"]["tools"] is null && (int?)changed["anthropic"]["max_tokens"] == 64, "last tool cleanup");
        state.SaveChatProviderSettings("fixture", changed);
        var saved = state.ReadChatProviderSettings("fixture");
        Require(JsonNode.DeepEquals(saved["openai"], changed["openai"]) && JsonNode.DeepEquals(saved["anthropic"], changed["anthropic"]),
            "badge dismissal survives provider settings reload");
    }

    private static async Task CheckAttachmentsAsync(LocalState state, CancellationToken token)
    {
        var model = new CatalogItem("openai/fixture", "Fixture", null, [], "language");
        var toolRound = new ReplyAccumulator(model, ChatTarget.Gateway, DateTimeOffset.UtcNow);
        var finalRound = new ReplyAccumulator(model, ChatTarget.Gateway, DateTimeOffset.UtcNow);
        const string docType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
        const string docUri = "urn:openai:container-file:cntr_fixture:cfile_fixture";
        const string csvUri = "urn:fixture:report";
        byte[] docBytes = [0x50, 0x4b, 0x03, 0x04, 0x00, 0xff];
        const string csv = "\uFEFFname,city\r\nZoë,Utrecht\r\n";

        Tool(toolRound, "doc", new { structuredContent = new { uri = docUri, filename = "folder/De_stille_vuurtoren.docx" },
            content = new[] { new { type = "resource", resource = new { uri = docUri, mimeType = docType, blob = Convert.ToBase64String(docBytes) } } } });
        Tool(toolRound, "csv", new { structuredContent = new { uri = csvUri, filename = "Report.csv" },
            content = new[] { new { type = "resource", resource = new { uri = csvUri, mimeType = "text/csv", text = csv[1..] } } } });
        Tool(finalRound, "csv-bytes", new { type = "call", serverLabel = "streaik", output = JsonSerializer.Serialize(new
        {
            content = new[] { new { type = "resource", resource = new { uri = csvUri, mimeType = "text/csv", blob = Convert.ToBase64String(Encoding.UTF8.GetBytes(csv)) } } }
        }) });
        Tool(finalRound, "error", new { is_error = true, content = new[] { new { type = "image", data = "cG5n", mimeType = "image/png" } } });
        Tool(finalRound, "preview", new { content = new[] { new { type = "audio", data = "d2F2", mimeType = "audio/wav" } } }, preliminary: true);
        Tool(finalRound, "read", new { contents = new object[] { new { uri = "artifact://files/memo.bin", blob = "Ymln" },
            new { uri = "file:///C:/not-a-download", name = "private.bin" } } });
        Tool(finalRound, "remote", new { content = new[] { new { type = "resource_link", uri = "https://example.test/remote%20file.pdf" },
            new { type = "resource_link", uri = "https://name:password@example.test/private.pdf" } } });
        Apply(finalRound, new { type = "file", url = "data:image/png;base64,cG5n", mediaType = "image/png",
            providerMetadata = new { streaik = new { attachmentName = "folder/plot.png" } } });
        Apply(finalRound, new { type = "file", url = "data:text/markdown,%23%20R%C3%A9sum%C3%A9", mediaType = "text/markdown", filename = "draft.md" });
        Apply(finalRound, new { type = "file", url = "data:image/png;base64,not base64", mediaType = "image/png" });

        var conversation = new Conversation { Target = ChatTarget.Gateway,
            Messages = [PortableConversations.TextMessage(Role.user, "Create a file"), toolRound.Snapshot(true), finalRound.Snapshot(true)] };
        state.Save("fixture", conversation);
        await Check(conversation);
        await Check(state.History("fixture").Single());

        async Task Check(Conversation source)
        {
            var files = ConversationDocuments.OutputForReply(source.Messages);
            Require(files.Select(file => file.Name).SequenceEqual(["De_stille_vuurtoren.docx", "Report.csv", "memo.bin", "remote file.pdf", "plot.png", "draft.md"]),
                "one menu across tool continuations, with file parts and only usable results");
            Require((await Bytes(files[0])).SequenceEqual(docBytes) && (await Bytes(files[1])).SequenceEqual(Encoding.UTF8.GetBytes(csv))
                && (await Bytes(files[2])).SequenceEqual("big"u8.ToArray()) && files[3].Link?.Scheme == "https" && files[3].WriteContent is null
                && (await Bytes(files[4])).SequenceEqual("png"u8.ToArray()) && Encoding.UTF8.GetString(await Bytes(files[5])) == "# Résumé",
                "preserve original binary and UTF-8 bytes, preferring blobs to text for the same resource");
        }

        async Task<byte[]> Bytes(LibraryDocument file)
        {
            using var stream = new MemoryStream();
            await file.WriteContent!(stream, token);
            return stream.ToArray();
        }
    }

    private static void Tool(ReplyAccumulator reply, string id, object result, bool preliminary = false)
    {
        Apply(reply, new { type = "tool-input-available", toolCallId = id, toolName = "download_file", input = new { }, dynamic = true, providerExecuted = true });
        Apply(reply, new { type = "tool-output-available", toolCallId = id, output = result, preliminary, providerExecuted = true });
    }

    private static void Apply(ReplyAccumulator reply, object frame) => reply.Apply(JsonSerializer.SerializeToElement(frame));

    private static void Require(bool condition, string check)
    {
        if (!condition) throw new InvalidOperationException("Chat parity: " + check);
    }
}

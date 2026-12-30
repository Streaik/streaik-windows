using System.Text;
using System.Text.Json;
using Streaik.Client;
using Streaik.Vercel.Models;

internal static class AttachmentChecks
{
    private const string Image = "https://files.example.test/photo.png";
    private const string Pdf = "https://files.example.test/remote.pdf";
    private const string Page = "https://files.example.test/page?a=1";
    private const string PdfData = "data:application/pdf;base64,JVBERg==";

    internal static async Task RunAsync(CancellationToken token)
    {
        var stateDirectory = Directory.CreateTempSubdirectory("streaik-attachments-");
        try
        {
            var state = new LocalState(stateDirectory.FullName);
            File.WriteAllText(Path.Combine(stateDirectory.FullName, "settings.json"), """{"convertAttachmentsToText":false}""");
            var preferences = state.ReadPreferences();
            Require(!preferences.ConvertAttachmentsToText, "Conversion must default to off.");
            var hosted = state.ReadChatMcpSettings("test");
            Require(!hosted.FileReadPreference(false).Enabled && hosted.FileReadPreference(true).Allows("client"), "Legacy File read migration failed.");
            state.SaveChatMcpSettings("test", hosted with { FileRead = new(false, "server") });
            Require(state.ReadChatMcpSettings("test").FileReadPreference(true) is { Enabled: false, Execution: "server" },
                "Disabled File read must override the legacy value and retain execution.");
            Require(preferences.ChatFileUploadsEnabled && preferences.ChatMaxFileSizeMb == 25, "Older settings must default to uploads on and 25 MB per file.");
            preferences.ConvertAttachmentsToText = true;
            preferences.ChatFileUploadsEnabled = false;
            preferences.ChatMaxFileSizeMb = 100;
            state.Save(preferences);
            var reloaded = state.ReadPreferences();
            Require(reloaded is { ConvertAttachmentsToText: true, ChatFileUploadsEnabled: false, ChatMaxFileSizeMb: 100 },
                "Attachment preferences did not persist independently.");
            preferences.ChatMaxFileSizeMb = 101;
            state.Save(preferences);
            Require(state.ReadPreferences().ChatMaxFileSizeMb == 100, "Saved values above 100 MB must clamp.");
            preferences.ChatMaxFileSizeMb = 0;
            state.Save(preferences);
            Require(state.ReadPreferences().ChatMaxFileSizeMb == 1, "Saved values below 1 MB must clamp.");
        }
        finally { stateDirectory.Delete(recursive: true); }

        foreach (var invalid in new[] { "file:///C:/temp/file.pdf", "ftp://example.test/file", "https://user:pass@example.test/",
            "https://@example.test/", "//example.test/", "https:///foo", "https://example.test/" + new string('a', 4096) })
            Require(ChatAttachments.Link(invalid) is null, "Accepted an invalid link: " + invalid[..Math.Min(invalid.Length, 50)]);
        var document = Inline("notes.html", "<p>Extracted document text</p>");
        var markdown = Inline("notes.md", "# Draft");
        var yaml = Inline("example.yml", "label: Draft");
        var link = ChatAttachments.Link(Page)!;
        var raw = await ChatAttachments.PrepareAsync("  ", [document, link], false, token);
        Require(raw is [FileUIPart { MediaType: "text/html" }, FileUIPart { Url: Page }], "Conversion ran while off or attachment-only send added empty text.");
        var stored = new Conversation { Target = ChatTarget.Gateway, Messages = [
            new UIMessage { Id = "original", Role = Role.user, Parts = [raw[0], raw[1], raw[0], new FileUIPart
                { Filename = "photo.png", MediaType = "image/png", Url = "data:image/png;base64,AQID" }] },
            new UIMessage { Id = "reply", Role = Role.assistant, Parts = [raw[0]] }] };
        var before = PortableConversations.Write(stored);
        var outgoing = await ChatAttachments.ReadFilesAsync(stored.Messages, token);
        Require(outgoing[0].Parts is [TextUIPart note, FileUIPart { Url: Page }, TextUIPart repeated, FileUIPart { Filename: "photo.png" }]
            && ReferenceEquals(note, repeated) && note.Text.Contains("notes.html") && note.Text.Contains("Extracted document text")
            && ReferenceEquals(outgoing[1], stored.Messages[1]) && before == PortableConversations.Write(stored), "File read changed stored or non-user content.");
        stored.Messages.Add(new UIMessage { Id = "continuation", Role = Role.assistant, Parts = [new TextUIPart { Text = "continued" }] });
        Require(ChatAttachments.ForRequest(stored, outgoing).Messages.Last().Id == "continuation" && ReferenceEquals(stored, ChatAttachments.ForRequest(stored, null)),
            "File read lost a continuation or changed the disabled path.");
        var broken = await ChatAttachments.PrepareAsync("", [Inline("bad.json", "{")], false, token);
        await Reject(() => ChatAttachments.ReadFilesAsync([new UIMessage { Role = Role.user, Parts = broken }], token), "Could not extract text");
        try { await ChatAttachments.ReadFilesAsync(stored.Messages, new CancellationToken(true)); throw new Exception("File read ignored cancellation."); }
        catch (OperationCanceledException) { }
        var server = new Conversation { Target = ChatTarget.Gateway, Messages = [new UIMessage { Id = "original", Role = Role.user, Parts = raw }] };
        foreach (var protocol in new[] { ChatProtocol.ApiChat, ChatProtocol.Responses, ChatProtocol.Messages, ChatProtocol.ChatCompletions })
        {
            var request = ChatWire.Request(protocol, "echo/model", server, null, null, ChatToolChoice.None, preserveFiles: true);
            var payload = JsonSerializer.SerializeToElement(ChatWire.WithFileRead(request, protocol), PortableConversations.Json);
            Require(payload.GetProperty("tools").GetArrayLength() == 1 && payload.GetRawText().Contains("file_read") &&
                payload.GetRawText().Contains("notes.html") && !payload.GetRawText().Contains("Extracted document text"), "Incorrect File read wire format: " + protocol);
        }
        var converted = await ChatAttachments.PrepareAsync("  Ask  ", [document, markdown, yaml, Inline("photo.png", "png"), link], true, token);
        Require(converted is [TextUIPart { Text: "Ask" }, TextUIPart html, TextUIPart md, TextUIPart yml, FileUIPart { MediaType: "image/png" }, FileUIPart { Url: Page }]
            && html.Text.TrimEnd() == "\n\nFile: \"notes.html\"\nExtracted document text"
            && md.Text.EndsWith("\n# Draft", StringComparison.Ordinal) && yml.Text.EndsWith("\nlabel: Draft", StringComparison.Ordinal),
            "Conversion did not use document extraction and preserve original images and links.");
        var saved = new Conversation { Messages = [new UIMessage { Id = "attachment", Role = Role.user, Parts = [converted[1], raw[1]] }] };
        saved = PortableConversations.Parse(JsonSerializer.Serialize(saved, PortableConversations.Json));
        Require(ChatAttachments.ConvertedName(saved.Messages[0].Parts[0]) == "notes.html" && saved.Title == "notes.html"
            && PortableConversations.Text(saved.Messages[0]) == "" && !ChatDecisions.ConversationInput(saved.Messages).GetRawText().Contains("Extracted document text"),
            "Converted text was lost on round-trip or leaked into the visible prompt, title, or selector.");
        await Reject(() => ChatAttachments.PrepareAsync("", [Inline("broken.json", "{")], true, token), "Could not extract text");
        await Reject(() => ChatAttachments.PrepareAsync("", Enumerable.Repeat<ChatAttachment>(link, 11).ToArray(), false, token), "10 items");
        await VerifyLimitsAsync(document, link, token);
        await Reject(() => ChatAttachments.PrepareAsync("", [document with { OpenRead = _ => throw new IOException("local path") }], false, token), "could not read");
        await Reject(() =>
        {
            ChatAttachments.ValidateForRoute(ChatProtocol.ChatCompletions, [new UIMessage { Id = "unsupported", Role = Role.user, Parts = [raw[0]] }]);
            return Task.CompletedTask;
        }, "/v1/chat/completions");
    }

    private static async Task VerifyLimitsAsync(ChatFileAttachment document, ChatLinkAttachment link, CancellationToken token)
    {
        const int mb = 1024 * 1024;
        var twentyFive = document with { Size = 25 * mb };
        var hundred = document with { Size = 100 * mb };
        ChatAttachments.ValidateDraft([twentyFive, twentyFive, twentyFive, twentyFive, link]);
        ChatAttachments.ValidateDraft([hundred, link], maxFileMb: 100);
        ChatAttachments.ValidateDraft(Enumerable.Repeat<ChatAttachment>(link, 10).ToArray(), uploadsEnabled: false);
        Require(await ChatAttachments.PrepareAsync("", [link], false, token, uploadsEnabled: false) is [FileUIPart { Url: Page }],
            "Disabling file uploads should not prevent sending links.");
        await RejectLimit(() => ChatAttachments.PrepareAsync("", [twentyFive with { Size = twentyFive.Size + 1 }], false, token), ChatAttachmentLimit.PerFile, 25);
        await RejectLimit(() => ChatAttachments.PrepareAsync("", [hundred with { Size = hundred.Size + 1 }], false, token, maxFileMb: 100), ChatAttachmentLimit.PerFile, 100);
        await RejectLimit(() => ChatAttachments.PrepareAsync("", [twentyFive, twentyFive, twentyFive, twentyFive, document with { Size = 1 }], false, token),
            ChatAttachmentLimit.Total, 100);
        await RejectLimit(() => ChatAttachments.PrepareAsync("", [document], true, token, uploadsEnabled: false), ChatAttachmentLimit.UploadsDisabled, 0);
        await RejectLimit(() => ChatAttachments.PrepareAsync("", [twentyFive], false, token, maxFileMb: 1), ChatAttachmentLimit.PerFile, 1);

        var grew = document with { Size = 1, OpenRead = _ => Task.FromResult<Stream>(new NonSeekingStream(new byte[mb + 1])) };
        await RejectLimit(() => ChatAttachments.PrepareAsync("", [grew], false, token, maxFileMb: 1), ChatAttachmentLimit.PerFile, 1);
        // The first file leaves slightly under 100 MB. The second now exceeds that budget, but not the per-file limit.
        var grewToTotal = document with { Size = 1, OpenRead = _ => Task.FromResult<Stream>(new LengthOnlyStream(100L * mb)) };
        await RejectLimit(() => ChatAttachments.PrepareAsync("", [document, grewToTotal], false, token, maxFileMb: 100), ChatAttachmentLimit.Total, 100);
    }

    private sealed class NonSeekingStream(byte[] bytes) : MemoryStream(bytes, writable: false)
    {
        public override bool CanSeek => false;
    }

    private sealed class LengthOnlyStream(long length) : MemoryStream
    {
        public override long Length => length;
    }

    private static async Task RejectLimit(Func<Task> body, ChatAttachmentLimit limit, int mb)
    {
        try { await body(); }
        catch (ChatAttachmentLimitFailure failure) when (failure.Limit == limit && failure.LimitMb == mb) { return; }
        throw new InvalidOperationException($"Expected {limit} attachment failure ({mb} MB).");
    }

    internal static async Task<List<UIMessagePart>> CommonPartsAsync(ChatProtocol protocol, CancellationToken token) =>
        await ChatAttachments.PrepareAsync("", [ChatAttachments.Link(Image)!, Inline("file.pdf", "%PDF"),
            ChatAttachments.Link(Pdf)!, ChatAttachments.Link(Page)!, .. Extra(protocol)], false, token);

    private static IEnumerable<ChatAttachment> Extra(ChatProtocol protocol) => protocol switch
    {
        ChatProtocol.Responses => [Inline("notes.docx", "PK")],
        ChatProtocol.Messages => [Inline("notes.txt", "hello")],
        _ => []
    };

    internal static void AssertRequest(ChatProtocol protocol, JsonElement body)
    {
        var turn = body.GetProperty(protocol == ChatProtocol.Responses ? "input" : "messages").EnumerateArray()
            .First(message => message.TryGetProperty("role", out var role) && role.GetString() == "user");
        var parts = turn.GetProperty(protocol == ChatProtocol.ApiChat ? "parts" : "content");
        var types = parts.EnumerateArray().Select(part => part.GetProperty("type").GetString());
        string? Get(int index, string key) => parts[index].GetProperty(key).GetString();
        string? Nested(int index, string key, string field) => parts[index].GetProperty(key).GetProperty(field).GetString();
        switch (protocol)
        {
            case ChatProtocol.ApiChat:
                Require(types.SequenceEqual(["file", "file", "file", "file"]) && Get(0, "url") == Image && Get(1, "url") == PdfData
                    && Get(1, "filename") == "file.pdf" && Get(1, "mediaType") == "application/pdf" && Get(2, "url") == Pdf && Get(3, "url") == Page,
                    "Invalid API Chat file parts.");
                break;
            case ChatProtocol.Responses:
                Require(types.SequenceEqual(["input_image", "input_file", "input_file", "input_text", "input_file"])
                    && Get(0, "image_url") == Image && Get(1, "file_data") == PdfData && Get(1, "filename") == "file.pdf"
                    && Get(2, "file_url") == Pdf && Get(3, "text")?.Trim() == "Link: " + Page
                    && Get(4, "file_data")?.StartsWith("data:application/vnd.openxmlformats-officedocument.wordprocessingml.document;base64,", StringComparison.Ordinal) == true,
                    "Invalid Responses file parts.");
                break;
            case ChatProtocol.Messages:
                Require(types.SequenceEqual(["image", "document", "document", "text", "document"]) && Nested(0, "source", "url") == Image
                    && Nested(1, "source", "type") == "base64" && Nested(1, "source", "media_type") == "application/pdf"
                    && Nested(1, "source", "data") == "JVBERg==" && Nested(2, "source", "url") == Pdf && Get(3, "text")?.Trim() == "Link: " + Page
                    && Nested(4, "source", "type") == "text" && Nested(4, "source", "data") == "hello", "Invalid Messages file parts.");
                break;
            case ChatProtocol.ChatCompletions:
                Require(types.SequenceEqual(["image_url", "file", "text", "text"]) && Nested(0, "image_url", "url") == Image
                    && Nested(1, "file", "file_data") == PdfData && Nested(1, "file", "filename") == "file.pdf"
                    && Get(2, "text")?.Trim() == "Link: " + Pdf && Get(3, "text")?.Trim() == "Link: " + Page, "Invalid Chat Completions file parts.");
                break;
        }
    }

    private static ChatFileAttachment Inline(string name, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return new(name, "application/octet-stream", bytes.Length, _ => Task.FromResult<Stream>(new MemoryStream(bytes, writable: false)));
    }

    private static async Task Reject(Func<Task> body, string reason)
    {
        try { await body(); }
        catch (ClientFailure error) when (error.Message.Contains(reason, StringComparison.OrdinalIgnoreCase)) { return; }
        throw new InvalidOperationException("Expected attachment failure: " + reason);
    }

    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}

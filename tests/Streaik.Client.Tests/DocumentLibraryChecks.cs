using System.Text;
using Streaik.Client;

internal static class DocumentLibraryChecks
{
    internal static async Task RunAsync(CancellationToken token)
    {
        var temp = Directory.CreateTempSubdirectory("streaik-files-");
        try
        {
            var state = new LocalState(temp.FullName);
            var library = state.Documents("profile-one");
            var other = state.Documents("profile-two");
            var conversation = PortableConversations.Parse("""
                {"id":"files-fixture","metadata":{"name":"Documents in a conversation"},"messages":[
                  {"id":"input","role":"user","parts":[
                    {"type":"text","text":"This is not a file."},
                    {"type":"file","mediaType":"application/pdf","filename":"manual.pdf","url":"data:application/pdf;base64,cGRm"},
                    {"type":"file","mediaType":"image/png","filename":"photo.png","url":"data:image/png;base64,cGhvdG8="},
                    {"type":"text","text":"\n\nFile: \"notes.docx\"\nconverted notes","providerMetadata":{"streaik":{"attachmentName":"notes.docx"}}}
                  ]},
                  {"id":"first","role":"assistant","parts":[
                    {"type":"dynamic-tool","toolCallId":"link","toolName":"report","state":"output-available","output":{
                      "content":[{"type":"resource_link","uri":"https://example.test/report.csv","mimeType":"text/csv","name":"report.csv"}]}}
                  ]},
                  {"id":"second","role":"assistant","parts":[
                    {"type":"file","mediaType":"text/markdown","filename":"draft.md","url":"data:text/markdown,%23%20R%C3%A9sum%C3%A9"},
                    {"type":"file","mediaType":"video/mp4","filename":"clip.mp4","url":"https://example.test/clip.mp4"},
                    {"type":"tool-read_resource","toolCallId":"read","state":"output-available","output":{
                      "contents":[{"uri":"https://example.test/report.csv","mimeType":"text/csv","text":"name,score"},
                        {"uri":"https://example.test/guide.pdf","mimeType":"application/pdf"},
                        {"uri":"file:///C:/inaccessible.pdf","mimeType":"application/pdf"},
                        {"uri":"urn:example:speech","mimeType":"audio/wav","blob":"d2F2"}]}},
                    {"type":"tool-export","toolCallId":"binary","state":"output-available","output":{
                      "type":"mcp_call","output":"[{\"type\":\"resource\",\"resource\":{\"uri\":\"urn:artifact\",\"mimeType\":\"application/pdf\",\"name\":\"embedded.pdf\",\"blob\":\"cGRm\"}}]"}},
                    {"type":"tool-export","toolCallId":"pending","state":"output-available","preliminary":true,"output":{
                      "contents":[{"uri":"urn:pending","name":"pending.txt","text":"pending"}]}},
                    {"type":"tool-export","toolCallId":"error","state":"output-available","output":{
                      "isError":true,"contents":[{"uri":"urn:failed","name":"failed.txt","text":"error"}]}}
                  ]}
                ]}
                """);
            state.Save("profile-one", conversation);
            var chatPath = Directory.EnumerateFiles(Path.Combine(temp.FullName, "history"), "*.json", SearchOption.AllDirectories).Single();
            var original = await File.ReadAllTextAsync(chatPath, token);
            var files = ConversationDocuments.List(state.History("profile-one"), token);
            Require(files.Select(file => file.Name).Order(StringComparer.Ordinal).SequenceEqual(
                new[] { "draft.md", "embedded.pdf", "guide.pdf", "manual.pdf", "notes.docx", "report.csv" }), "document projection or media exclusion");
            Require(files.All(file => file.ConversationTitle == "Documents in a conversation" && file.LocalPath is null) &&
                files.Count(file => file.Source == DocumentSource.Input) == 2 && files.Count(file => file.Source == DocumentSource.Output) == 4,
                "conversation provenance and source");
            Require(await Read("manual.pdf") == "pdf" && await Read("embedded.pdf") == "pdf" && await Read("draft.md") == "# Résumé" &&
                await Read("report.csv") == "name,score" && await Read("notes.docx") == "converted notes" &&
                files.Single(file => file.Name == "notes.docx").SaveName == "notes.docx.txt", "embedded bytes, converted text, or URI duplicate precedence");
            var guide = files.Single(file => file.Name == "guide.pdf");
            Require(guide.Link?.AbsoluteUri == "https://example.test/guide.pdf" && guide.WriteContent is null, "remote reference must not be downloaded");
            Require(!Directory.Exists(library.Folder) && original == await File.ReadAllTextAsync(chatPath, token), "reading files changed disk state or rewrote the conversation");
            Require(ConversationDocuments.List(state.History("profile-two"), token).Count == 0, "conversation documents leaked across profiles");

            var upload = await Save("report.pdf", "application/pdf", "first");
            var duplicate = await Save("report.pdf", "application/pdf", "second");
            Require(Path.GetFileName(duplicate) == "report (2).pdf" && await File.ReadAllTextAsync(upload, token) == "first", "duplicate overwrote the original");
            await Save("draft.md", "text/markdown", "# Saved from a future editor");
            try { await Save("photo.tiff", null, "image"); throw new InvalidOperationException("Media import should have failed."); }
            catch (ClientFailure) { }
            var uploads = library.List();
            Require(uploads.Count == 3 && uploads.All(file => file.Source == DocumentSource.Upload && file.LocalPath is not null) &&
                other.List().Count == 0 && !Directory.Exists(other.Folder), "profile document folder or source isolation");
            state.Delete("profile-one", conversation.Id);
            Require(ConversationDocuments.List(state.History("profile-one"), token).Count == 0 && library.List().Count == 3,
                "deleting a conversation should remove only its computed documents");

            async Task<string> Read(string name)
            {
                using var stream = new MemoryStream();
                await files.Single(file => file.Name == name).WriteContent!(stream, token);
                return Encoding.UTF8.GetString(stream.ToArray());
            }

            async Task<string> Save(string name, string? mediaType, string body)
            {
                using var stream = new MemoryStream(Encoding.UTF8.GetBytes(body));
                return await library.SaveAsync(name, mediaType, stream, token);
            }
        }
        finally { temp.Delete(true); }
    }

    private static void Require(bool condition, string expected)
    {
        if (!condition) throw new InvalidOperationException("Files: " + expected);
    }
}

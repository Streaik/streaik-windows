using System.Text;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Client.PortableConversations;

namespace Streaik.Client;

/// <summary>A read-only projection of the Vercel UI messages, independent of the standalone document folder.</summary>
public static class ConversationDocuments
{
    private const string Binary = "application/octet-stream";
    private sealed record Candidate(LibraryDocument File, string? Resource = null, int Rank = 0);

    public static IReadOnlyList<LibraryDocument> List(IEnumerable<Conversation> history, CancellationToken token = default)
    {
        var result = new List<LibraryDocument>();
        foreach (var chat in history.OrderByDescending(chat => chat.Updated))
        {
            token.ThrowIfCancellationRequested();
            var documents = new List<Candidate>();
            var resources = new Dictionary<string, int>(StringComparer.Ordinal);
            var title = chat.Title;
            foreach (var message in chat.Messages)
            {
                token.ThrowIfCancellationRequested();
                if (message.Role != Role.assistant) resources.Clear();
                if (message.Role is not (Role.user or Role.assistant)) continue;
                var source = message.Role == Role.user ? DocumentSource.Input : DocumentSource.Output;
                foreach (var part in message.Parts)
                {
                    token.ThrowIfCancellationRequested();
                    foreach (var candidate in Files(part, source, title))
                    {
                        if (candidate.Resource is not { } uri) { documents.Add(candidate); continue; }
                        if (resources.TryAdd(uri, documents.Count)) { documents.Add(candidate); continue; }
                        var index = resources[uri];
                        if (candidate.Rank > documents[index].Rank) documents[index] = candidate;
                    }
                }
            }
            for (var i = documents.Count - 1; i >= 0; i--) result.Add(documents[i].File);
        }
        return result;
    }

    private static IEnumerable<Candidate> Files(UIMessagePart part, DocumentSource source, string title)
    {
        if (part.Type == "file")
        {
            // File parts can be typed SDK objects or portable JSON parts.
            var file = part as FileUIPart;
            var json = file is not null && file.Filename is not null ? default : Element(part);
            var name = file?.Filename ?? String(json, "filename") ?? AttachmentName(json);
            if (FromUrl(file?.Url ?? String(json, "url"), name, file?.MediaType ?? String(json, "mediaType"), source, title) is { } item)
                yield return new(item);
            yield break;
        }
        if (part.Type == "text")
        {
            if (source == DocumentSource.Input)
            {
                var element = Element(part);
                if (AttachmentName(element) is { } original && DocumentLibrary.FileName(original) is { } name &&
                    DocumentLibrary.IsDocument(name) && String(element, "text") is { } text)
                    yield return new(Converted(name, TextBody(text, original), title));
            }
            yield break;
        }
        if (source != DocumentSource.Output || part.Type is not "dynamic-tool" && !part.Type.StartsWith("tool-", StringComparison.Ordinal)) yield break;
        var tool = Element(part);
        if (String(tool, "state") != "output-available" || String(tool, "toolCallId") is null ||
            Value(tool, "preliminary").ValueKind == JsonValueKind.True) yield break;
        var output = Value(tool, "output");
        if (ToolOutputView.IsErrorResult(output)) yield break;
        var normalized = ToolOutputView.NormalizedResult(output);
        if (ToolOutputView.IsErrorResult(normalized)) yield break;
        var blocks = normalized.ValueKind == JsonValueKind.Array ? normalized : Value(normalized, "content");
        var read = blocks.ValueKind != JsonValueKind.Array;
        if (read) blocks = Value(normalized, "contents");
        if (blocks.ValueKind != JsonValueKind.Array) yield break;
        var structured = Value(normalized, "structuredContent");
        foreach (var block in blocks.EnumerateArray())
        {
            var resource = String(block, "type") == "resource_link" ? block : ToolOutputView.Resource(block, read);
            if (String(resource, "uri") is not { Length: > 0 } uri) continue;
            var rawName = String(resource, "name") ?? String(resource, "filename") ?? String(block, "name") ?? String(block, "filename") ??
                (String(structured, "uri") == uri ? String(structured, "filename") : null) ?? UrlName(uri);
            var blob = String(resource, "blob");
            var text = String(resource, "text");
            var media = ChatAttachments.MediaTypeForFile(rawName ?? "", ToolOutputView.Mime(resource));
            var name = DocumentLibrary.FileName(rawName) ?? FallbackName(media == Binary && text is not null ? "text/plain" : media);
            if (!DocumentLibrary.IsDocument(name, media)) continue;
            if (blob is not null && ToolOutputView.ValidBase64(blob))
                yield return new(new(name, media, source, title, WriteContent: (stream, token) => WriteBase64(stream, blob.AsMemory(), token)), uri, 2);
            else if (text is not null)
                yield return new(new(name, media == Binary ? "text/plain" : media, source, title, WriteContent: (stream, token) => WriteText(stream, text, token)), uri, 1);
            else if (ChatAttachments.HttpUri(uri) is { } link)
                yield return new(new(name, media, source, title, Link: link), uri);
        }
    }

    private static string? AttachmentName(JsonElement value) => String(Value(Value(value, "providerMetadata"), "streaik"), "attachmentName");

    private static LibraryDocument? FromUrl(string? url, string? rawName, string? mediaType, DocumentSource source, string title)
    {
        if (url is null) return null;
        if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = url.AsSpan(0, Math.Min(url.Length, 257)).IndexOf(',');
            if (comma < 5) return null;
            var header = url[5..comma];
            var encoded = header.EndsWith(";base64", StringComparison.OrdinalIgnoreCase);
            var dataType = ChatAttachments.NormalizeMediaType(header.Split(';', 2)[0]);
            var data = url.AsMemory(comma + 1);
            var media = ChatAttachments.MediaTypeForFile(rawName ?? "", mediaType);
            if (media == Binary && dataType is not null) media = dataType;
            var name = DocumentLibrary.FileName(rawName) ?? FallbackName(media);
            if (!DocumentLibrary.IsDocument(name, media) || !DocumentLibrary.IsDocument(name, dataType) ||
                encoded && !ToolOutputView.ValidBase64(data.Span)) return null;
            return new(name, media, source, title, WriteContent: encoded
                ? (stream, token) => WriteBase64(stream, data, token) : (stream, token) => WritePercentData(stream, data, token));
        }
        if (ChatAttachments.HttpUri(url) is not { } link) return null;
        var remoteName = DocumentLibrary.FileName(rawName ?? UrlName(link.AbsoluteUri));
        var remoteType = ChatAttachments.MediaTypeForFile(remoteName ?? "", mediaType);
        var nameForLink = remoteName ?? FallbackName(remoteType);
        return DocumentLibrary.IsDocument(nameForLink, remoteType) && DocumentLibrary.IsDocument(UrlName(link.AbsoluteUri) ?? "")
            ? new(nameForLink, remoteType, source, title, Link: link) : null;
    }

    private static LibraryDocument Converted(string name, string body, string title)
    {
        var media = ChatAttachments.MediaTypeForFile(name);
        if (!media.StartsWith("text/", StringComparison.Ordinal))
            return new(name, "text/plain", DocumentSource.Input, title, WriteContent: (stream, token) => WriteText(stream, body, token), SaveName: name + ".txt");
        return new(name, media, DocumentSource.Input, title, WriteContent: (stream, token) => WriteText(stream, body, token));
    }

    private static string TextBody(string text, string original)
    {
        foreach (var prefix in new[] { "\n\nFile: ", "\n\nMCP resource: " })
        {
            if (!text.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var end = text.IndexOf('\n', prefix.Length);
            if (end < 0) continue;
            try { if (JsonSerializer.Deserialize<string>(text[prefix.Length..end]) == original) return text[(end + 1)..]; }
            catch (JsonException) { }
        }
        return text;
    }

    private static string? UrlName(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme is not ("data" or "urn") && uri.AbsolutePath.TrimEnd('/').Split('/').LastOrDefault() is { Length: > 0 } leaf
        ? Uri.UnescapeDataString(leaf) : null;

    private static string FallbackName(string media) => "attachment." + (media switch
    {
        "text/plain" => "txt", "text/markdown" => "md", "application/pdf" => "pdf", "application/msword" => "doc",
        "application/vnd.openxmlformats-officedocument.wordprocessingml.document" => "docx",
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" => "xlsx",
        "application/vnd.openxmlformats-officedocument.presentationml.presentation" => "pptx",
        _ => media.Split('/').Last() is { Length: > 0 and <= 8 } subtype && subtype.All(char.IsAsciiLetterOrDigit) && subtype != "octet" ? subtype : "bin"
    });

    private static Task WriteText(Stream stream, string text, CancellationToken token) => stream.WriteAsync(Encoding.UTF8.GetBytes(text), token).AsTask();

    private static Task WriteBase64(Stream stream, ReadOnlyMemory<char> data, CancellationToken token)
    {
        var bytes = new byte[(data.Length + 3) / 4 * 3];
        ReadOnlySpan<char> input = data.Span;
        Span<char> tail = stackalloc char[4];
        var remainder = input.Length % 4;
        var size = input.Length - remainder;
        if (!Convert.TryFromBase64Chars(input[..size], bytes, out var written)) throw new FormatException();
        if (remainder != 0)
        {
            tail.Fill('=');
            input[size..].CopyTo(tail);
            if (!Convert.TryFromBase64Chars(tail, bytes.AsSpan(written), out var last)) throw new FormatException();
            written += last;
        }
        return stream.WriteAsync(bytes.AsMemory(0, written), token).AsTask();
    }

    private static Task WritePercentData(Stream stream, ReadOnlyMemory<char> data, CancellationToken token)
    {
        var bytes = new byte[Encoding.UTF8.GetByteCount(data.Span)];
        var length = Encoding.UTF8.GetBytes(data.Span, bytes);
        var written = 0;
        for (var i = 0; i < length; i++)
        {
            var b = bytes[i];
            if (b == '%' && i + 2 < length && Hex(bytes[i + 1]) is >= 0 and var high && Hex(bytes[i + 2]) is >= 0 and var low)
            { b = (byte)(high * 16 + low); i += 2; }
            bytes[written++] = b;
        }
        return stream.WriteAsync(bytes.AsMemory(0, written), token).AsTask();
    }

    private static int Hex(byte value) => value is >= (byte)'0' and <= (byte)'9' ? value - '0'
        : (value | 32) is >= 'a' and <= 'f' ? (value | 32) - 'a' + 10 : -1;
}

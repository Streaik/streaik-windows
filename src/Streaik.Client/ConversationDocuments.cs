using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Client.PortableConversations;

namespace Streaik.Client;

/// <summary>A read-only projection of the Vercel UI messages, independent of the standalone document folder.</summary>
public static class ConversationDocuments
{
    private const string Binary = "application/octet-stream";
    private sealed record Candidate(LibraryDocument File, string? Resource = null, int Rank = 0, bool NameIsFallback = false);
    // File and tool parts are immutable snapshots and reused by the reply accumulator between deltas.
    private static readonly ConditionalWeakTable<UIMessagePart, Candidate[]> ReplyFiles = new();

    public static IReadOnlyList<LibraryDocument> OutputForReply(IEnumerable<UIMessage> rounds)
    {
        var files = new List<Candidate>();
        var resources = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var message in rounds)
        {
            if (message.Role != Role.assistant) continue;
            foreach (var part in message.Parts)
            {
                if (part.Type is not ("file" or "dynamic-tool") && !part.Type.StartsWith("tool-", StringComparison.Ordinal)) continue;
                foreach (var candidate in ReplyFiles.GetValue(part, static part => Files(part, DocumentSource.Output, null, reply: true).ToArray()))
                {
                    if (candidate.Resource is not { } uri || resources.TryAdd(uri, files.Count)) { files.Add(candidate); continue; }
                    var index = resources[uri];
                    var previous = files[index];
                    var preferred = candidate.Rank > previous.Rank ? candidate : previous;
                    var other = preferred == previous ? candidate : previous;
                    files[index] = preferred.NameIsFallback && !other.NameIsFallback
                        ? preferred with { File = preferred.File with { Name = other.File.Name }, NameIsFallback = false } : preferred;
                }
            }
        }
        return files.Select((candidate, index) => candidate.NameIsFallback
            ? candidate.File with { Name = $"attachment-{index + 1}{Path.GetExtension(candidate.File.Name)}" }
            : candidate.File).ToArray();
    }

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

    private static IEnumerable<Candidate> Files(UIMessagePart part, DocumentSource source, string? title, bool reply = false)
    {
        if (part.Type == "file")
        {
            // File parts can be typed SDK objects or portable JSON parts.
            var file = part as FileUIPart;
            var json = file is not null && file.Filename is not null ? default : Element(part);
            var name = file?.Filename ?? String(json, "filename") ?? AttachmentName(json);
            if (FromUrl(file?.Url ?? String(json, "url"), name, file?.MediaType ?? String(json, "mediaType"), source, title, reply) is { } item)
                yield return item;
            yield break;
        }
        if (part.Type == "text")
        {
            if (source == DocumentSource.Input)
            {
                var element = Element(part);
                if (AttachmentName(element) is { } original && DocumentLibrary.FileName(original) is { } name &&
                    DocumentLibrary.IsDocument(name) && String(element, "text") is { } text)
                    yield return new(Converted(name, TextBody(text, original), title!));
            }
            yield break;
        }
        if (source != DocumentSource.Output || part.Type is not "dynamic-tool" && !part.Type.StartsWith("tool-", StringComparison.Ordinal)) yield break;
        var tool = Element(part);
        if (String(tool, "state") != "output-available" || String(tool, "toolCallId") is not { Length: > 0 } ||
            Value(Value(tool, "approval"), "approved").ValueKind == JsonValueKind.False ||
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
            var kind = String(block, "type");
            if (reply && !read && kind is ("image" or "audio"))
            {
                if (String(block, "data") is { Length: > 0 } data && ToolOutputView.ValidBase64(data))
                {
                    var embeddedName = DocumentLibrary.FileName(String(block, "name") ?? String(block, "filename"));
                    var embeddedMedia = ChatAttachments.MediaTypeForFile(embeddedName ?? "", ToolOutputView.Mime(block));
                    yield return new(new(embeddedName ?? FallbackName(embeddedMedia), embeddedMedia, source, title,
                        WriteContent: (stream, token) => WriteBase64(stream, data.AsMemory(), token)), NameIsFallback: embeddedName is null);
                }
                continue;
            }
            var resource = kind == "resource_link" ? block : ToolOutputView.Resource(block, read);
            if (String(resource, "uri") is not { Length: > 0 } uri) continue;
            var rawName = String(resource, "name") ?? String(resource, "filename") ?? String(block, "name") ?? String(block, "filename") ??
                (String(structured, "uri") == uri ? String(structured, "filename") : null) ?? UrlName(uri);
            var blob = String(resource, "blob");
            var text = String(resource, "text");
            var media = ChatAttachments.MediaTypeForFile(rawName ?? "", ToolOutputView.Mime(resource));
            var filename = DocumentLibrary.FileName(rawName);
            var name = filename ?? FallbackName(media == Binary && text is not null ? "text/plain" : media);
            if (!reply && !DocumentLibrary.IsDocument(name, media)) continue;
            if (blob is not null && ToolOutputView.ValidBase64(blob))
                yield return new(new(name, media, source, title, WriteContent: (stream, token) => WriteBase64(stream, blob.AsMemory(), token)), uri, 2, filename is null);
            else if (text is not null)
            {
                if (!reply || IsCsv(media, name))
                    yield return new(new(name, media == Binary ? "text/plain" : media, source, title,
                        WriteContent: (stream, token) => WriteText(stream, text, token)), uri, 1, filename is null);
            }
            else if (ChatAttachments.HttpUri(uri) is { } link)
                yield return new(new(name, media, source, title, Link: link), uri, NameIsFallback: filename is null);
        }
    }

    private static bool IsCsv(string media, string name) => Path.GetExtension(name).Equals(".csv", StringComparison.OrdinalIgnoreCase)
        || media is "text/csv" or "application/csv" or "text/x-csv" or "application/x-csv" or "text/comma-separated-values";

    private static string? AttachmentName(JsonElement value) => String(Value(Value(value, "providerMetadata"), "streaik"), "attachmentName");

    private static Candidate? FromUrl(string? url, string? rawName, string? mediaType, DocumentSource source, string? title, bool reply)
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
            if (media == Binary) media = dataType ?? (reply ? "text/plain" : Binary);
            var filename = DocumentLibrary.FileName(rawName);
            var name = filename ?? FallbackName(media);
            if ((!reply && (!DocumentLibrary.IsDocument(name, media) || !DocumentLibrary.IsDocument(name, dataType))) ||
                encoded && !ToolOutputView.ValidBase64(data.Span)) return null;
            return new(new(name, media, source, title, WriteContent: encoded
                ? (stream, token) => WriteBase64(stream, data, token) : (stream, token) => WritePercentData(stream, data, token)), NameIsFallback: filename is null);
        }
        if (ChatAttachments.HttpUri(url) is not { } link) return null;
        var remoteName = DocumentLibrary.FileName(rawName ?? UrlName(link.AbsoluteUri));
        var remoteType = ChatAttachments.MediaTypeForFile(remoteName ?? "", mediaType);
        var nameForLink = remoteName ?? FallbackName(remoteType);
        return reply || DocumentLibrary.IsDocument(nameForLink, remoteType) && DocumentLibrary.IsDocument(UrlName(link.AbsoluteUri) ?? "")
            ? new(new(nameForLink, remoteType, source, title, Link: link), NameIsFallback: remoteName is null) : null;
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
        "image/jpeg" => "jpg", "image/svg+xml" => "svg", "audio/mpeg" => "mp3", "video/quicktime" => "mov",
        "application/csv" or "text/x-csv" or "application/x-csv" or "text/comma-separated-values" => "csv",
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

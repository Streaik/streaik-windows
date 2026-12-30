using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Streaik.Decoders;
using Streaik.Vercel.Models;

namespace Streaik.Client;

public abstract record ChatAttachment(string Name, string MediaType);
public sealed record ChatFileAttachment(string Name, string MediaType, long Size, Func<CancellationToken, Task<Stream>> OpenRead)
    : ChatAttachment(Name, MediaType);
public sealed record ChatLinkAttachment(string Name, string MediaType, string Url) : ChatAttachment(Name, MediaType);
public sealed record ChatMcpResourceAttachment(string Name, McpChatConnection Connection, string Uri, IReadOnlyList<UIMessagePart> Parts, long Size)
    : ChatAttachment(Name, "application/octet-stream");

public enum ChatAttachmentLimit { UploadsDisabled, PerFile, Total }

public sealed class ChatAttachmentLimitFailure(ChatAttachmentLimit limit, int limitMb = 0) : Exception(limit switch
{
    ChatAttachmentLimit.UploadsDisabled => "Chat file uploads are turned off.",
    ChatAttachmentLimit.PerFile => $"Choose files up to {limitMb} MB each.",
    _ => $"Add up to {limitMb} MB of attachments per message."
})
{
    public ChatAttachmentLimit Limit { get; } = limit;
    public int LimitMb { get; } = limitMb;
}

public static class ChatAttachments
{
    public const int CountLimit = 10;
    public const int MinFileMb = 1;
    public const int DefaultFileMb = 25;
    public const int MaxFileMb = 100;
    public const int TotalMb = 100;
    public const int BytesPerMb = 1024 * 1024;
    private const int TotalByteLimit = TotalMb * BytesPerMb;
    private const string Binary = "application/octet-stream";
    private static readonly Dictionary<string, string> MediaTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".txt"] = "text/plain", [".log"] = "text/plain", [".md"] = "text/markdown", [".markdown"] = "text/markdown",
        [".json"] = "application/json", [".jsonl"] = "application/jsonl", [".xml"] = "application/xml",
        [".csv"] = "text/csv", [".tsv"] = "text/tab-separated-values", [".html"] = "text/html", [".htm"] = "text/html",
        [".xhtml"] = "application/xhtml+xml", [".rtf"] = "application/rtf", [".yml"] = "application/yaml", [".yaml"] = "application/yaml",
        [".css"] = "text/css", [".js"] = "text/javascript", [".ts"] = "text/plain", [".doc"] = "application/msword",
        [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".gif"] = "image/gif", [".webp"] = "image/webp",
        [".mp3"] = "audio/mpeg", [".m4a"] = "audio/mp4", [".wav"] = "audio/wav", [".aac"] = "audio/aac", [".flac"] = "audio/flac",
        [".ogg"] = "audio/ogg", [".mp4"] = "video/mp4", [".m4v"] = "video/mp4", [".mov"] = "video/quicktime",
        [".webm"] = "video/webm", [".mpeg"] = "video/mpeg"
    };

    public static string MediaTypeForFile(string name, string? contentType = null) =>
        NormalizeMediaType(contentType) is { } type && type != Binary ? type : InferMediaType(name) ?? Binary;

    public static ChatLinkAttachment? Link(string input) => HttpUri(input) is { } uri
        ? new(uri.Host + uri.AbsolutePath.TrimEnd('/'), InferMediaType(uri.AbsolutePath) ?? "text/html", uri.AbsoluteUri) : null;

    internal static Uri? HttpUri(string input)
    {
        var value = input.Trim();
        var authorityStart = value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? 8
            : value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? 7 : 0;
        if (input.Length > 4096 || authorityStart == 0 || value.Any(char.IsControl) || value.Contains('\\')) return null;
        var authority = value.AsSpan(authorityStart);
        var end = authority.IndexOfAny('/', '?', '#');
        if ((end < 0 ? authority : authority[..end]).Contains('@')) return null;
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.IsWellFormedOriginalString()
            && uri.Host.Length != 0 && uri.UserInfo.Length == 0 ? uri : null;
    }

    internal static string? NormalizeMediaType(string? contentType)
    {
        if (!MediaTypeHeaderValue.TryParse(contentType, out var type) || type.MediaType is not { } media
            || !media.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '+' or '.' or '-' or '_')) return null;
        return media.ToLowerInvariant();
    }

    private static string? InferMediaType(string name) => DocumentMediaTypes.InferFromFileName(null, name)
        ?? MediaTypes.GetValueOrDefault(Path.GetExtension(name));

    public static int NormalizeFileLimit(int maxFileMb) => Math.Clamp(maxFileMb, MinFileMb, MaxFileMb);

    public static ChatAttachmentLimitFailure? CheckLimits(IReadOnlyList<ChatAttachment> attachments, bool uploadsEnabled, int maxFileMb)
    {
        maxFileMb = NormalizeFileLimit(maxFileMb);
        var fileByteLimit = maxFileMb * BytesPerMb;
        long total = attachments.OfType<ChatMcpResourceAttachment>().Sum(resource => resource.Size);
        foreach (var file in attachments.OfType<ChatFileAttachment>())
        {
            if (!uploadsEnabled) return new(ChatAttachmentLimit.UploadsDisabled);
            if (file.Size > fileByteLimit) return new(ChatAttachmentLimit.PerFile, maxFileMb);
            total += Math.Max(0, file.Size);
        }
        return total > TotalByteLimit ? new(ChatAttachmentLimit.Total, TotalMb) : null;
    }

    public static void ValidateDraft(IReadOnlyList<ChatAttachment> attachments, bool uploadsEnabled = true, int maxFileMb = DefaultFileMb)
    {
        if (attachments.Count > CountLimit) throw new ClientFailure($"Attach up to {CountLimit} items per message.");
        if (CheckLimits(attachments, uploadsEnabled, maxFileMb) is { } failure) throw failure;
        foreach (var file in attachments.OfType<ChatFileAttachment>())
            if (file.Size <= 0) throw new ClientFailure($"“{file.Name}” is empty.");
    }

    public const string FileReadKind = "file_read";

    // Prepare a turn-local view. Never replace the parts held by the conversation library.
    public static async Task<List<UIMessage>> ReadFilesAsync(IEnumerable<UIMessage> messages, CancellationToken token)
    {
        var result = new List<UIMessage>();
        var converted = new Dictionary<(string Name, string Url), UIMessagePart>();
        foreach (var message in messages)
        {
            token.ThrowIfCancellationRequested();
            if (message.Role != Role.user || !message.Parts.Any(part => part.Type == "file")) { result.Add(message); continue; }
            var parts = message.Parts.ToList();
            for (var i = 0; i < parts.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                if (parts[i].Type != "file") continue;
                var file = ChatAttachmentWire.ReadFile(ChatProtocol.ApiChat, parts[i]);
                if (file.Link) continue;
                var media = MediaTypeForFile(file.Name, file.Media);
                if (!DocumentDecoder.Default.Supports(new MediaTypeHeaderValue(media)) && !IsTextLike(media)) continue;
                if (converted.TryGetValue((file.Name, file.Url), out var previous)) { parts[i] = previous; continue; }
                if (file.Url.Length - file.DataStart > (DocumentDecoder.MaxInputBytes + 2) / 3 * 4)
                    throw new ClientFailure($"“{file.Name}” is too large to convert to text (8 MB limit). Turn off conversion to attach the original file.");
                byte[] bytes;
                try { bytes = file.Url.StartsWith($"data:{file.Media},", StringComparison.OrdinalIgnoreCase)
                    ? Encoding.UTF8.GetBytes(Uri.UnescapeDataString(file.Data)) : Convert.FromBase64String(file.Data); }
                catch (FormatException) { throw new ClientFailure($"“{file.Name}” is not a valid attachment."); }
                var content = await ConvertToTextAsync(file.Name, media, bytes, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (content is not null) parts[i] = converted[(file.Name, file.Url)] = AsText(file.Name, content);
            }
            result.Add(new UIMessage { Id = message.Id, Role = message.Role, Metadata = message.Metadata, Parts = parts });
        }
        return result;
    }

    private static TextUIPart AsText(string name, string text) => new() { Text = $"\n\nFile: {JsonSerializer.Serialize(name)}\n{text}",
        ProviderMetadata = new() { ["streaik"] = new Dictionary<string, string> { ["attachmentName"] = name } } };

    // Later tool rounds are appended to the real conversation. Reuse the prepared prefix on every request.
    internal static Conversation ForRequest(Conversation stored, IReadOnlyList<UIMessage>? prepared) => prepared is null ? stored : new()
    {
        Id = stored.Id, Metadata = stored.Metadata, Extra = stored.Extra,
        Messages = [.. prepared, .. stored.Messages.Skip(prepared.Count)]
    };

    public static async Task<List<UIMessagePart>> PrepareAsync(string text, IReadOnlyList<ChatAttachment> attachments,
        bool convert, CancellationToken token, bool uploadsEnabled = true, int maxFileMb = DefaultFileMb)
    {
        maxFileMb = NormalizeFileLimit(maxFileMb);
        ValidateDraft(attachments, uploadsEnabled, maxFileMb);
        var parts = new List<UIMessagePart>();
        if (text.Trim() is { Length: > 0 } prompt) parts.Add(new TextUIPart { Text = prompt });
        var remaining = TotalByteLimit - (int)attachments.OfType<ChatMcpResourceAttachment>().Sum(resource => resource.Size);
        var fileByteLimit = maxFileMb * BytesPerMb;
        foreach (var item in attachments)
        {
            token.ThrowIfCancellationRequested();
            if (item is ChatMcpResourceAttachment resource)
            {
                parts.AddRange(resource.Parts);
                continue;
            }
            if (item is ChatLinkAttachment link)
            {
                parts.Add(new FileUIPart { Filename = link.Name, MediaType = link.MediaType, Url = link.Url });
                continue;
            }

            var file = (ChatFileAttachment)item;
            var media = MediaTypeForFile(file.Name, file.MediaType);
            var bytes = await ReadAsync(file, fileByteLimit, maxFileMb, remaining, token).ConfigureAwait(false);
            remaining -= bytes.Length;
            if (convert && await ConvertToTextAsync(file.Name, media, bytes, token).ConfigureAwait(false) is { } converted)
                parts.Add(AsText(file.Name, converted));
            else
                parts.Add(new FileUIPart { Filename = file.Name, MediaType = media, Url = DataUrl(media, bytes) });
        }
        return parts;
    }

    private static string DataUrl(string media, ReadOnlyMemory<byte> bytes)
    {
        var prefix = $"data:{media};base64,";
        // Write directly into the final URL instead of allocating a second Base64-sized string.
        return string.Create(prefix.Length + (bytes.Length + 2) / 3 * 4, (Prefix: prefix, Bytes: bytes), static (output, state) =>
        {
            state.Prefix.AsSpan().CopyTo(output);
            Convert.TryToBase64Chars(state.Bytes.Span, output[state.Prefix.Length..], out _);
        });
    }

    // Also accepts text-like formats the web composer converts, without treating unknown binary as text.
    private static async Task<string?> ConvertToTextAsync(string name, string media, ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        var decoder = DocumentDecoder.Default;
        var supported = decoder.Supports(new MediaTypeHeaderValue(media));
        if (!supported && !IsTextLike(media)) return null;
        if (bytes.Length > DocumentDecoder.MaxInputBytes)
            throw new ClientFailure($"“{name}” is too large to convert to text (8 MB limit). Turn off conversion to attach the original file.");

        if (supported)
        {
            if (await decoder.TryDecodeAsync(bytes, media, token).ConfigureAwait(false) is { } decoded) return decoded.Text;
        }
        else
        {
            try
            {
                if (await DocumentText.ReadAsync(bytes, null, DocumentDecoder.MaxTextCharacters, token).ConfigureAwait(false)
                    is { } text && !string.IsNullOrWhiteSpace(text)) return text;
            }
            catch (DecoderFallbackException) { }
        }
        throw new ClientFailure($"Could not extract text from “{name}”. Turn off conversion to attach the original file.");
    }

    internal static bool IsTextLike(string media) => media.StartsWith("text/", StringComparison.Ordinal)
        || media is "application/jsonl" or "application/x-ndjson" or "application/yaml" or "application/x-yaml" or "application/yml"
        || media.StartsWith("application/", StringComparison.Ordinal) && (media.EndsWith("+json", StringComparison.Ordinal) || media.EndsWith("+xml", StringComparison.Ordinal));

    private static async Task<ReadOnlyMemory<byte>> ReadAsync(ChatFileAttachment file, int fileByteLimit, int maxFileMb,
        int remaining, CancellationToken token)
    {
        var limit = Math.Min(fileByteLimit, remaining);
        try
        {
            await using var input = await file.OpenRead(token).ConfigureAwait(false);
            if (input.CanSeek && input.Length > limit) throw TooLarge();
            using var bytes = new MemoryStream((int)Math.Min(file.Size, limit));
            var buffer = new byte[64 * 1024];
            int count;
            while ((count = await input.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, limit - (int)bytes.Length + 1)), token).ConfigureAwait(false)) != 0)
            {
                if (count > limit - bytes.Length) throw TooLarge();
                bytes.Write(buffer, 0, count);
            }
            if (bytes.Length == 0) throw new ClientFailure($"“{file.Name}” is empty.");
            return bytes.GetBuffer().AsMemory(0, (int)bytes.Length);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            token.ThrowIfCancellationRequested();
            throw new ClientFailure($"Windows could not read “{file.Name}”. Remove it and attach it again.");
        }

        ChatAttachmentLimitFailure TooLarge() => fileByteLimit <= remaining
            ? new(ChatAttachmentLimit.PerFile, maxFileMb) : new(ChatAttachmentLimit.Total, TotalMb);
    }

    public static void ValidateForRoute(ChatProtocol protocol, IEnumerable<UIMessage> messages) => ChatAttachmentWire.Validate(protocol, messages);

    public static string? ConvertedName(UIMessagePart part) => part.Type == "text"
        ? PortableConversations.String(PortableConversations.Value(PortableConversations.Value(PortableConversations.Element(part),
            "providerMetadata"), "streaik"), "attachmentName") : null;

    public static string? DisplayName(UIMessagePart part)
    {
        if (part.Type != "file") return ConvertedName(part);
        if (part is FileUIPart file) return file.Filename ?? "Attachment";
        var element = PortableConversations.Element(part);
        return PortableConversations.String(element, "filename") ?? "Attachment";
    }
}

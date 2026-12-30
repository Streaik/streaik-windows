using System.Buffers.Text;
using System.Text;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.Responses;
using Streaik.Vercel.Models;
using static Streaik.Client.PortableConversations;

namespace Streaik.Client;

internal static class ChatAttachmentWire
{
    internal sealed record File(string Name, string Media, string Url, int DataStart)
    {
        public bool Link => DataStart == 0;
        public bool Image => Media.StartsWith("image/", StringComparison.Ordinal);
        public bool Pdf => Media == "application/pdf";
        public string Data => Url[DataStart..];
        public string LinkText => $"\n\nLink: {Url}";
    }

    public static void Validate(ChatProtocol protocol, IEnumerable<UIMessage> messages)
    {
        foreach (var message in messages.Where(message => message.Role == Role.user))
            foreach (var part in message.Parts.Where(part => part.Type == "file")) ReadFile(protocol, part);
    }

    internal static File ReadFile(ChatProtocol protocol, UIMessagePart part)
    {
        var element = part is FileUIPart ? default : Element(part);
        var name = (part as FileUIPart)?.Filename ?? String(element, "filename") ?? "attachment";
        var url = (part as FileUIPart)?.Url ?? String(element, "url");
        var media = ChatAttachments.NormalizeMediaType((part as FileUIPart)?.MediaType ?? String(element, "mediaType"));
        if (url is null || media is null)
            throw new ClientFailure($"“{name}” is not a valid attachment.");
        var prefix = $"data:{media};base64,";
        if (!url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            // Older web exports can contain a non-base64 data URL. Keep API Chat replay lossless.
            if (protocol == ChatProtocol.ApiChat && url.StartsWith($"data:{media},", StringComparison.OrdinalIgnoreCase))
                return new(name, media, url, 5 + media.Length + 1);
            if (ChatAttachments.HttpUri(url) is null) throw new ClientFailure($"“{name}” is not a valid file or HTTP(S) link.");
            return new(name, media, url, 0);
        }

        var file = new File(name, media, url, prefix.Length);
        if (!(protocol is ChatProtocol.ApiChat or ChatProtocol.Responses || file.Image || file.Pdf
            || (protocol == ChatProtocol.Messages && media == "text/plain")))
            throw new ClientFailure($"/{protocol.Path()} does not support “{name}” ({media}). Choose a compatible route or convert supported files to text.");
        if (protocol == ChatProtocol.Messages && media == "text/plain" && !Base64.IsValid(url.AsSpan(prefix.Length)))
            throw new ClientFailure($"“{name}” is not a valid attachment.");
        return file;
    }

    internal sealed record NativeContent(string Text, UIMessagePart[] Parts)
    {
        public static NativeContent From(IEnumerable<UIMessagePart> parts)
        {
            var filtered = parts.Where(part => part.Type is "file" || part.Type == "text" && PartText(part).Length != 0).ToArray();
            return new(string.Join("\n\n", filtered.Where(part => part.Type == "text").Select(PartText)), filtered);
        }

        private bool HasFiles => Parts.Any(part => part.Type == "file");
        public bool HasContent => Parts.Length > 0;

        public ResponseMessageContent ForResponses(bool agentFiles = false) => !HasFiles ? new(Text) : new(Parts.Select<UIMessagePart, ResponseContentPart>(part =>
        {
            if (part.Type == "text") return new InputTextPart(PartText(part));
            var file = ReadFile(ChatProtocol.Responses, part);
            if (file.Image && !agentFiles) return new InputImagePart { ImageUrl = file.Url };
            if (!file.Link) return new InputFilePart { FileData = file.Url, Filename = file.Name };
            if (file.Pdf || agentFiles) return new InputFilePart { FileUrl = file.Url, Filename = agentFiles ? file.Name : null };
            return new InputTextPart(file.LinkText);
        }));

        public MessagesContent ForMessages(bool agentFiles = false) => !HasFiles ? new(Text) : new(Parts.Select(part =>
        {
            if (part.Type == "text") return new MessageContentBlock { Type = "text", Text = PartText(part) };
            var file = ReadFile(agentFiles ? ChatProtocol.Responses : ChatProtocol.Messages, part);
            if (agentFiles) return new MessageContentBlock { Type = "document", Title = file.Name, Source = file.Link
                ? new() { Type = "url", Url = file.Url } : new() { Type = "base64", MediaType = file.Media, Data = file.Data } };
            if (file.Link && !(file.Pdf || file.Image)) return new MessageContentBlock { Type = "text", Text = file.LinkText };
            var source = file.Link ? new MessageSource { Type = "url", Url = file.Url }
                : file.Media == "text/plain" ? new MessageSource { Type = "text", MediaType = file.Media,
                    Data = Encoding.UTF8.GetString(Convert.FromBase64String(file.Data)) }
                : new MessageSource { Type = "base64", MediaType = file.Media, Data = file.Data };
            return new MessageContentBlock { Type = file.Image ? "image" : "document", Source = source };
        }).ToList());

        public ChatMessageContent ForCompletions(bool agentFiles = false) => !HasFiles ? new(Text) : new(Parts.Select<UIMessagePart, ChatMessageContentPart>(part =>
        {
            if (part.Type == "text") return new ChatMessageTextPart { Text = PartText(part) };
            var file = ReadFile(agentFiles ? ChatProtocol.Responses : ChatProtocol.ChatCompletions, part);
            if (agentFiles) return new ChatMessageFilePart { File = new() { Filename = file.Name, FileData = file.Url } };
            if (file.Image) return new ChatMessageImagePart { ImageUrl = new() { Url = file.Url } };
            if (!file.Link) return new ChatMessageFilePart { File = new() { Filename = file.Name, FileData = file.Url } };
            return new ChatMessageTextPart { Text = file.LinkText };
        }));

        public object ForProtocol(ChatProtocol protocol, bool agentFiles = false) => !HasFiles ? Text : protocol switch
        {
            ChatProtocol.Responses => ForResponses(agentFiles),
            ChatProtocol.Messages => ForMessages(agentFiles),
            ChatProtocol.ChatCompletions => ForCompletions(agentFiles),
            _ => throw new ArgumentOutOfRangeException(nameof(protocol))
        };

        private static string PartText(UIMessagePart part) => part is TextUIPart text ? text.Text : String(Element(part), "text") ?? "";
    }
}

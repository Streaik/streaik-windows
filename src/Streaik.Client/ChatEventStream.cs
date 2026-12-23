using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Streaik.Client;

internal static class ChatEventStream
{
    internal static async IAsyncEnumerable<string> ConfirmApprovalOutcome(IAsyncEnumerable<string> stream,
        [EnumeratorCancellation] CancellationToken token)
    {
        await using var frames = stream.GetAsyncEnumerator(token);
        while (true)
        {
            bool next;
            try { next = await frames.MoveNextAsync(); }
            catch (Exception error) when (!token.IsCancellationRequested && error is ClientFailure or HttpRequestException or IOException or JsonException)
            {
                throw new ClientFailure(ResponsesMcp.UnknownOutcome);
            }
            if (!next) yield break;
            yield return frames.Current;
        }
    }

    internal static async IAsyncEnumerable<string> ReadAsync(HttpResponseMessage response, ChatProtocol protocol,
        ReplyAccumulator? reply, Action<JsonElement>? observe, Action? progress, [EnumeratorCancellation] CancellationToken token,
        bool direct = false, bool lyria = false, bool sciSpace = false, IAsyncEnumerable<JsonElement>? projected = null)
    {
        var terminal = false;
        await foreach (var item in projected ?? FramesAsync(response, token, lyria, sciSpace))
        {
            var type = PortableConversations.String(item, "type");
            if (type == "[DONE]") { terminal |= protocol == ChatProtocol.ChatCompletions; break; }
            if (type is Streaik.Tools.McpContextBlock.StreamType or Streaik.Tools.McpContextBlock.UiPartType)
            {
                if (!direct) reply?.ObserveMcpContext(item);
                continue;
            }
            if (protocol == ChatProtocol.Responses && type == "response.incomplete"
                && PortableConversations.String(PortableConversations.Value(PortableConversations.Value(item, "response"), "incomplete_details"), "reason")
                    == "reasoning_deadline_exceeded")
            {
                observe?.Invoke(item);
                progress?.Invoke();
                throw new ClientFailure("The reasoning deadline was exceeded.");
            }
            if (sciSpace && protocol == ChatProtocol.Responses && type is "response.failed" or "response.incomplete")
            {
                observe?.Invoke(item);
                progress?.Invoke();
                terminal = true;
                if (type == "response.failed")
                    throw new ClientFailure(PortableConversations.String(PortableConversations.Value(PortableConversations.Value(item, "response"), "error"), "message")
                        ?? "The SciSpace run failed.");
                continue;
            }
            if (type is "error" or "abort" or "response.failed" or "response.incomplete"
                || PortableConversations.Value(item, "error").ValueKind == JsonValueKind.Object)
                throw new ClientFailure("The service could not finish the reply. Check the model, credentials, or selected route.");
            observe?.Invoke(item);
            var (delta, finished) = ChatWire.Receive(protocol, item, reply, direct);
            terminal |= finished;
            progress?.Invoke();
            if (!string.IsNullOrEmpty(delta)) yield return delta;
        }
        token.ThrowIfCancellationRequested();
        if (!terminal) throw new ClientFailure("The chat stream ended before the service finished its reply.");
    }

    internal static async IAsyncEnumerable<JsonElement> FramesAsync(HttpResponseMessage response, [EnumeratorCancellation] CancellationToken token,
        bool lyria = false, bool sciSpace = false)
    {
        if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
            throw new ClientFailure("The service did not return a chat stream.");
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(token));
        var frame = new StringBuilder();
        var frameLimit = (lyria ? 100 : sciSpace ? 64 : 16) * 1024 * 1024;
        while (await reader.ReadLineAsync(token) is { } line)
        {
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (frame.Length != 0) frame.Append('\n');
                var data = line.AsSpan(5);
                frame.Append(data.StartsWith(" ") ? data[1..] : data);
                if (frame.Length > frameLimit) throw new ClientFailure("A chat event exceeded the supported size.");
            }
            else if (line.Length == 0 && frame.Length != 0)
            {
                var data = frame.ToString();
                frame.Clear();
                if (data == "[DONE]")
                {
                    yield return JsonSerializer.SerializeToElement(new { type = "[DONE]" });
                    yield break;
                }
                using var json = JsonDocument.Parse(data);
                yield return json.RootElement;
            }
        }
        token.ThrowIfCancellationRequested();
    }
}

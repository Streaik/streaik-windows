using System.Net;
using System.Text;
using System.Text.Json;
using Streaik.Client;
using Streaik.Vercel.Models;

internal static class DirectMetricsChecks
{
    private const string Rates = """{"input":0.000001,"output":0.000005,"cacheRead":0.0000001,"cacheWrite":0.00000125}""";
    private const double Estimated = 60 * .000001 + 20 * .000005 + 25 * .0000001 + 15 * .00000125;
    private const string ResponseText = """{"type":"response.output_text.delta","item_id":"msg","output_index":0,"content_index":0,"delta":"Responses reply"}""";

    internal static Task<Conversation> ResponsesAsync(CancellationToken token) =>
        Stream(ChatProtocol.Responses, "openai/gpt-6-alias", new()
        {
            ["openai/gpt-6-alias"] = Parse("""{"input":0.1,"output":0.9}"""),
            ["openai/gpt-6-snapshot"] = Parse(Rates)
        }, token, frames:
        [
            """{"type":"response.created","response":{"id":"resp","model":"gpt-6-alias","status":"in_progress"}}""",
            """{"type":"response.output_text.delta","item_id":"msg","output_index":0,"content_index":0,"delta":""}""",
            """{"type":"response.reasoning_summary_text.delta","item_id":"thought","output_index":0,"summary_index":0,"delta":"Think"}""",
            ResponseText,
            """{"type":"response.function_call_arguments.delta","item_id":"tool","output_index":1,"delta":"{}"}""",
            """{"type":"response.completed","response":{"id":"resp","model":"gpt-6-snapshot","status":"completed","usage":{"input_tokens":100,"output_tokens":20,"total_tokens":120,"input_tokens_details":{"cached_tokens":25,"cache_write_tokens":15}}}}"""
        ]);

    internal static async Task RunAsync(CancellationToken token)
    {
        var responses = await ResponsesAsync(token);
        CheckMetrics(responses.Messages[^1], new(100, 20, 120, Estimated, 1, 40));
        Check(responses.Messages[^1].Parts.Select(part => part.Type).SequenceEqual(["reasoning", "text"]), "Responses did not reduce to ordered UI parts.");
        CheckPortable(responses);

        const string start = """{"type":"message_start","message":{"id":"msg","model":"claude-unlisted-snapshot","usage":{"input_tokens":60,"cache_read_input_tokens":25,"cache_creation_input_tokens":15,"output_tokens":1}}}""";
        const string text = """{"type":"content_block_delta","index":1,"delta":{"type":"text_delta","text":"Messages reply"}}""";
        const string stop = """{"type":"message_stop"}""";
        const string messagesId = "anthropic/claude-alias";
        Dictionary<string, JsonElement> messagePricing = new() { [messagesId] = Parse(Rates) };
        var messages = await Stream(ChatProtocol.Messages, messagesId, messagePricing, token, frames:
        [
            start,
            """{"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"Think"}}""",
            text,
            """{"type":"content_block_delta","index":2,"delta":{"type":"input_json_delta","partial_json":"{}"}}""",
            """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":20}}""",
            stop
        ]);
        CheckMetrics(messages.Messages[^1], new(100, 20, 120, Estimated, .75, 40));

        const string chatUsage = """{"choices":[],"usage":{"prompt_tokens":100,"completion_tokens":20,"total_tokens":120,"prompt_tokens_details":{"cached_tokens":25,"cache_write_tokens":15}}}""";
        const string reason = """{"choices":[{"index":0,"delta":{"reasoning":"Think"}}]}""";
        const string chatText = """{"choices":[{"index":0,"delta":{"content":"Chat reply"}}]}""";
        const string finish = """{"choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""";
        const string costOnly = """{"choices":[],"usage":{"cost":"0"}}""";
        var router = await Stream(ChatProtocol.ChatCompletions, "openrouter/vendor/model", null, token,
            frames: [reason, chatText, finish, chatUsage, costOnly, "[DONE]"]);
        CheckMetrics(router.Messages[^1], new(100, 20, 120, 0, .5, 80));
        Check(router.Messages[^1].Parts.Select(part => part.Type).SequenceEqual(["reasoning", "text"]), "Chat reasoning was flattened or missed.");

        const string chatPricingId = "openai/gpt-6-pricing";
        var pricedChat = await Stream(ChatProtocol.ChatCompletions, chatPricingId, new() { [chatPricingId] = Parse(Rates) }, token,
            frames: [chatText, finish, chatUsage, costOnly, "[DONE]"]);
        CheckMetrics(pricedChat.Messages[^1], new(100, 20, 120, Estimated, .5, null));
        var unpriced = await Stream(ChatProtocol.ChatCompletions, chatPricingId, null, token, frames: [chatText, finish, chatUsage, costOnly, "[DONE]"]);
        CheckMetrics(unpriced.Messages[^1], new(100, 20, 120, null, .5, null));
        var noUsage = await Stream(ChatProtocol.ChatCompletions, chatPricingId, null, token, frames: [chatText, finish, "[DONE]"]);
        CheckMetrics(noUsage.Messages[^1], new(null, null, null, null, .5, null));
        var unmetered = await Stream(ChatProtocol.ChatCompletions, chatPricingId, null, token, frames: [finish, "[DONE]"]);
        Check(!unmetered.Messages[^1].Metadata!.ContainsKey("providerMetadata"), "A stream without measurable output or cost published empty metrics.");

        var noWrite = await Stream(ChatProtocol.Messages, messagesId, new() { [messagesId] = Parse("""{"input":1,"output":2,"cacheRead":0.5}""") }, token,
            frames: [start, text, """{"type":"message_delta","usage":{"output_tokens":20}}""", stop]);
        CheckMetrics(noWrite.Messages[^1], new(100, 20, 120, null, .75, null));
        foreach (var usage in new[]
        {
            """{"output_tokens":20,"server_tool_use":{"web_search_requests":1}}""",
            """{"output_tokens":20,"service_tier":"priority"}""",
            """{"output_tokens":20,"cache_creation":{"ephemeral_1h_input_tokens":15}}""",
            """{"output_tokens":20,"iterations":[{"type":"advisor_message"}]}"""
        })
        {
            var unsupported = await Stream(ChatProtocol.Messages, messagesId, messagePricing, token,
                frames: [start, text, """{"type":"message_delta","usage":COMPOSITE}""".Replace("COMPOSITE", usage), stop]);
            CheckMetrics(unsupported.Messages[^1], new(100, 20, 120, null, .75, null));
        }

        var invalid = await Stream(ChatProtocol.ChatCompletions, chatPricingId, new() { [chatPricingId] = Parse(Rates) }, token,
            frames: [chatText, finish, chatUsage.Replace("\"prompt_tokens\":100", "\"prompt_tokens\":2"), "[DONE]"]);
        CheckMetrics(invalid.Messages[^1], new(2, 20, 22, null, .5, null));
        var fractional = await Stream(ChatProtocol.ChatCompletions, chatPricingId, new() { [chatPricingId] = Parse(Rates) }, token,
            frames: [chatText, finish, chatUsage.Replace("\"completion_tokens\":20", "\"completion_tokens\":1.5"), "[DONE]"]);
        CheckMetrics(fractional.Messages[^1], new(100, null, null, null, .5, null));

        var failed = await Stream(ChatProtocol.ChatCompletions, chatPricingId, null, token, frames:
            [chatText, finish, chatUsage, """{"type":"error","error":{"message":"example"}}"""], expectFailure: true);
        var truncated = await Stream(ChatProtocol.ChatCompletions, chatPricingId, null, token, frames: [chatText, chatUsage], expectFailure: true);
        var canceled = await Stream(ChatProtocol.ChatCompletions, chatPricingId, null, token, frames: [chatText, finish, chatUsage, "[DONE]"], cancelAt: 3);
        var interrupted = await Stream(ChatProtocol.ChatCompletions, chatPricingId, null, token, frames:
            [chatText, finish.Replace("stop", "interrupted"), chatUsage, "[DONE]"]);
        foreach (var conversation in new[] { failed, truncated, canceled, interrupted })
            Check(!conversation.Messages[^1].Metadata!.ContainsKey("providerMetadata") && ReplyUsage.From(conversation.Messages[^1]).Cost is null,
                "An interrupted Direct reply published final metrics.");
    }

    private static async Task<Conversation> Stream(ChatProtocol protocol, string id, Dictionary<string, JsonElement>? prices,
        CancellationToken token, string[] frames, bool expectFailure = false, int? cancelAt = null)
    {
        var provider = id[..id.IndexOf('/')];
        var profile = new ProviderProfile(provider, provider, null, null, null, null, null)
        {
            ApiBaseUrl = "https://provider.example",
            Endpoints = new Dictionary<string, IReadOnlyList<string>> { ["language"] = ["/" + protocol.Path()] },
            TokenPricing = prices
        };
        var clock = new Clock();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var client = new DirectChatClient(_ => "test-key", [profile], new Handler(async (request, ct) =>
        {
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            if (protocol == ChatProtocol.ChatCompletions)
                Check(document.RootElement.GetProperty("stream_options").GetProperty("include_usage").GetBoolean(), "Chat did not request a usage tail.");
            clock.Milliseconds += 500; // Include simulated POST latency, not just time reading the stream.
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(string.Concat(frames.Select(data => $"data: {data}\n\n")), Encoding.UTF8, "text/event-stream")
            };
        }), clock);
        var model = new CatalogItem(id, id, null, [provider], "language");
        var conversation = new Conversation { Messages = [PortableConversations.TextMessage(Role.user, "Hello", timestamp: DateTimeOffset.UnixEpoch)] };
        conversation.SetChatSelection(new(ChatTarget.Direct, protocol), null, id);
        var accumulator = new ReplyAccumulator(model, ChatTarget.Direct, DateTimeOffset.UnixEpoch);
        var seen = 0;
        var completed = false;
        try
        {
            await foreach (var _ in client.StreamChatAsync(protocol, model, conversation, cancellation.Token,
                reply: accumulator, onProgress: () =>
                {
                    clock.Milliseconds += 250;
                    if (++seen == cancelAt) cancellation.Cancel();
                })) { }
            completed = true;
        }
        catch (ClientFailure) when (expectFailure) { }
        catch (OperationCanceledException) when (cancelAt is not null && cancellation.IsCancellationRequested && !token.IsCancellationRequested) { }
        Check(completed == (!expectFailure && cancelAt is null), "The stream did not finish or fail as expected.");
        conversation.Messages.Add(accumulator.Snapshot(completed));
        return conversation;
    }

    private static void CheckPortable(Conversation conversation)
    {
        var serialized = PortableConversations.Write(conversation);
        var reopened = PortableConversations.Parse(serialized);
        Check(JsonElement.DeepEquals(Parse(serialized), Parse(PortableConversations.Write(reopened))), "Direct UI parts or metadata were lost on conversation transfer.");
        CheckMetrics(reopened.Messages[^1], new(100, 20, 120, Estimated, 1, 40));
        reopened.SetChatSelection(new(ChatTarget.Gateway, ChatProtocol.ApiChat), null, "echo/model");
        foreach (var protocol in new[] { ChatProtocol.ApiChat, ChatProtocol.Responses, ChatProtocol.Messages, ChatProtocol.ChatCompletions })
        {
            var request = ChatWire.Request(protocol, "echo/model", reopened, null, null, ChatToolChoice.Automatic);
            var wire = JsonSerializer.SerializeToElement(request, request.GetType(), PortableConversations.Json);
            var turns = wire.GetProperty(protocol == ChatProtocol.Responses ? "input" : "messages");
            var assistant = turns.EnumerateArray().Single(turn => turn.GetProperty("role").GetString() == "assistant");
            Check(assistant.GetRawText().Contains("Responses reply", StringComparison.Ordinal) && !assistant.TryGetProperty("metadata", out _),
                $"{protocol} lost Direct reply history or sent reply-only metadata.");
        }
    }

    private static void CheckMetrics(UIMessage message, ReplyUsage expected)
    {
        var usage = ReplyUsage.From(message);
        Check(usage with { Cost = expected.Cost } == expected && Close(usage.Cost, expected.Cost), $"Unexpected reply metrics: {usage}; expected {expected}.");
        var metadata = JsonSerializer.SerializeToElement(message.Metadata);
        var gateway = metadata.GetProperty("providerMetadata").GetProperty("gateway");
        Check(gateway.GetProperty("source").GetString() == "direct" && !metadata.TryGetProperty("cost", out _)
            && gateway.EnumerateObject().All(field => field.Name is "cost" or "ttft" or "tps" or "source")
            && gateway.TryGetProperty("cost", out _) == expected.Cost.HasValue && gateway.TryGetProperty("tps", out _) == expected.TokensPerSecond.HasValue,
            "Metrics did not use the web-compatible gateway metadata shape.");
    }

    private static bool Close(double? left, double? right) => left == right || Math.Abs((left - right) ?? 1) < 1e-14;
    private static JsonElement Parse(string json) { using var document = JsonDocument.Parse(json); return document.RootElement.Clone(); }
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private sealed class Clock : TimeProvider
    {
        internal long Milliseconds;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Milliseconds;
    }
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
}

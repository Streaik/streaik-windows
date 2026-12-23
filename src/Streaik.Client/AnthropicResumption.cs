using System.Globalization;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Streaik.Client;

/// <summary>One client generation, potentially served by several independent Messages requests.</summary>
internal static class AnthropicResumption
{
    private sealed class Block(JsonObject value, List<JsonElement>? frames)
    {
        internal JsonObject Value { get; } = value;
        internal List<JsonElement>? Frames { get; } = frames;
        internal StringBuilder Arguments { get; } = new();
        internal bool Complete { get; set; }
    }

    internal static bool Enabled(JsonObject options) => Text(Object(options["resumption"]), "type") == "enabled";

    internal static Func<JsonObject, CancellationToken, Task<HttpResponseMessage>> Sender(HttpRequestMessage original,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
    {
        // Snapshot the request headers before Gateway authentication adds per-request credentials.
        var uri = original.RequestUri;
        var headers = original.Headers.Select(header => (header.Key, Values: header.Value.ToArray())).ToArray();
        return async (body, token) =>
        {
            using var continuation = new HttpRequestMessage(HttpMethod.Post, uri) { Content = JsonContent.Create(body) };
            foreach (var header in headers) continuation.Headers.TryAddWithoutValidation(header.Key, header.Values);
            return await send(continuation, token);
        };
    }

    internal static async IAsyncEnumerable<JsonElement> RunAsync(HttpResponseMessage initial, ChatProtocol protocol,
        object payload, int limit, Func<JsonObject, CancellationToken, Task<HttpResponseMessage>> send,
        ReplyAccumulator? reply, [EnumeratorCancellation] CancellationToken token)
    {
        var compatibility = protocol == ChatProtocol.ApiChat;
        var original = JsonSerializer.SerializeToNode(payload, payload.GetType(), PortableConversations.Json)!.AsObject();
        var total = new JsonObject();
        var committed = new List<JsonObject>();
        var localCalls = new Dictionary<string, List<JsonElement>>(StringComparer.Ordinal);
        var open = new HashSet<int>();
        var uiOpen = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        string? container = null;
        long estimatesBefore = 0;
        double? cost = null;
        JsonObject? continuation = null;
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            using var nextResponse = continuation is null ? null : await send(continuation, token);
            var response = nextResponse ?? initial;
            var blocks = new SortedDictionary<int, Block>();
            var usage = new JsonObject();
            var offset = committed.Count;
            var previouslyOpen = open.ToHashSet();
            var previouslyUiOpen = uiOpen.Keys.ToHashSet(StringComparer.Ordinal);
            var replayed = new HashSet<string>(StringComparer.Ordinal);
            var incomplete = new HashSet<string>(StringComparer.Ordinal);
            JsonObject? end = null, finishStep = null, round = null, lastDelta = null;
            var stop = new JsonObject();
            long estimates = 0;
            await foreach (var raw in ChatEventStream.FramesAsync(response, token))
            {
                token.ThrowIfCancellationRequested();
                var kind = PortableConversations.String(raw, "type") ?? "";
                if (kind is "error" or "abort") { yield return raw; yield break; }
                if (kind == "[DONE]") break;
                var frame = JsonNode.Parse(raw.GetRawText())!.AsObject();
                if (compatibility)
                {
                    var metadata = Object(frame["messageMetadata"]);
                    var scoped = Object(metadata?["providerMetadata"]);
                    var anthropic = Object(scoped?["anthropic"]);
                    if (Object(anthropic?["resumptionEvent"]) is { } control)
                    {
                        if (Text(control, "id") is { } id)
                        {
                            if (Flag(control["replayed"])) replayed.Add(id);
                            if (Flag(control["incomplete"])) incomplete.Add(id);
                        }
                        else round = control;
                        continue;
                    }
                    if (Number(anthropic?["estimatedThinkingTokens"]) is { } count)
                    {
                        estimates = count;
                        anthropic!["estimatedThinkingTokens"] = estimatesBefore + count;
                        reply?.SetMetadata("estimatedThinkingTokens", estimatesBefore + count);
                        yield return Element(frame);
                        continue;
                    }
                    if (attempt > 0 && kind is "start" or "start-step") continue;
                    if (kind == "finish") { end = frame; continue; }
                    if (kind == "finish-step") { finishStep = frame; continue; }
                    if (kind.StartsWith("tool-input-", StringComparison.Ordinal) && !Flag(frame["providerExecuted"]) && Text(frame, "toolCallId") is { } callId)
                    {
                        if (!localCalls.TryGetValue(callId, out var events)) localCalls.Add(callId, events = []);
                        events.Add(raw.Clone());
                        continue;
                    }
                    if (kind is "text-start" or "text-delta" or "text-end" or "reasoning-start" or "reasoning-delta" or "reasoning-end"
                        && Text(frame, "id") is { } key && int.TryParse(key.AsSpan(key.LastIndexOf('/') + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var index))
                    {
                        var id = $"anthropic/{offset + index}";
                        if (kind.EndsWith("-start", StringComparison.Ordinal))
                        {
                            if (uiOpen.ContainsKey(id)) continue;
                            uiOpen[id] = new() { ["type"] = kind.Replace("-start", "-end", StringComparison.Ordinal), ["id"] = id };
                        }
                        else if (kind.EndsWith("-delta", StringComparison.Ordinal))
                        {
                            if (replayed.Remove(key) && previouslyUiOpen.Contains(id)) continue;
                        }
                        else
                        {
                            if (incomplete.Contains(key)) continue;
                            uiOpen.Remove(id);
                        }
                        frame["id"] = id;
                        yield return Element(frame);
                        continue;
                    }
                    yield return raw;
                    continue;
                }

                if (kind == "message_start")
                {
                    var message = Object(frame["message"]);
                    container = Text(Object(message?["container"]), "id") ?? container;
                    Merge(usage, Object(message?["usage"]));
                    if (attempt == 0) yield return raw;
                    continue;
                }
                if (kind == "message_delta")
                {
                    Merge(stop, Object(frame["delta"]));
                    container = Text(Object(stop["container"]), "id") ?? container;
                    Merge(usage, Object(frame["usage"]));
                    lastDelta = frame;
                    continue;
                }
                if (kind == "message_stop") { end = frame; break; }
                if (Number(frame["index"]) is not { } position || position < 0 || position > int.MaxValue)
                { yield return raw; continue; }
                var part = checked(offset + (int)position);
                frame["index"] = part;
                if (kind == "content_block_start" && Object(frame["content_block"]) is { } content)
                {
                    var isLocal = Text(content, "type") == "tool_use";
                    blocks.Add(part, new((JsonObject)content.DeepClone(), isLocal ? [Element(frame)] : null));
                    if (!isLocal && open.Add(part)) yield return Element(frame);
                    continue;
                }
                if (!blocks.TryGetValue(part, out var block)) { yield return Element(frame); continue; }
                if (kind == "content_block_delta" && Object(frame["delta"]) is { } change)
                {
                    AddDelta(block, change);
                    if (block.Frames is { } events) events.Add(Element(frame));
                    else if (!Flag(frame["replayed"]) || !previouslyOpen.Contains(part)) yield return Element(frame);
                }
                else if (kind == "content_block_stop")
                {
                    if (Flag(frame["incomplete"])) continue;
                    if (block.Arguments.Length != 0) block.Value["input"] = JsonNode.Parse(block.Arguments.ToString());
                    block.Complete = true;
                    if (block.Frames is { } events && Text(block.Value, "id") is { } id)
                    {
                        events.Add(Element(frame));
                        localCalls[id] = events;
                    }
                    else
                    {
                        open.Remove(part);
                        if (Text(block.Value, "type") is "thinking" or "redacted_thinking") reply?.CompleteAnthropicReasoning(part, block.Value);
                        yield return Element(frame);
                    }
                }
                else yield return Element(frame);
            }
            if (end is null) throw new ClientFailure("The chat stream ended before the service finished its reply.");
            token.ThrowIfCancellationRequested();
            if (compatibility)
            {
                if (round?["content"] is JsonArray content) committed.AddRange(content.OfType<JsonObject>());
                Merge(usage, Object(round?["usage"]));
                container = Text(Object(round?["container"]), "id") ?? container;
                estimatesBefore += estimates;
                var gateway = Object(Object(Object(end["messageMetadata"])?["providerMetadata"])?["gateway"]);
                if (gateway?["cost"] is JsonValue value && value.TryGetValue<double>(out var amount) && double.IsFinite(amount)) cost = (cost ?? 0) + amount;
            }
            else committed.AddRange(blocks.Values.Where(block => block.Complete).Select(block => block.Value));
            Merge(total, usage, add: true);
            var final = compatibility ? round : stop;
            var reason = Text(final, "stop_reason");
            var resume = ResumeToken(final);
            if (resume is null || attempt >= limit)
            {
                if (reason is not null) reply?.SetMetadata("anthropicStopReason", reason);
                foreach (var close in uiOpen.Values) yield return Element(close);
                if (reason == "tool_use" || compatibility && round is null)
                    foreach (var (id, events) in localCalls)
                    {
                        if (!compatibility) foreach (var frame in events) yield return frame;
                        else if ((round is null || committed.Any(block => Text(block, "id") == id && Text(block, "type") == "tool_use"))
                            && events.LastOrDefault(frame => PortableConversations.String(frame, "type") == "tool-input-available") is { ValueKind: JsonValueKind.Object } ready)
                            yield return ready;
                    }
                if (compatibility)
                {
                    if (finishStep is not null) yield return Element(finishStep);
                    if (round is not null)
                    {
                        if (end["messageMetadata"] is not JsonObject metadata) end["messageMetadata"] = metadata = new();
                        var input = TotalInput(total);
                        var output = Number(total["output_tokens"]) ?? 0;
                        metadata["usage"] = new JsonObject { ["promptTokens"] = input, ["completionTokens"] = output, ["totalTokens"] = input + output };
                        if (cost is { } sum && Object(Object(metadata["providerMetadata"])?["gateway"]) is { } gateway) gateway["cost"] = sum;
                    }
                }
                else
                {
                    lastDelta ??= new() { ["type"] = "message_delta" };
                    lastDelta["usage"] = total;
                    lastDelta["delta"] = stop;
                    reply?.RecordAnthropicUsage(TotalInput(total), Number(total["output_tokens"]) ?? 0);
                    yield return Element(lastDelta);
                }
                yield return Element(end);
                yield break;
            }
            continuation = Continue(original, committed, resume, container, compatibility);
        }
    }

    private static JsonObject Continue(JsonObject original, List<JsonObject> committed, string token, string? container, bool compatibility)
    {
        var next = (JsonObject)original.DeepClone();
        var options = compatibility ? next["providerMetadata"]!["anthropic"]!.AsObject() : next;
        options["resumption"]!["token"] = token;
        if (container is not null)
        {
            if (Object(options["container"]) is { } prior) prior["id"] = container;
            else options["container"] = container;
        }
        if (committed.Count == 0) return next;
        var content = new JsonArray(committed.Select(block => block.DeepClone()).ToArray());
        var assistant = new JsonObject { ["role"] = "assistant" };
        if (!compatibility) assistant["content"] = content;
        else
        {
            assistant["id"] = "anthropic-resumption";
            assistant["parts"] = new JsonArray(new JsonObject { ["type"] = "reasoning", ["text"] = "",
                ["providerMetadata"] = new JsonObject { ["anthropic"] = new JsonObject { ["resumptionContent"] = content } } });
        }
        next["messages"]!.AsArray().Add(assistant);
        return next;
    }

    private static string? ResumeToken(JsonObject? stop)
    {
        var details = Object(stop?["stop_details"]);
        var state = Object(details?["resumption"]);
        return (Text(stop, "stop_reason") ?? Text(details, "type")) is "max_tokens" or "pause_turn" or "server_timeout"
            && (Text(details, "type") ?? Text(stop, "stop_reason")) is "max_tokens" or "pause_turn" or "server_timeout"
            && Text(state, "type") == "available" && Text(state, "token") is { Length: > 0 } token ? token : null;
    }

    private static void AddDelta(Block block, JsonObject delta)
    {
        var key = Text(delta, "type") switch { "text_delta" => "text", "signature_delta" => "signature",
            "thinking_delta" when Text(block.Value, "type") == "thinking" => "thinking", _ => null };
        if (key is not null && Text(delta, key) is { } text) block.Value[key] = (Text(block.Value, key) ?? "") + text;
        if (Text(delta, "type") == "input_json_delta") block.Arguments.Append(Text(delta, "partial_json"));
        if (Text(delta, "type") == "citations_delta" && delta["citation"] is { } citation)
        {
            if (block.Value["citations"] is not JsonArray citations) block.Value["citations"] = citations = new();
            citations.Add(citation.DeepClone());
        }
    }

    private static void Merge(JsonObject target, JsonObject? snapshot, bool add = false)
    {
        if (snapshot is null) return;
        foreach (var (key, value) in snapshot)
            if (Number(value) is { } number) target[key] = (add ? Number(target[key]) ?? 0 : 0) + number;
            else if (value is JsonObject nested)
            {
                if (target[key] is not JsonObject child) target[key] = child = new();
                Merge(child, nested, add);
            }
            else if (value is not null || !add) target[key] = value?.DeepClone();
    }

    private static long TotalInput(JsonObject usage) => (Number(usage["input_tokens"]) ?? 0) + (Number(usage["cache_read_input_tokens"]) ?? 0)
        + (Number(usage["cache_creation_input_tokens"]) ?? 0);
    private static JsonObject? Object(JsonNode? value) => value as JsonObject;
    private static string? Text(JsonObject? value, string key) => value?[key] is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : null;
    private static long? Number(JsonNode? value) => value is JsonValue scalar && scalar.TryGetValue<long>(out var number) ? number : null;
    private static bool Flag(JsonNode? value) => value is JsonValue scalar && scalar.TryGetValue<bool>(out var flag) && flag;
    private static JsonElement Element(JsonObject value) => JsonSerializer.SerializeToElement(value);
}

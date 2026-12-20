using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Vercel.Models;

namespace Streaik.Client;

internal sealed class ClientAsyncToolRun(ChatProtocol protocol, string model, ChatMcpTurn settings, Conversation conversation, CancellationToken token) : IAsyncDisposable
{
    internal const string HistoryKey = "streaikNativeAsyncReplay";
    private const string CaptureKey = "streaikNativeAsyncTurn";
    private const string Handle = "task_handle";
    private const int WaitLimit = 600;
    private readonly CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
    private readonly Dictionary<string, Job> jobs = new(StringComparer.Ordinal);
    private sealed record Job(string Id, string Name, int Round, Task<(JsonElement? Output, string? Error)> Result) { public bool Delivered { get; set; } }
    private readonly List<object> results = [];
    private readonly Dictionary<string, int> runningResults = new(StringComparer.Ordinal);
    private bool Anthropic => Dialect(protocol, model) == "messages";
    internal string WaitName => Anthropic ? "wait" : "wait_for_tasks";
    internal bool Pending => jobs.Values.Any(job => !job.Delivered);
    internal IReadOnlySet<string> PendingIds() => jobs.Values.Where(job => !job.Delivered).Select(job => job.Id).ToHashSet(StringComparer.Ordinal);
    internal IEnumerable<(string Id, string Name)> DeliveredCalls() => jobs.Values.Where(job => job.Delivered).Select(job => (job.Id, job.Name));

    internal async Task DrainAsync(ReplyAccumulator reply)
    {
        while (Pending) await CollectAsync(null, true, EarlierIds(), reply);
    }

    private static string? Dialect(ChatProtocol protocol, string model) =>
        protocol is ChatProtocol.Messages or ChatProtocol.ApiChat && model.StartsWith("anthropic/", StringComparison.Ordinal) ? "messages"
            : protocol is ChatProtocol.Responses or ChatProtocol.ApiChat && model.StartsWith("openai/", StringComparison.Ordinal) ? "responses" : null;
    internal static bool Eligible(ChatMcpTurn? settings, ChatProtocol protocol, string model) => settings?.ClientWaitEnabled == true
        && Dialect(protocol, model) is not null;
    internal static string WaitNameFor(ChatProtocol protocol, string model) => Dialect(protocol, model) == "messages" ? "wait" : "wait_for_tasks";

    internal LocalTool WaitTool() => new(WaitName, "Wait for selected pending tasks. Results are delivered on their original calls.",
        JsonSerializer.SerializeToElement(new { type = "object", properties = new { task_handles = new { type = "array", items = new { type = "string" } } },
            required = new[] { "task_handles" }, additionalProperties = false }),
        (_, _, _) => throw new InvalidOperationException("The async job owner must answer the wait tool."));

    internal static object Configure(object payload, ChatProtocol protocol, string model, ChatMcpTurn? settings)
    {
        if (!Eligible(settings, protocol, model)) return payload;
        var body = JsonSerializer.SerializeToNode(payload, payload.GetType(), PortableConversations.Json)!.AsObject();
        if (body["tools"] is not JsonArray tools) return payload;
        var dialect = Dialect(protocol, model);
        if (protocol == ChatProtocol.ApiChat)
        {
            if (dialect == "responses")
            {
                foreach (var tool in tools.OfType<JsonObject>())
                    if (tool["name"]?.ToString() is { } name && name != "wait_for_tasks" && settings!.AsyncEnabled(name)) tool["async"] = true;
            }
            else
            {
                var wait = tools.OfType<JsonObject>().Single(tool => tool["name"]?.ToString() == "wait");
                tools.Remove(wait);
                var metadata = (JsonObject)(body["providerMetadata"] ??= new JsonObject());
                var anthropic = (JsonObject)(metadata["anthropic"] ??= new JsonObject());
                var nativeTools = (JsonArray)(anthropic["tools"] ??= new JsonArray());
                if (nativeTools.OfType<JsonObject>().Any(tool => tool["name"]?.ToString() == "wait"))
                    throw new ClientFailure("The Wait name conflicts with a configured tool.");
                nativeTools.Add(new JsonObject { ["type"] = "wait_20261101", ["name"] = "wait", ["max_wait_seconds"] = WaitLimit });
            }
            return body;
        }
        if (protocol == ChatProtocol.Responses)
        {
            body["store"] = false;
            var include = (JsonArray)(body["include"] ??= new JsonArray());
            if (!include.Any(value => value?.ToString() == "reasoning.encrypted_content")) include.Add("reasoning.encrypted_content");
        }
        foreach (var tool in tools.OfType<JsonObject>())
        {
            var name = tool["name"]?.ToString();
            if (protocol == ChatProtocol.Messages && name == "wait")
            {
                tool.Remove("description");
                tool.Remove("input_schema");
                tool["type"] = "wait_20261101";
                tool["max_wait_seconds"] = WaitLimit;
            }
            else if (protocol == ChatProtocol.Responses && name is not null && settings!.AsyncEnabled(name)
                && tool["type"]?.ToString() == "function" && tool["allowed_callers"] is not JsonArray)
            {
                if (tool["parameters"] is not JsonObject schema || schema["type"]?.ToString() != "object"
                    || schema["properties"] is not (null or JsonObject) || schema["required"] is not (null or JsonArray))
                    throw new ClientFailure("An async function requires an object argument schema.");
                var properties = (JsonObject)(schema["properties"] ??= new JsonObject());
                var required = (JsonArray)(schema["required"] ??= new JsonArray());
                if (properties.ContainsKey(Handle) || required.Any(value => value?.ToString() == Handle))
                    throw new ClientFailure("The task_handle argument is reserved for async tools.");
                properties[Handle] = new JsonObject { ["type"] = "string", ["description"] = "Choose a fresh, never reused conversation task handle." };
                required.Add(Handle);
                tool["async"] = true;
            }
        }
        return body;
    }

    internal JsonElement Capture(NativeToolCalls? native, ReplyAccumulator reply)
    {
        if (native is not null) return Anthropic ? native.MessageOutput : native.ResponseOutput;
        return Get(reply.GetMetadata(CaptureKey), "items");
    }

    internal void ValidateBatch(JsonElement items, ToolInvocationPart[] calls)
    {
        if (items.ValueKind != JsonValueKind.Array || Anthropic && items.GetArrayLength() == 0)
            throw new ClientFailure("The provider did not return a replayable async tool turn.");
        if (items.EnumerateArray().Any(item => Text(item, "type") is "custom_tool_call" or "apply_patch_call" or "mcp_approval_request"
            or "server_tool_use" or "mcp_tool_use"))
            throw new ClientFailure("This response cannot mix provider tools with pending client async work.");
        var actual = items.EnumerateArray().Where(item => Text(item, "type") == (Anthropic ? "tool_use" : "function_call")).ToArray();
        if (actual.Length != calls.Length || calls.Count(call => LocalToolWire.Name(call) == WaitName) > 1
            || calls.Any(call => !actual.Any(item => Text(item, Anthropic ? "id" : "call_id") == call.ToolCallId
                && Text(item, "name") == LocalToolWire.Name(call)
                && (Get(item, "caller").ValueKind is JsonValueKind.Undefined or JsonValueKind.Null || Text(Get(item, "caller"), "type") == "direct"))))
            throw new ClientFailure("Inconsistent async tool call batch.");
    }

    internal bool WantsAsync(ToolInvocationPart call, JsonElement nativeItems)
    {
        if (nativeItems.ValueKind != JsonValueKind.Array || !settings.AsyncEnabled(LocalToolWire.Name(call))) return false;
        if (Anthropic) return nativeItems.EnumerateArray().Any(block => Text(block, "id") == call.ToolCallId
            && (Get(block, "caller").ValueKind is JsonValueKind.Undefined or JsonValueKind.Null || Text(Get(block, "caller"), "type") == "direct"));
        return nativeItems.EnumerateArray().Any(item =>
            Text(item, "call_id") == call.ToolCallId && Get(item, "async").ValueKind == JsonValueKind.True
            && (Get(item, "caller").ValueKind is JsonValueKind.Undefined or JsonValueKind.Null || Text(Get(item, "caller"), "type") == "direct"));
    }

    internal JsonElement ExecutionInput(ToolInvocationPart call, out string? handle)
    {
        var input = (JsonElement)call.Input!;
        handle = Anthropic ? call.ToolCallId : Text(input, Handle);
        if (Anthropic || handle is null) return input;
        var fields = JsonNode.Parse(input.GetRawText())!.AsObject();
        fields.Remove(Handle);
        return JsonSerializer.SerializeToElement(fields);
    }

    internal void Launch(ToolInvocationPart call, string? handle, Func<CancellationToken, ValueTask<(JsonElement? Output, string? Error)>> run, ReplyAccumulator reply)
    {
        if (handle is not { Length: > 0 and <= 128 } key || key.Any(char.IsWhiteSpace) || jobs.Count >= 32 || jobs.ContainsKey(key))
            throw new ClientFailure("The provider returned an invalid or duplicate async task handle.");
        jobs.Add(key, new(call.ToolCallId, LocalToolWire.Name(call), conversation.Messages.Count, Run()));
        if (Anthropic) Result(call.ToolCallId, $"Tool call {call.ToolCallId} is still running.", "running");
        reply.SetLocalToolResult(call.ToolCallId, JsonSerializer.SerializeToElement("Running…"), null, protocol);

        async Task<(JsonElement?, string?)> Run()
        {
            try { return await run(lifetime.Token); }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { throw; }
            catch { return (null, "The tool could not complete."); }
        }
    }

    internal void Final(ToolInvocationPart call, JsonElement? output, string? error)
        => Result(call.ToolCallId, error ?? MemoryTools.Result(LocalToolWire.Name(call), output, Anthropic)
            ?? JsonSerializer.Serialize(ModelOutput(output), ChatWire.Json), error is null ? null : "failed",
            memoryError: error is not null && MemoryTools.IsMemory(LocalToolWire.Name(call)));

    private static JsonElement? ModelOutput(JsonElement? output) => output is { } value ? LocalToolWire.WithoutResultMetadata(value) : null;

    internal async Task CollectAsync(ToolInvocationPart? wait, bool onlyWait, IReadOnlySet<string> earlierIds, ReplyAccumulator reply)
    {
        var input = wait?.Input is JsonElement args ? args : default;
        var handles = !Anthropic && wait is not null && Get(input, "task_handles") is { ValueKind: JsonValueKind.Array } array
            ? array.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() : null).ToArray() : null;
        if (!Anthropic && wait is not null && (handles is not { Length: > 0 and <= 32 }
            || handles.Any(handle => handle is not { Length: > 0 and <= 128 }) || handles.Distinct(StringComparer.Ordinal).Count() != handles.Length))
            throw new ClientFailure("The provider returned invalid Wait arguments.");
        var eligible = jobs.Where(pair => !pair.Value.Delivered && (!Anthropic || earlierIds.Contains(pair.Value.Id))
            && (handles is null || handles.Contains(pair.Key, StringComparer.Ordinal))).ToArray();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        if (onlyWait && eligible.Length > 0)
        {
            var seconds = Anthropic && Get(input, "timeout_seconds") is { ValueKind: JsonValueKind.Number } limit && limit.TryGetInt32(out var timeout)
                ? Math.Clamp(timeout, 0, WaitLimit) : WaitLimit;
            var tasks = eligible.Select(pair => pair.Value.Result).ToArray();
            Task pending = Anthropic ? Task.WhenAny(tasks) : Task.WhenAll(tasks);
            try { await pending.WaitAsync(TimeSpan.FromSeconds(seconds), lifetime.Token); }
            catch (TimeoutException) when (wait is not null) { }
        }
        var late = new List<(string Handle, Job Job)>();
        foreach (var (key, job) in eligible.Where(pair => pair.Value.Result.IsCompleted)) late.Add((key, job));
        var status = Anthropic ? late.Count > 0 ? "A result arrived." : Pending ? $"No news. The wait ended after {(int)clock.Elapsed.TotalSeconds} seconds." : "No call is running."
            : JsonSerializer.Serialize(new { status = handles?.All(key => key is not null && jobs.TryGetValue(key, out var job) && (job.Delivered || job.Result.IsCompleted)) == true
                ? "completed" : "pending_or_unknown", completed_task_handles = late.Select(pair => pair.Handle).ToArray() });
        if (Anthropic && wait is not null) Result(wait.ToolCallId, status);
        foreach (var (key, job) in late)
        {
            var (output, error) = await job.Result;
            var wire = ModelOutput(output);
            Result(job.Id, Anthropic ? error ?? JsonSerializer.Serialize(wire, ChatWire.Json)
                : JsonSerializer.Serialize(new { task_handle = key, output = wire, error }), error is null ? null : "failed");
            if (error is null && output is { } display && !display.Equals(wire.GetValueOrDefault())) SaveResultMetadata(job, display, reply);
            job.Delivered = true;
        }
        if (wait is null) return;
        if (!Anthropic) Result(wait.ToolCallId, status);
        reply.SetLocalToolResult(wait.ToolCallId, JsonSerializer.SerializeToElement(status), null, protocol);
    }

    private void SaveResultMetadata(Job job, JsonElement output, ReplyAccumulator reply)
    {
        // A late MCP result belongs on the original card, not on the Wait tool or in the native replay payload.
        if (job.Round == conversation.Messages.Count) reply.SetLocalToolResult(job.Id, output, null, protocol);
        else if (job.Round < conversation.Messages.Count)
        {
            var round = conversation.Messages[job.Round];
            var parts = round.Parts.ToList();
            var index = parts.FindIndex(part => LocalToolWire.IsInvocation(part) &&
                Text(PortableConversations.Element(part), "toolCallId") == job.Id);
            if (index < 0) return;
            var fields = ToolOutputView.Fields(PortableConversations.Element(parts[index]), "output");
            fields["output"] = output;
            parts[index] = PortableConversations.Part(JsonSerializer.SerializeToElement(fields));
            round.Parts = parts;
        }
    }

    internal HashSet<string> EarlierIds() => jobs.Values.Select(job => job.Id).ToHashSet(StringComparer.Ordinal);

    internal void Save(JsonElement nativeItems, ReplyAccumulator reply)
    {
        if (nativeItems.ValueKind != JsonValueKind.Array) throw new ClientFailure("The provider did not return a replayable async tool turn.");
        List<object> items = [];
        if (Anthropic)
        {
            if (nativeItems.GetArrayLength() > 0) items.Add(new { role = "assistant", content = nativeItems });
            if (results.Count > 0) items.Add(new { role = "user", content = results.ToArray() });
        }
        else
        {
            items.AddRange(nativeItems.EnumerateArray().Where(item => Text(item, "type") != "reasoning" || Text(item, "encrypted_content") is { Length: > 0 })
                .Select(item => (object)item));
            items.AddRange(results);
        }
        if (items.Count > 0) reply.SetMetadata(HistoryKey, JsonSerializer.SerializeToElement(new { model, dialect = Dialect(protocol, model), items }));
        results.Clear();
        runningResults.Clear();
    }

    private void Result(string id, object output, string? status = null, bool memoryError = false)
    {
        if (!Anthropic) results.Add(new { type = "function_call_output", call_id = id, output });
        else
        {
            object result = memoryError ? new { type = "tool_result", tool_use_id = id, content = output, is_error = true }
                : status is null ? new { type = "tool_result", tool_use_id = id, content = output }
                : new { type = "tool_result", tool_use_id = id, content = output, status };
            if (status == "running") runningResults.Add(id, results.Count);
            else if (runningResults.Remove(id, out var index))
            {
                results[index] = result;
                return;
            }
            results.Add(result);
        }
    }

    internal static JsonElement[]? Replay(UIMessage message, ChatProtocol protocol, string model) =>
        Dialect(protocol, model) is { } dialect && message.Metadata?.GetValueOrDefault(HistoryKey) is JsonElement history
        && Text(history, "dialect") == dialect && Text(history, "model") == model
        && Get(history, "items") is { ValueKind: JsonValueKind.Array } items ? items.EnumerateArray().ToArray() : null;

    private static JsonElement Get(JsonElement item, string field) => PortableConversations.Value(item, field);
    private static string? Text(JsonElement item, string field) => PortableConversations.String(item, field);

    public async ValueTask DisposeAsync()
    {
        try { await lifetime.CancelAsync(); try { await Task.WhenAll(jobs.Values.Select(job => job.Result)); } catch { } }
        finally { lifetime.Dispose(); }
    }
}

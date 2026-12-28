using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Vercel.Models;
using static Streaik.Client.PortableConversations;

namespace Streaik.Client;

/// <summary>Native Responses approvals are one-shot decisions, not function outputs.</summary>
internal sealed class ResponsesMcp(bool gateway)
{
    private const string ApprovalsKey = "streaik_mcp_approvals";
    private const string HistoryKey = "streaik_mcp_history";
    private const string MetadataKey = "responsesMcp";
    private const string HostedPrefix = "mcp_streaik_";
    internal static bool IsHostedExecution(JsonElement item) => String(item, "type") == "mcp_call"
        && String(item, "id")?.StartsWith(HostedPrefix, StringComparison.Ordinal) == true;
    internal const string UnknownOutcome = "The service could not confirm the outcome of the approved MCP call. The decision was not retried.";
    private readonly Dictionary<string, JsonElement> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonElement> _completed = new(StringComparer.Ordinal);
    private JsonElement _proofs, _receipts;

    internal sealed record Pending(string Id, JsonElement Item, string? Proof, ChatToolApproval Review)
    {
        internal void Display(ReplyAccumulator reply)
        {
            reply.Apply(JsonSerializer.SerializeToElement(new { type = "tool-input-available", toolCallId = Id,
                toolName = $"mcp.{Review.Server}.{Review.Name}", title = Review.Name, input = Review.Input, providerExecuted = true, dynamic = true }));
            reply.Apply(JsonSerializer.SerializeToElement(new { type = "tool-approval-request", toolCallId = Id, approvalId = Id }));
        }
    }
    internal sealed record Decision(Pending Request, bool Approved);

    internal void Observe(JsonElement frame)
    {
        switch (String(frame, "type"))
        {
            case "response.output_item.done": Read(Value(frame, "item")); break;
            case "response.completed":
                var response = Value(frame, "response");
                if (Value(response, "output") is { ValueKind: JsonValueKind.Array } items)
                    foreach (var item in items.EnumerateArray()) Read(item);
                var metadata = Value(response, "metadata");
                if (gateway)
                {
                    _proofs = CloneObject(metadata, ApprovalsKey);
                    _receipts = CloneObject(metadata, HistoryKey);
                }
                break;
        }
    }

    private void Read(JsonElement item)
    {
        var type = String(item, "type");
        if (type == "mcp_approval_request")
        {
            if (String(item, "id") is not { Length: > 0 and <= 256 } id || string.IsNullOrWhiteSpace(id))
                throw new ClientFailure("The service returned an invalid MCP approval request.");
            var original = Keep(item, "type", "id", "name", "server_label", "arguments");
            if (_pending.TryGetValue(id, out var existing) && !JsonElement.DeepEquals(existing, original))
                throw new ClientFailure("The service changed the MCP approval request.");
            if (_pending.Count >= NativeToolCalls.MaxCalls && !_pending.ContainsKey(id))
                throw new ClientFailure("The service requested too many MCP approvals.");
            _pending[id] = original;
        }
        else if (type == "mcp_call" && String(item, "id") is { Length: > 0 and <= 256 } callId
            && (String(item, "approval_request_id") is not null || gateway && (callId.StartsWith(HostedPrefix, StringComparison.Ordinal)
                || String(item, "server_label") == "openai" && String(item, "status") == "completed" && ChatWire.AudioReceipt(callId, String(item, "name")))))
        {
            _completed[callId] = Keep(item, "type", "id", "name", "server_label", "arguments", "output", "error", "status");
        }
    }

    internal Pending[] Requests() => _pending.Select(pair =>
    {
        var (id, item) = pair;
        var proof = String(_proofs, id);
        if (gateway && string.IsNullOrWhiteSpace(proof))
            throw new ClientFailure("The gateway did not supply the proof for this MCP approval.");
        if (String(item, "name") is not { Length: > 0 and <= 256 } name || String(item, "server_label") is not { Length: > 0 and <= 256 } server)
            throw new ClientFailure("The service returned an incomplete MCP approval request.");
        var raw = Value(item, "arguments");
        var args = raw.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? "{}" : String(item, "arguments");
        try
        {
            if (args is null || args.Length > 65536) throw new JsonException();
            using var document = JsonDocument.Parse(args, new JsonDocumentOptions { AllowDuplicateProperties = false });
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException();
            return new Pending(id, item, proof, new(name, document.RootElement.Clone(), server));
        }
        catch (JsonException) { throw new ClientFailure("The service returned invalid MCP approval arguments."); }
    }).ToArray();

    internal void SaveCompleted(ReplyAccumulator? reply, string url, string model)
    {
        if (reply is null || _completed.Count == 0) return;
        reply.SetMetadata(MetadataKey, JsonSerializer.SerializeToElement(new { url, model,
            completed = _completed.Values, receipts = _receipts.ValueKind == JsonValueKind.Object ? (JsonElement?)_receipts : null }));
    }

    internal static object Replay(object payload, Conversation conversation, string url, string model, bool gateway,
        IReadOnlyList<Decision> decisions, bool replayHistory = true)
    {
        var records = new Dictionary<string, (JsonElement Item, int BeforeUser)>(StringComparer.Ordinal);
        var receipts = new JsonObject();
        var users = 0;
        if (replayHistory)
        {
            foreach (var message in conversation.Messages)
            {
                if (message.Role == Role.user) users++;
                if (message.Role != Role.assistant || message.Metadata?.ContainsKey("streaikWindows") == true
                    || message.Metadata?.GetValueOrDefault(MetadataKey) is not JsonElement metadata
                    || String(metadata, "url") != url || String(metadata, "model") != model
                    || Value(metadata, "completed") is not { ValueKind: JsonValueKind.Array } completed) continue;
                foreach (var item in completed.EnumerateArray())
                {
                    if (String(item, "type") != "mcp_call" || String(item, "id") is not { Length: > 0 and <= 256 } id) continue;
                    if (gateway && id.StartsWith(HostedPrefix, StringComparison.Ordinal))
                    {
                        if (String(Value(metadata, "receipts"), id) is not { Length: > 0 } proof) continue;
                        receipts[id] = proof;
                    }
                    records.TryAdd(id, (Keep(item, "type", "id", "name", "server_label", "arguments", "output", "error", "status"), users));
                }
            }
        }
        if (records.Count == 0 && decisions.Count == 0) return payload;
        var body = payload as JsonObject ?? JsonSerializer.SerializeToNode(payload, payload.GetType(), Json)!.AsObject();
        var input = body["input"] as JsonArray ?? new JsonArray();
        var output = new JsonArray();
        users = 0;
        foreach (var item in input)
        {
            if (item is JsonObject message && (string?)message["role"] == "user")
            {
                foreach (var record in records.Values.Where(record => record.BeforeUser == users)) Add(record.Item);
                users++;
            }
            output.Add(item?.DeepClone());
        }
        foreach (var record in records.Values.Where(record => record.BeforeUser >= users)) Add(record.Item);

        var proofs = new JsonObject();
        foreach (var (request, approved) in decisions)
        {
            Add(request.Item);
            output.Add(new JsonObject { ["type"] = "mcp_approval_response", ["approval_request_id"] = request.Id, ["approve"] = approved });
            if (gateway) proofs[request.Id] = request.Proof;
        }
        body["input"] = output;
        if (proofs.Count > 0) body[ApprovalsKey] = proofs;
        if (receipts.Count > 0) body[HistoryKey] = receipts;
        return body;

        void Add(JsonElement item) => output.Add(JsonNode.Parse(item.GetRawText()));
    }

    private static JsonElement Keep(JsonElement item, params string[] fields) => JsonSerializer.SerializeToElement(fields
        .Select(field => (Field: field, Value: Value(item, field))).Where(entry => entry.Value.ValueKind != JsonValueKind.Undefined)
        .ToDictionary(entry => entry.Field, entry => entry.Value, StringComparer.Ordinal));

    private static JsonElement CloneObject(JsonElement source, string key) =>
        Value(source, key) is { ValueKind: JsonValueKind.Object } value ? value.Clone() : default;
}

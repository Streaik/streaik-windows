using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Vercel.Models;
using Streaik.Tools;

namespace Streaik.Client;

/// <summary>Reduces stream chunks to ordered Vercel UI parts. Tool events are data only.</summary>
public sealed class ReplyAccumulator(CatalogItem? model, ChatTarget target, DateTimeOffset timestamp)
{
    private readonly List<PartState> _parts = [];
    private readonly Dictionary<(string Type, string Id), PartState> _live = [];
    private readonly Dictionary<string, object> _metadata = [];
    private readonly Dictionary<string, JsonElement> _nativeUsage = [];
    private readonly Dictionary<string, JsonElement> _nativeGateway = [];
    private readonly Dictionary<string, McpContextBlock[]> _mcpContext = new(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, McpContextBlock[]> McpContext => _mcpContext;
    private static readonly string[] NativeMetricFields = ["cost", "ttft", "tps"];
    private string _id = Guid.NewGuid().ToString();
    private long _estimatedThinkingTokens;
    private bool _aggregatedAnthropicUsage;
    private CatalogItem? _model = model;
    public string? FinishReason { get; private set; }
    public bool IsCallingTool => _live.Any(entry => entry.Key.Type == "tool" &&
        (entry.Value.Value["state"]?.GetValue<string>() == "input-streaming" ||
            entry.Value.Value["state"]?.GetValue<string>() == "input-available" &&
            entry.Value.Value["providerExecuted"] is JsonValue provider && provider.TryGetValue<bool>(out var executed) && executed));

    internal void SetAnswerModel(CatalogItem selected) => _model = selected;

    internal void SetMetadata(string key, object value) => _metadata[key] = value;
    internal JsonElement GetMetadata(string key) => _metadata.GetValueOrDefault(key) is JsonElement value ? value : default;

    internal void ObserveMcpContext(JsonElement item)
    {
        var data = PortableConversations.String(item, "type") == McpContextBlock.UiPartType ? PortableConversations.Value(item, "data") : item;
        var location = PortableConversations.String(data, "location") ?? "gateway";
        if (location is not ("gateway" or "agent") || PortableConversations.Value(data, "blocks") is not { ValueKind: JsonValueKind.Array } blocks ||
            blocks.GetArrayLength() is 0 or > 64) return;
        try
        {
            if (blocks.Deserialize<McpContextBlock[]>(McpContextBlock.Json) is { } snapshot &&
                snapshot.All(block => block?.ModelContextProtocolServer?.ServerLabel is { Length: > 0 })) _mcpContext[location] = snapshot;
        }
        catch (JsonException) { /* Optional display metadata must not interrupt a reply. */ }
    }

    internal void ObserveHostedTool(JsonElement item)
    {
        if (PortableConversations.String(item, "type") != Streaik.Tools.HostedToolActivity.ResponsesEvent) return;
        var activity = PortableConversations.Value(item, "activity");
        if (PortableConversations.String(activity, "name") is not { Length: > 0 and <= 256 } name ||
            PortableConversations.String(activity, "callId") is not { Length: > 0 and <= 256 } id) return;
        var toolCallId = "windows-hosted-" + id;
        var input = PortableConversations.Value(activity, "input");
        var output = PortableConversations.Value(activity, "output");
        var errorText = PortableConversations.String(activity, "error");
        if (!_live.ContainsKey(("tool", toolCallId)) && input.ValueKind != JsonValueKind.Undefined)
            Apply(JsonSerializer.SerializeToElement(new { type = "tool-input-available", toolCallId, toolName = name, input, providerExecuted = true }));
        if (errorText is not null)
            Apply(JsonSerializer.SerializeToElement(new { type = "tool-output-error", toolCallId, errorText, providerExecuted = true }));
        else if (output.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            Apply(JsonSerializer.SerializeToElement(new { type = "tool-output-available", toolCallId, output, providerExecuted = true }));
    }

    public void PrependDecision(UIMessagePart part) => _parts.Insert(0, new(Node(PortableConversations.Element(part))));

    internal void Reset()
    {
        _parts.Clear(); _live.Clear(); _metadata.Clear(); _nativeUsage.Clear(); _nativeGateway.Clear();
        _id = Guid.NewGuid().ToString();
        _estimatedThinkingTokens = 0;
        _aggregatedAnthropicUsage = false;
        FinishReason = null;
    }

    internal void SetLocalToolResult(string id, JsonElement? output, string? error, ChatProtocol protocol, EditorMarkdown? preview = null)
    {
        var state = _live[("tool", id)];
        state.Cached = null;
        var part = state.Value;
        if (protocol == ChatProtocol.ApiChat && part["approval"] is JsonObject approval) approval["approved"] = true;
        part["state"] = error is null ? "output-available" : "output-error";
        if (output is { } result) part["output"] = JsonNode.Parse(result.GetRawText());
        if (error is not null) part["errorText"] = error;
        if (part["toolMetadata"] is JsonObject supplied) supplied.Remove(EditorMarkdown.Field);
        if (preview is not null && error is null)
        {
            if (part["toolMetadata"] is not JsonObject metadata) part["toolMetadata"] = metadata = new();
            metadata[EditorMarkdown.Field] = JsonSerializer.SerializeToNode(preview, PortableConversations.Json);
        }
        _metadata[LocalToolWire.ProtocolField] = protocol.Path();
    }

    internal void SetToolDecision(string id, bool approved, JsonElement? reviewedResult = null, bool local = false)
    {
        var state = _live[("tool", id)];
        state.Cached = null;
        var part = state.Value;
        part["approval"]!.AsObject()["approved"] = approved;
        part["state"] = reviewedResult is null ? "approval-responded" : "output-available";
        if (reviewedResult is { } result) part["output"] = JsonNode.Parse(result.GetRawText());
        if (local) _metadata[LocalToolWire.ProtocolField] = ChatProtocol.ApiChat.Path();
    }

    private sealed class PartState(JsonObject value, bool isText = false)
    {
        public JsonObject Value { get; } = value;
        public StringBuilder? Text { get; } = isText ? new() : null;
        public bool Ended { get; set; }
        // A live text delta must not reserialize the input, output, or media of earlier tool parts.
        public UIMessagePart? Cached { get; set; }
        private bool _cachedDone;

        public UIMessagePart Snapshot(bool completed)
        {
            var done = completed || Ended;
            if (Cached is { } cached && (Text is null || done == _cachedDone)) return cached;
            if (Text is { } text)
            {
                Value["text"] = text.ToString();
                Value["state"] = done ? "done" : "streaming";
                _cachedDone = done;
            }
            return Cached = PortableConversations.Part(JsonSerializer.SerializeToElement(Value));
        }
    }

    internal void Append(string type, string id, string? delta)
    {
        if (string.IsNullOrEmpty(delta)) return;
        var part = TextPart(type, id);
        part.Text!.Append(delta);
        part.Cached = null;
    }

    internal void RecordNativeUsage(JsonElement usage, string input, string output)
    {
        if (_aggregatedAnthropicUsage) return;
        Record(input, "promptTokens");
        Record(output, "completionTokens");
        Record("total_tokens", "totalTokens");
        if (PortableConversations.Value(usage, "cost") is { ValueKind: JsonValueKind.Number or JsonValueKind.String } cost)
            _metadata["cost"] = cost.Clone();

        void Record(string source, string target)
        {
            if (PortableConversations.Value(usage, source) is { ValueKind: JsonValueKind.Number or JsonValueKind.String } value)
                _nativeUsage[target] = value.Clone();
        }
    }

    internal void RecordAnthropicUsage(long input, long output)
    {
        RecordNativeUsage(JsonSerializer.SerializeToElement(new { input_tokens = input, output_tokens = output, total_tokens = input + output }),
            "input_tokens", "output_tokens");
        _aggregatedAnthropicUsage = true;
    }

    internal void AddAnthropicThinkingEstimate(int count)
    {
        _estimatedThinkingTokens += count;
        _metadata["estimatedThinkingTokens"] = _estimatedThinkingTokens;
    }

    internal void CompleteAnthropicReasoning(int index, JsonObject block)
    {
        var part = TextPart("reasoning", index.ToString(System.Globalization.CultureInfo.InvariantCulture));
        part.Ended = true;
        part.Cached = null;
        part.Value["providerMetadata"] = new JsonObject { ["anthropic"] = new JsonObject { ["nativeBlock"] = block.DeepClone() } };
    }

    internal void RecordNativeGatewayMetrics(JsonElement gateway)
    {
        if (gateway.ValueKind != JsonValueKind.Object) return;
        foreach (var field in NativeMetricFields)
            if (gateway.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number
                && value.TryGetDouble(out var number) && double.IsFinite(number) && number >= 0)
                _nativeGateway[field] = value.Clone();
    }

    internal void RecordDirectMetrics(long? input, long? output, long? total, double? cost, double? ttft, double? tps)
    {
        Record(_nativeUsage, "promptTokens", input);
        Record(_nativeUsage, "completionTokens", output);
        Record(_nativeUsage, "totalTokens", total);
        Record(_nativeGateway, "cost", cost);
        Record(_nativeGateway, "ttft", ttft);
        Record(_nativeGateway, "tps", tps);
        if (_nativeGateway.Count != 0) _nativeGateway["source"] = JsonSerializer.SerializeToElement("direct");

        static void Record<T>(Dictionary<string, JsonElement> fields, string key, T? value) where T : struct
        {
            if (value is { } number) fields[key] = JsonSerializer.SerializeToElement(number);
        }
    }

    private PartState TextPart(string type, string id)
    {
        if (_live.TryGetValue((type, id), out var part)) return part;
        part = new(new JsonObject { ["type"] = type }, true);
        _parts.Add(part);
        _live[(type, id)] = part;
        return part;
    }

    internal void Apply(JsonElement chunk)
    {
        var type = PortableConversations.String(chunk, "type");
        if (type is null) return;
        if (type is "start" or "finish" or "message-metadata")
        {
            if (type == "start" && PortableConversations.String(chunk, "messageId") is { Length: > 0 } id) _id = id;
            if (type == "finish") FinishReason = PortableConversations.String(chunk, "finishReason");
            if (PortableConversations.Value(chunk, "messageMetadata") is { ValueKind: JsonValueKind.Object } metadata)
            {
                var anthropic = PortableConversations.Value(PortableConversations.Value(metadata, "providerMetadata"), "anthropic");
                if (PortableConversations.Value(anthropic, "estimatedThinkingTokens") is { ValueKind: JsonValueKind.Number } estimate
                    && estimate.TryGetInt64(out var count) && count >= 0) _metadata["estimatedThinkingTokens"] = count;
                foreach (var property in metadata.EnumerateObject()) _metadata[property.Name] = property.Value.Clone();
            }
            return;
        }
        if (type is "text-start" or "text-delta" or "text-end" or "reasoning-start" or "reasoning-delta" or "reasoning-end")
        {
            var part = TextPart(type[..type.IndexOf('-')], PortableConversations.String(chunk, "id") ?? "0");
            part.Text!.Append(PortableConversations.String(chunk, "delta"));
            part.Ended |= type.EndsWith("-end", StringComparison.Ordinal);
            part.Cached = null;
            Copy(chunk, part.Value, "providerMetadata", "citations");
            return;
        }
        if (type is "start-step" or "step-start") { _parts.Add(new(new JsonObject { ["type"] = "step-start" })); return; }
        if (type is "source-url" or "source-document" or "file" || type.StartsWith("data-", StringComparison.Ordinal))
        {
            if (PortableConversations.Value(chunk, "transient").ValueKind == JsonValueKind.True) return;
            var value = Node(chunk);
            if (type.StartsWith("data-", StringComparison.Ordinal) && PortableConversations.String(chunk, "id") is { } id)
            {
                if (_live.TryGetValue((type, id), out var previous)) _parts[_parts.IndexOf(previous)] = _live[(type, id)] = new(value);
                else _parts.Add(_live[(type, id)] = new(value));
            }
            else _parts.Add(new(value));
            return;
        }
        if (type.StartsWith("tool-", StringComparison.Ordinal)) ApplyTool(type, chunk);
    }

    private void ApplyTool(string type, JsonElement chunk)
    {
        if (PortableConversations.String(chunk, "toolCallId") is not { Length: > 0 } id) return;
        if (type == "tool-approval-request")
        {
            if (!_live.TryGetValue(("tool", id), out var pending) || (string?)pending.Value["state"] != "input-available"
                || pending.Value.ContainsKey("approval") || PortableConversations.String(chunk, "approvalId") is not { } approval
                || string.IsNullOrWhiteSpace(approval)) return;
            pending.Cached = null;
            pending.Value["state"] = "approval-requested";
            var value = new JsonObject { ["id"] = approval };
            Copy(chunk, value, "signature");
            if (PortableConversations.Value(chunk, "approvalDescriptor") is { ValueKind: JsonValueKind.Object } descriptor)
                value["descriptor"] = Node(descriptor);
            pending.Value["approval"] = value;
            return;
        }
        var state = type switch
        {
            "tool-input-start" or "tool-input-delta" => "input-streaming",
            "tool-call" or "tool-input-available" => "input-available",
            "tool-input-error" or "tool-output-error" => "output-error",
            "tool-output-available" => "output-available",
            "tool-output-denied" => "output-denied",
            _ => null
        };
        if (state is null) return;
        if (!_live.TryGetValue(("tool", id), out var part))
        {
            if (PortableConversations.String(chunk, "toolName") is not { Length: > 0 } name) return;
            var dynamic = PortableConversations.Value(chunk, "dynamic").ValueKind == JsonValueKind.True;
            var value = new JsonObject { ["type"] = dynamic ? "dynamic-tool" : $"tool-{name}", ["toolCallId"] = id };
            if (dynamic) value["toolName"] = name;
            _parts.Add(_live[("tool", id)] = part = new(value));
        }
        part.Cached = null;
        part.Value["state"] = state;
        Copy(chunk, part.Value, "input", "output", "errorText", "providerExecuted", "preliminary", "title", "toolMetadata");
        if (PortableConversations.Value(chunk, "providerMetadata") is { ValueKind: JsonValueKind.Object } metadata)
            part.Value[type.StartsWith("tool-output", StringComparison.Ordinal) ? "resultProviderMetadata" : "callProviderMetadata"] = Node(metadata);
    }

    public UIMessage Snapshot(bool completed)
    {
        var metadata = new Dictionary<string, object>(_metadata)
        {
            ["timestamp"] = PortableConversations.Timestamp(timestamp)
        };
        if (_model is { } answer) metadata["model"] = answer.Id;
        else { metadata.Remove("model"); metadata.Remove("provider"); }
        if (_nativeUsage.Count != 0) metadata["usage"] = JsonSerializer.SerializeToElement(_nativeUsage);
        if (_nativeGateway.Count != 0)
        {
            var scoped = metadata.GetValueOrDefault("providerMetadata") is JsonElement { ValueKind: JsonValueKind.Object } prior
                ? prior.EnumerateObject().ToDictionary(field => field.Name, field => (object)field.Value) : [];
            scoped["gateway"] = _nativeGateway;
            metadata["providerMetadata"] = JsonSerializer.SerializeToElement(scoped);
        }
        if (_model is { } selected && ReplyIdentity.ProviderId(target, selected) is { } provider) metadata["provider"] = provider;
        if (!completed) metadata["streaikWindows"] = new { partial = true };
        var parts = new List<UIMessagePart>();
        foreach (var part in _parts) parts.Add(part.Snapshot(completed));
        return new() { Id = _id, Role = Role.assistant, Parts = parts, Metadata = metadata };
    }

    private static JsonObject Node(JsonElement value) => JsonNode.Parse(value.GetRawText())!.AsObject();
    private static void Copy(JsonElement source, JsonObject destination, params string[] names)
    {
        foreach (var name in names)
            if (source.TryGetProperty(name, out var value)) destination[name] = JsonNode.Parse(value.GetRawText());
    }
}

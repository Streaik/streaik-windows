using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Vercel.Models;

namespace Streaik.Client;

/// <summary>Reduces stream chunks to ordered Vercel UI parts. Tool events are data only.</summary>
public sealed class ReplyAccumulator(CatalogItem model, ChatTarget target, DateTimeOffset timestamp)
{
    private readonly List<PartState> _parts = [];
    private readonly Dictionary<(string Type, string Id), PartState> _live = [];
    private readonly Dictionary<string, object> _metadata = [];
    private string _id = Guid.NewGuid().ToString();
    public string? FinishReason { get; private set; }

    internal void Reset()
    {
        _parts.Clear(); _live.Clear(); _metadata.Clear();
        _id = Guid.NewGuid().ToString();
        FinishReason = null;
    }

    internal void SetLocalToolResult(string id, JsonElement? output, string? error, ChatProtocol protocol)
    {
        var part = _live[("tool", id)].Value;
        if (protocol == ChatProtocol.ApiChat) part["approval"]!.AsObject()["approved"] = true;
        part["state"] = error is null ? "output-available" : "output-error";
        if (output is { } result) part["output"] = JsonNode.Parse(result.GetRawText());
        if (error is not null) part["errorText"] = error;
        _metadata[LocalToolWire.ProtocolField] = protocol.Path();
    }

    private sealed class PartState(JsonObject value, bool isText = false)
    {
        public JsonObject Value { get; } = value;
        public StringBuilder? Text { get; } = isText ? new() : null;
        public bool Ended { get; set; }
    }

    internal void Append(string type, string id, string? delta)
    {
        if (!string.IsNullOrEmpty(delta)) TextPart(type, id).Text!.Append(delta);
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
                foreach (var property in metadata.EnumerateObject()) _metadata[property.Name] = property.Value.Clone();
            return;
        }
        if (type is "text-start" or "text-delta" or "text-end" or "reasoning-start" or "reasoning-delta" or "reasoning-end")
        {
            var part = TextPart(type[..type.IndexOf('-')], PortableConversations.String(chunk, "id") ?? "0");
            part.Text!.Append(PortableConversations.String(chunk, "delta"));
            part.Ended |= type.EndsWith("-end", StringComparison.Ordinal);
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
        var state = type switch
        {
            "tool-input-start" or "tool-input-delta" => "input-streaming",
            "tool-call" or "tool-input-available" => "input-available",
            "tool-input-error" or "tool-output-error" => "output-error",
            "tool-output-available" => "output-available",
            "tool-approval-request" => "approval-requested",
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
        part.Value["state"] = state;
        Copy(chunk, part.Value, "input", "output", "errorText", "providerExecuted", "preliminary", "title", "toolMetadata");
        if (PortableConversations.Value(chunk, "providerMetadata") is { ValueKind: JsonValueKind.Object } metadata)
            part.Value[type.StartsWith("tool-output", StringComparison.Ordinal) ? "resultProviderMetadata" : "callProviderMetadata"] = Node(metadata);
        if (type == "tool-approval-request" && PortableConversations.String(chunk, "approvalId") is { } approval)
        {
            var value = new JsonObject { ["id"] = approval };
            Copy(chunk, value, "signature");
            part.Value["approval"] = value;
        }
    }

    public UIMessage Snapshot(bool completed)
    {
        var metadata = new Dictionary<string, object>(_metadata)
        {
            ["model"] = model.Id, ["timestamp"] = PortableConversations.Timestamp(timestamp)
        };
        if (ReplyIdentity.ProviderId(target, model) is { } provider) metadata["provider"] = provider;
        if (!completed) metadata["streaikWindows"] = new { partial = true };
        var parts = new List<UIMessagePart>();
        foreach (var part in _parts)
        {
            var value = (JsonObject)part.Value.DeepClone();
            if (part.Text is { } text)
            {
                value["text"] = text.ToString();
                value["state"] = completed || part.Ended ? "done" : "streaming";
            }
            parts.Add(PortableConversations.Part(JsonSerializer.SerializeToElement(value)));
        }
        return new() { Id = _id, Role = Role.assistant, Parts = parts, Metadata = metadata };
    }

    private static JsonObject Node(JsonElement value) => JsonNode.Parse(value.GetRawText())!.AsObject();
    private static void Copy(JsonElement source, JsonObject destination, params string[] names)
    {
        foreach (var name in names)
            if (source.TryGetProperty(name, out var value)) destination[name] = JsonNode.Parse(value.GetRawText());
    }
}

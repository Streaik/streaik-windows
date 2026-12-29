using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Streaik.Vercel.Models;

namespace Streaik.Client;

public sealed class Conversation
{
    public string Id { get; init; } = Guid.NewGuid().ToString();
    public List<UIMessage> Messages { get; init; } = [];
    public Dictionary<string, JsonElement>? Metadata { get; set; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }

    [JsonIgnore] public string? Name { get => Get<string>("name"); set => Set("name", value); }
    [JsonIgnore] public string? Model { get => Get<string>("model"); set => Set("model", value); }
    [JsonIgnore] public string? Schedule { get => Get<string>("schedule"); set => Set("schedule", value); }
    [JsonIgnore] public long? ScheduleLast { get => Get<long?>("scheduleLast"); set => Set("scheduleLast", value); }
    [JsonIgnore] public ScheduleRoute? ScheduleRoute { get => Get<ScheduleRoute>("scheduleRoute"); set => Set("scheduleRoute", value); }

    public void ClearSchedule()
    {
        Schedule = null;
        ScheduleLast = null;
        ScheduleRoute = null;
    }
    [JsonIgnore] public bool Pinned { get => Get<bool>("pinned"); set => Set("pinned", value); }
    [JsonIgnore] public DateTimeOffset Updated
    {
        get => ParseDate(Get<string>("updatedAt")) ?? Messages.AsEnumerable().Reverse()
            .Select(m => ParseDate(PortableConversations.MetadataString(m, "timestamp"))).FirstOrDefault(t => t.HasValue) ?? DateTimeOffset.UnixEpoch;
        set => Set("updatedAt", PortableConversations.Timestamp(value));
    }
    private const string WindowsHints = "streaikWindows";
    private const string ReplyTarget = "streaikWindowsChatTarget";

    [JsonIgnore] public ChatTarget Target
    {
        get => Hint("target") switch { "agents" => ChatTarget.Agents, "direct" => ChatTarget.Direct, _ => ChatTarget.Gateway };
        set => SetHint("target", value switch { ChatTarget.Agents => "agents", ChatTarget.Direct => "direct", _ => null });
    }
    [JsonIgnore] public string? AgentKey => Hint("agentKey") ?? (Target == ChatTarget.Agents && Model is { } id ? $"remote:{id}" : null);
    [JsonIgnore] public ChatProtocol? AgentProtocol => AgentChatRoute.ParseTransport(Hint("agentProtocol"));
    [JsonIgnore] public ChatProtocol? DirectProtocol => AgentChatRoute.ParseTransport(Hint("directProtocol"));
    [JsonIgnore] public AgentChatRoute? RequestedAgentRoute => PortableConversations.Value(WindowsMetadata, "agentRouteDefault").ValueKind == JsonValueKind.True
        ? null : AgentProtocol is { } protocol ? new(Target, protocol) : null;
    [JsonIgnore] public string[]? ModelCandidates => CandidateHint("modelCandidates");
    [JsonIgnore] public string[]? AgentCandidates => CandidateHint("agentCandidates");

    public ChatTarget TargetFor(UIMessage message) => PortableConversations.MetadataString(message, ReplyTarget) switch
    {
        "agents" => ChatTarget.Agents, "gateway" => ChatTarget.Gateway, "direct" => ChatTarget.Direct, _ => Target
    };

    public void SetChatSelection(AgentChatRoute route, string? agentKey, string model, string[]? modelCandidates = null,
        string[]? agentCandidates = null, ChatProtocol? originalProtocol = null, bool agentRouteDefault = false)
    {
        if (Target != route.Target)
        {
            // Older turns inherit the conversation's route until it changes.
            var prior = Target switch { ChatTarget.Agents => "agents", ChatTarget.Direct => "direct", _ => "gateway" };
            for (var i = 0; i < Messages.Count; i++)
            {
                var turn = Messages[i];
                if (turn.Role != Role.assistant || PortableConversations.MetadataString(turn, ReplyTarget) is not null) continue;
                if (turn.Metadata is { } metadata) metadata[ReplyTarget] = prior;
                else Messages[i] = new() { Id = turn.Id, Role = turn.Role, Parts = turn.Parts, Metadata = new() { [ReplyTarget] = prior } };
            }
        }
        Target = route.Target;
        SetHint("directProtocol", route.Target == ChatTarget.Direct ? route.Protocol.Path() : null);
        SetHint("agentKey", agentKey);
        SetHint("agentProtocol", agentKey is null ? null : (originalProtocol ?? route.Protocol).Path());
        SetHint<bool?>("agentRouteDefault", agentKey is not null && agentRouteDefault ? true : null);
        RememberChatCandidates(modelCandidates, agentCandidates);
        Model = model;
    }

    public void RememberChatCandidates(string[]? modelCandidates, string[]? agentCandidates)
    {
        SetHint("modelCandidates", modelCandidates is { Length: > 1 } ? modelCandidates : null);
        SetHint("agentCandidates", agentCandidates is { Length: > 1 } ? agentCandidates : null);
    }

    private JsonElement WindowsMetadata => Metadata?.GetValueOrDefault(WindowsHints) ?? default;
    private string? Hint(string key) => PortableConversations.String(WindowsMetadata, key);

    private string[]? CandidateHint(string key) => PortableConversations.Value(WindowsMetadata, key) is
        { ValueKind: JsonValueKind.Array } values ? values.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String)
            .Select(value => value.GetString()!).Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal).ToArray() : null;

    private void SetHint<T>(string key, T? value)
    {
        var hints = Get<Dictionary<string, JsonElement>>(WindowsHints) ?? [];
        if (value is null) hints.Remove(key);
        else hints[key] = JsonSerializer.SerializeToElement(value);
        Set(WindowsHints, hints.Count == 0 ? null : hints);
    }
    [JsonIgnore] public string OpeningText => Messages.FirstOrDefault(m => m.Role == Role.user) is { } message
        ? string.Join(' ', PortableConversations.Text(message).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) : "";
    [JsonIgnore] public string Title => string.Concat(((string.IsNullOrWhiteSpace(Name) ? OpeningText : Name.Trim()) is { Length: > 0 } name
        ? name : Messages.FirstOrDefault(m => m.Role == Role.user)?.Parts.Select(ChatAttachments.DisplayName)
            .FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)) ?? "New chat")
        .EnumerateRunes().Take(60).Select(r => r.ToString()));

    private T? Get<T>(string key)
    {
        if (Metadata?.TryGetValue(key, out var value) != true) return default;
        try { return value.Deserialize<T>(); }
        catch (JsonException) { return default; }
    }

    private void Set<T>(string key, T? value)
    {
        if (value is null) Metadata?.Remove(key);
        else (Metadata ??= [])[key] = JsonSerializer.SerializeToElement(value);
    }

    private static DateTimeOffset? ParseDate(string? date) => DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture,
        DateTimeStyles.AssumeUniversal, out var result) ? result : null;
}

/// <summary>The web exchange document is not a native view model. Unknown parts, fields and metadata stay intact.</summary>
public static class PortableConversations
{
    public static JsonSerializerOptions Json { get; } = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        { WriteIndented = true, PropertyNameCaseInsensitive = false, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
        options.Converters.Add(new MessageConverter());
        options.Converters.Add(new PartConverter());
        return options;
    }

    public static Conversation Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return Read(document.RootElement);
    }

    internal static Conversation Read(JsonElement root, bool allowEmpty = false)
    {
        if (String(root, "id") is not { } id || string.IsNullOrWhiteSpace(id) || id is "." or ".."
            || !OptionalStrings(root, "name", "updatedAt", "model")
            || Value(root, "messages") is not { ValueKind: JsonValueKind.Array } messages || !allowEmpty && messages.GetArrayLength() == 0)
            throw new JsonException("Invalid conversation JSON.");
        var result = root.Deserialize<Conversation>(Json)!;
        if (result.Messages.Any(m => m is null)) throw new JsonException("Invalid null conversation message.");
        return result;
    }

    public static string Write(Conversation conversation) => JsonSerializer.Serialize(conversation, Json);
    public static string Timestamp(DateTimeOffset date) => date.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    public static UIMessage TextMessage(Role role, string text, string? id = null, DateTimeOffset? timestamp = null)
        => Message(role, [new TextUIPart { Text = text }], id, timestamp);

    public static UIMessage Message(Role role, List<UIMessagePart> parts, string? id = null, DateTimeOffset? timestamp = null)
        => new() { Id = id ?? Guid.NewGuid().ToString(), Role = role, Parts = parts,
            Metadata = timestamp is { } time ? new() { ["timestamp"] = Timestamp(time) } : null };

    public static string Text(UIMessage message) => string.Join("\n\n", message.Parts.Where(p => p.Type == "text"
        && (message.Role != Role.user || ChatAttachments.ConvertedName(p) is null)).Select(p => String(Element(p), "text") ?? ""));
    public static string? PartState(UIMessagePart part) => String(Element(part), "state");
    public static bool WasInterrupted(UIMessage message) => message.Parts.Any(p => PartState(p) == "streaming")
        || message.Metadata?.GetValueOrDefault("streaikWindows") is JsonElement hints && Value(hints, "partial").ValueKind == JsonValueKind.True;
    public static string? MetadataString(UIMessage message, string name) => message.Metadata?.TryGetValue(name, out var value) == true
        ? value as string ?? (value is JsonElement { ValueKind: JsonValueKind.String } json ? json.GetString() : null) : null;
    public static bool HasRealtimeUsage(UIMessage message) => message.Role == Role.assistant &&
        message.Metadata?.GetValueOrDefault("providerMetadata") is JsonElement provider &&
        (String(Value(provider, "openai"), "usageScope") is not null || String(Value(provider, "google"), "usageScope") is not null
            || String(Value(provider, "suissespeech"), "usageScope") is not null || String(Value(provider, "shihab"), "usageScope") is not null);
    public static JsonElement Element(UIMessagePart part) => part is RawPart raw ? raw.Value : JsonSerializer.SerializeToElement(part, part.GetType(), Json);
    internal static UIMessagePart Part(JsonElement part) => new RawPart(part.Clone());
    internal static JsonElement Value(JsonElement json, string key) => json.ValueKind == JsonValueKind.Object && json.TryGetProperty(key, out var value) ? value : default;
    internal static string? String(JsonElement json, string key) => Value(json, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static bool OptionalStrings(JsonElement root, params string[] keys) => Value(root, "metadata") is var metadata
        && (metadata.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null || metadata.ValueKind == JsonValueKind.Object
            && keys.All(key => Value(metadata, key).ValueKind is JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.String));

    private sealed class RawPart(JsonElement value) : UIMessagePart
    {
        public JsonElement Value { get; } = value;
        public override string Type { get; init; } = String(value, "type")!;
    }

    private sealed class PartConverter : JsonConverter<UIMessagePart>
    {
        public override UIMessagePart Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            var part = document.RootElement;
            var name = String(part, "type");
            if (string.IsNullOrWhiteSpace(name) || name switch
            {
                "text" or "reasoning" => String(part, "text") is null,
                "file" => String(part, "url") is null || String(part, "mediaType") is null
                    || Value(part, "filename").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.String),
                "source-url" => String(part, "url") is null,
                "dynamic-tool" => string.IsNullOrWhiteSpace(String(part, "toolName")) || string.IsNullOrWhiteSpace(String(part, "toolCallId")),
                _ => name.StartsWith("tool-", StringComparison.Ordinal) && string.IsNullOrWhiteSpace(String(part, "toolCallId"))
            }) throw new JsonException("Invalid conversation part.");
            return Part(part);
        }

        public override void Write(Utf8JsonWriter writer, UIMessagePart part, JsonSerializerOptions options) => Element(part).WriteTo(writer);
    }

    private sealed class PortableMessage : UIMessage
    {
        public Dictionary<string, JsonElement> Extra { get; init; } = [];
    }

    private sealed class MessageConverter : JsonConverter<UIMessage>
    {
        public override UIMessage Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            var root = document.RootElement;
            var id = String(root, "id");
            var role = String(root, "role");
            if (string.IsNullOrWhiteSpace(id) || role is not ("user" or "assistant" or "system")
                || !OptionalStrings(root, "model", "timestamp") || Value(root, "parts").ValueKind != JsonValueKind.Array)
                throw new JsonException("Invalid conversation message.");
            var parts = root.GetProperty("parts").Deserialize<List<UIMessagePart>>(options)!;
            if (parts.Any(p => p is null)) throw new JsonException("Invalid null conversation part.");
            return new PortableMessage
            {
                Id = id, Role = Enum.Parse<Role>(role), Parts = parts,
                Metadata = Value(root, "metadata") is { ValueKind: JsonValueKind.Object } metadata
                    ? metadata.Deserialize<Dictionary<string, object>>(options) : null,
                Extra = root.EnumerateObject().Where(p => p.Name is not ("id" or "role" or "metadata" or "parts"))
                    .ToDictionary(p => p.Name, p => p.Value.Clone())
            };
        }

        public override void Write(Utf8JsonWriter writer, UIMessage message, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            writer.WriteString("id", message.Id);
            writer.WriteString("role", message.Role.ToString());
            writer.WritePropertyName("parts");
            JsonSerializer.Serialize(writer, message.Parts, options);
            if (message.Metadata is not null)
            {
                writer.WritePropertyName("metadata");
                JsonSerializer.Serialize(writer, message.Metadata, options);
            }
            if (message is PortableMessage portable)
                foreach (var (name, value) in portable.Extra) { writer.WritePropertyName(name); value.WriteTo(writer); }
            writer.WriteEndObject();
        }
    }
}

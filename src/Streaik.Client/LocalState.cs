using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Streaik.Client;

public sealed class Preferences
{
    public const int MaxChatDelay = 1000;
    public const int ChatDelayStep = 10;
    private int _chatDelayMilliseconds = 40;

    public string Theme { get; set; } = "System";
    public bool UseBundledRuntimes { get; set; } = true;
    public bool ShowHistory { get; set; }
    public int ChatDelayMilliseconds
    {
        get => _chatDelayMilliseconds;
        set => _chatDelayMilliseconds = (Math.Clamp(value, 0, MaxChatDelay) + ChatDelayStep / 2) / ChatDelayStep * ChatDelayStep;
    }
    public HashSet<string> PinnedPages { get; set; } = [];
    public ChatTarget Target { get; set; } = ChatTarget.Gateway;
    public ChatProtocol GatewayProtocol { get; set; } = ChatProtocol.ApiChat;
    public ChatProtocol AgentProtocol { get; set; } = ChatProtocol.ApiChat;
}

public sealed record Turn(string Role, string Content)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ModelId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProviderId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsPartial { get; init; }
}

public sealed class Conversation
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public DateTimeOffset Updated { get; set; } = DateTimeOffset.UtcNow;
    public bool Pinned { get; set; }
    public ChatTarget Target { get; set; }
    public string? Model { get; set; }
    public List<Turn> Messages { get; init; } = [];
    public string Title => Messages.FirstOrDefault(m => m.Role == "user")?.Content.Trim() is { Length: > 0 } text
        ? string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) : "New chat";
}

public sealed class LocalState(string editionDirectory)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    public Preferences ReadPreferences() => Read<Preferences>(Path.Combine(editionDirectory, "settings.json")) ?? new();
    public void Save(Preferences preferences) => Write(Path.Combine(editionDirectory, "settings.json"), preferences);

    public IReadOnlyList<Conversation> History(string profile, string query = "")
    {
        var folder = HistoryPath(profile);
        if (!Directory.Exists(folder)) return [];
        return Directory.EnumerateFiles(folder, "*.json").Select(Read<Conversation>).OfType<Conversation>()
            .Where(c => string.IsNullOrWhiteSpace(query) || c.Messages.Any(m => m.Content.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(c => c.Pinned).ThenByDescending(c => c.Updated).ToArray();
    }

    public void Save(string profile, Conversation conversation) => Write(ConversationPath(profile, conversation.Id), conversation);
    public void Delete(string profile, Guid id) => File.Delete(ConversationPath(profile, id));

    private string ConversationPath(string profile, Guid id) => Path.Combine(HistoryPath(profile), $"{id:N}.json");
    private string HistoryPath(string profile) => Path.Combine(editionDirectory, "history",
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(profile))));

    private static T? Read<T>(string path)
    {
        if (!File.Exists(path)) return default;
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json); }
        catch (JsonException) { return default; }
        catch (FileNotFoundException) { return default; }
    }

    private static void Write<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(value, Json));
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}

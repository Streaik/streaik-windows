using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Nodes;
using Streaik.Vercel.Models;

namespace Streaik.Client;

[JsonConverter(typeof(JsonStringEnumConverter<BundleRuntimeSource>))]
public enum BundleRuntimeSource { Off, Local, Hosted }

public enum SkillExecution { Default, Client, Hosted }

public sealed record ChatSkillPreferences(SkillExecution Execution = SkillExecution.Default, string[]? RemoteSkillIds = null)
{
    public string[] SelectedIds() => (RemoteSkillIds ?? []).Where(id => id is not null && OpenAIShellSkills.TryCentralId(id, out _, out _))
        .Distinct(StringComparer.Ordinal).ToArray();
}

public sealed class Preferences
{
    public string Theme { get; set; } = "System";
    public int ChatBackgroundOpacity { get; set; } = 25;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Language { get; set; }
    // Use the legacy switch only until a source is selected explicitly.
    public bool UseBundledRuntimes { get; set; } = true;
    public BundleRuntimeSource? BundleRuntime { get; set; }
    public InferenceRoute? EnabledRoutes { get; set; }
    public BundleRoute? EnabledBundleRoutes { get; set; }
    public bool? PreferCloudGateway { get; set; }
    public bool? PreferCloudAgents { get; set; }
    public BundleRuntimeSource ResolveBundleRuntime(bool hasHostedEndpoints) => BundleRuntime switch
    {
        BundleRuntimeSource.Local => BundleRuntimeSource.Local,
        BundleRuntimeSource.Hosted when hasHostedEndpoints => BundleRuntimeSource.Hosted,
        null when UseBundledRuntimes => BundleRuntimeSource.Local,
        _ => BundleRuntimeSource.Off
    };

    public bool ShowHistory { get; set; }
    public ChatToolChoice ToolChoice { get; set; }
    public ChatToolPolicy ToolPolicy { get; set; } = new();
    public ChatReasoningLevel Reasoning { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GoogleSingleSpeech? GoogleLiveSpeech { get; set; }
    public HashSet<string> LocalPlugins { get; set; } = [];
    public HashSet<string> PinnedPages { get; set; } = [];
    public ChatTarget Target { get; set; } = ChatTarget.Gateway;
    public ChatProtocol GatewayProtocol { get; set; } = ChatProtocol.ApiChat;
    public ChatProtocol? DirectProtocol { get; set; }
    public ChatProtocol AgentProtocol { get; set; } = ChatProtocol.ApiChat;
    public bool ConvertAttachmentsToText { get; set; }
    public bool ChatFileUploadsEnabled { get; set; } = true;
    public int ChatMaxFileSizeMb { get; set; } = ChatAttachments.DefaultFileMb;
    public bool ShareSystemContext { get; set; } = true;
    public bool ShareUserContext { get; set; } = true;
    public DictationMode Dictate { get; set; } = DictationMode.Windows;
    public bool ShowContextSize { get; set; } = true;
    public bool ShowMessageTokens { get; set; } = true;
    public bool ShowProviderLogo { get; set; } = true;
    public bool ShowMetrics { get; set; }
    public bool ShowDecisions { get; set; }
    public DecisionEndpoint DecisionEndpoint { get; set; } = DecisionEndpoint.V1;
    public DecisionExecution DecisionExecution { get; set; }
    public bool RouteDecision { get; set; }
    public bool ShowVoiceModels { get; set; } = true;
    public string? SpeechPreviewText { get; set; }
    public ToolOutputPreferences ToolOutput { get; set; } = new();
}

public sealed class LocalState(string editionDirectory)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    public Preferences ReadPreferences()
    {
        var preferences = Read<Preferences>(Path.Combine(editionDirectory, "settings.json")) ?? new();
        preferences.ChatBackgroundOpacity = Math.Clamp(preferences.ChatBackgroundOpacity, 0, 100);
        preferences.ToolOutput ??= new();
        preferences.ToolPolicy = (preferences.ToolPolicy ?? new()).Normalized();
        preferences.ChatMaxFileSizeMb = ChatAttachments.NormalizeFileLimit(preferences.ChatMaxFileSizeMb);
        if (!Enum.IsDefined(preferences.Reasoning)) preferences.Reasoning = ChatReasoningLevel.Default;
        if (!Enum.IsDefined(preferences.DecisionEndpoint)) preferences.DecisionEndpoint = DecisionEndpoint.V1;
        if (!Enum.IsDefined(preferences.DecisionExecution)) preferences.DecisionExecution = DecisionExecution.Client;
        return preferences;
    }
    public void Save(Preferences preferences) => Write(Path.Combine(editionDirectory, "settings.json"), preferences);
    public bool PrefersLocalContent(string profile, Uri contentBase) => Read<string>(ContentPreferencePath(profile, contentBase)) == "local";
    public void SaveContentPreference(string profile, Uri contentBase, bool local) =>
        Write(ContentPreferencePath(profile, contentBase), local ? "local" : "central");
    private string ContentPreferencePath(string profile, Uri contentBase) =>
        Path.Combine(editionDirectory, "content-settings", Key(profile), Key(contentBase.AbsoluteUri) + ".json");
    public ImagePreferences ReadImagePreferences(string profile)
    {
        var saved = Read<ImagePreferences>(ImagePreferencesPath(profile));
        if (saved?.Settings is not { Vercel: not null, Native: not null, OpenAI: not null }) return new();
        return Enum.IsDefined(saved.Route) ? saved : saved with { Route = ImageRoute.ApiImages };
    }
    public void SaveImagePreferences(string profile, ImagePreferences preferences) => Write(ImagePreferencesPath(profile), preferences);
    private string ImagePreferencesPath(string profile) => Path.Combine(editionDirectory, "images", Key(profile) + ".json");
    public SpeechSettings ReadSpeechSettings(string profile)
    {
        var settings = (Read<SpeechSettings>(SpeechSettingsPath(profile)) ?? new()).Normalized();
        // The old batch default was written even when the user hadn't picked a route.
        return settings is { RoutePreferenceVersion: 0, Route: SpeechRoute.ApiSpeech }
            ? settings with { Route = SpeechRoute.Automatic } : settings;
    }
    public void SaveSpeechSettings(string profile, SpeechSettings settings) =>
        Write(SpeechSettingsPath(profile), settings.Normalized() with { RoutePreferenceVersion = 1 });
    private string SpeechSettingsPath(string profile) => Path.Combine(editionDirectory, "speech-settings", Key(profile) + ".json");
    public SpeechLibrary SpeechLibrary(string profile) => new(Path.Combine(editionDirectory, "speech", Key(profile)));
    public TranscriptionSettings ReadTranscriptionSettings(string profile) => (Read<TranscriptionSettings>(TranscriptionSettingsPath(profile)) ?? new()).Normalized();
    public void SaveTranscriptionSettings(string profile, TranscriptionSettings settings) => Write(TranscriptionSettingsPath(profile), settings.Normalized());
    private string TranscriptionSettingsPath(string profile) => Path.Combine(editionDirectory, "transcription-settings", Key(profile) + ".json");
    public TranscriptionLibrary TranscriptionLibrary(string profile) => new(Path.Combine(editionDirectory, "transcriptions", Key(profile)));
    public VideoSettings ReadVideoSettings(string profile) => (Read<VideoSettings>(VideoSettingsPath(profile)) ?? new()).Normalized();
    public void SaveVideoSettings(string profile, VideoSettings settings) => Write(VideoSettingsPath(profile), settings.Normalized());
    private string VideoSettingsPath(string profile) => Path.Combine(editionDirectory, "video-settings", Key(profile) + ".json");
    public VideoLibrary VideoLibrary(string profile, string gatewayScope) => new(Path.Combine(editionDirectory, "videos", Key(profile), Key(gatewayScope)));
    internal IEnumerable<VideoLibrary> VideoLibraries(string profile)
    {
        var root = Path.Combine(editionDirectory, "videos", Key(profile));
        if (!Directory.Exists(root) || File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint)) yield break;
        foreach (var folder in Directory.EnumerateDirectories(root, "*", new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint }))
            if (Path.GetFileName(folder) is { Length: 64 } name && name.All(Uri.IsHexDigit)) yield return new(folder);
    }
    public Dictionary<string, JsonObject> ReadChatProviderSettings(string profile) =>
        ChatProviderSettings.Persistent(Read<Dictionary<string, JsonObject>>(ChatProviderSettingsPath(profile)));
    public void SaveChatProviderSettings(string profile, Dictionary<string, JsonObject> options) =>
        Write(ChatProviderSettingsPath(profile), ChatProviderSettings.Persistent(options));
    private string ChatProviderSettingsPath(string profile) => Path.Combine(editionDirectory, "chat-providers", Key(profile) + ".json");
    public ChatMcpSettings ReadChatMcpSettings(string profile, Func<IEnumerable<string>>? installedEndpoints = null)
    {
        var json = Read<JsonElement>(ChatMcpSettingsPath(profile));
        try
        {
            if (json.ValueKind != JsonValueKind.Object) return new();
            var settings = (json.Deserialize<ChatMcpSettings>(Json) ?? new()).Normalized();
            if (!json.TryGetProperty("policy", out var policy)) return settings;
            if (policy.ValueKind == JsonValueKind.Object && policy.TryGetProperty("readOnly", out var enabled) && enabled.ValueKind == JsonValueKind.True)
            {
                var saved = settings.Servers;
                // Attachments are session-only. Prioritize installed endpoints to retain the restriction on reattachment.
                var installed = installedEndpoints?.Invoke() ?? [];
                settings = settings with { Servers = installed.Concat(saved.Keys).Distinct(StringComparer.Ordinal)
                    .ToDictionary(endpoint => endpoint, endpoint => (saved.GetValueOrDefault(endpoint) ?? new()) with { ReadOnly = true }, StringComparer.Ordinal) };
                settings = settings.Normalized();
            }
            try { SaveChatMcpSettings(profile, settings); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { /* Use migrated settings in memory. */ }
            return settings;
        }
        catch (JsonException) { return new(); }
    }
    public void SaveChatMcpSettings(string profile, ChatMcpSettings settings) => Write(ChatMcpSettingsPath(profile), settings.Normalized());
    private string ChatMcpSettingsPath(string profile) => Path.Combine(editionDirectory, "chat-mcp", Key(profile) + ".json");
    public ModelProviderFilters ReadModelProviderFilters(string profile) => new(Read<Dictionary<ModelProviderType, string[]>>(ModelProviderFiltersPath(profile)));
    public void SaveModelProviderFilters(string profile, ModelProviderFilters filters) => Write(ModelProviderFiltersPath(profile), filters.Snapshot());
    private string ModelProviderFiltersPath(string profile) => Path.Combine(editionDirectory, "provider-filters", Key(profile) + ".json");
    public CatalogFavorites ReadCatalogFavorites(string? profile)
    {
        var keys = Read<FavoriteKeys>(CatalogFavoritesPath(profile));
        return new(keys?.ModelKeys, keys?.AgentKeys, keys?.SkillKeys);
    }
    public void SaveCatalogFavorites(string? profile, CatalogFavorites favorites) => Write(CatalogFavoritesPath(profile),
        new FavoriteKeys(favorites.Models.Order(StringComparer.Ordinal).ToArray(), favorites.Agents.Order(StringComparer.Ordinal).ToArray(),
            favorites.Skills.Order(StringComparer.Ordinal).ToArray()));
    private string CatalogFavoritesPath(string? profile) => Path.Combine(editionDirectory, "favorites", profile is null ? "anonymous.json" : Key(profile) + ".json");
    private sealed record FavoriteKeys(string[]? ModelKeys, string[]? AgentKeys, string[]? SkillKeys = null);

    public ChatSkillPreferences ReadChatSkillPreferences(string profile, string gatewayScope)
    {
        var value = Read<ChatSkillPreferences>(ChatSkillPreferencesPath(profile, gatewayScope)) ?? new();
        return Enum.IsDefined(value.Execution) ? value : value with { Execution = SkillExecution.Default };
    }
    public void SaveChatSkillPreferences(string profile, string gatewayScope, ChatSkillPreferences value) =>
        Write(ChatSkillPreferencesPath(profile, gatewayScope), value with { RemoteSkillIds = value.SelectedIds() });
    private string ChatSkillPreferencesPath(string profile, string gatewayScope) =>
        Path.Combine(editionDirectory, "chat-skills", Key(profile), Key(gatewayScope) + ".json");

    public ChatPluginPreferences ReadChatPluginPreferences(string profile)
    {
        var value = Read<ChatPluginPreferences>(ChatPluginPreferencesPath(profile)) ?? new();
        return Enum.IsDefined(value.Execution) ? value : value with { Execution = ChatPluginExecution.Default };
    }
    public void SaveChatPluginPreferences(string profile, ChatPluginPreferences value) =>
        Write(ChatPluginPreferencesPath(profile), value with { EnabledIds = value.EnabledIds?.Distinct().ToArray() });
    private string ChatPluginPreferencesPath(string profile) => Path.Combine(editionDirectory, "chat-plugins", Key(profile) + ".json");
    public ImageLibrary ImageLibrary(string profile) => new(Path.Combine(editionDirectory, "images", Key(profile)));
    public DocumentLibrary Documents(string profile) => new(Path.Combine(editionDirectory, "files", Key(profile)));
    public string MemoryDirectory(string profile) => Path.Combine(editionDirectory, "memories", Key(profile));
    public string EnsureMemoryDirectory(string profile) => MemoryFiles.EnsureDirectory(MemoryDirectory(profile));
    public Task<IReadOnlyList<string>> ListMemoryPathsAsync(string profile, CancellationToken token) =>
        new MemoryFiles(MemoryDirectory(profile)).ListPathsAsync(token);
    public Dictionary<string, AppAgentChoice> ReadAgentChoices(string profile) => Read<Dictionary<string, AppAgentChoice>>(AgentChoicesPath(profile)) ?? [];
    public void SaveAgentChoices(string profile, Dictionary<string, AppAgentChoice> choices) => Write(AgentChoicesPath(profile), choices);
    private string AgentChoicesPath(string profile) => Path.Combine(editionDirectory, "app-agents", Key(profile) + ".json");

    public AppAgentLibrary ReadAgentLibrary(string profile)
    {
        try
        {
            using var stream = File.OpenRead(AgentLibraryPath(profile));
            var library = JsonSerializer.Deserialize<AppAgentLibrary>(stream, Json);
            return library is not null && library.IsValid() ? library : throw new JsonException();
        }
        catch (FileNotFoundException) { return AppAgentLibrary.Empty; }
        catch (DirectoryNotFoundException) { return AppAgentLibrary.Empty; }
        catch (JsonException) { throw new ClientFailure("Windows could not read the local agent library. It was not changed."); }
    }

    public AppAgentLibrary ChangeAgentLibrary(string profile, Func<AppAgentLibrary, AppAgentLibrary> change)
    {
        var updated = change(ReadAgentLibrary(profile));
        if (!updated.IsValid()) throw new ClientFailure("Invalid agent library.");
        Write(AgentLibraryPath(profile), updated);
        return updated;
    }

    private string AgentLibraryPath(string profile) => Path.Combine(editionDirectory, "agent-library", Key(profile) + ".json");

    private const int AgentPluginLibraryLimit = 64 * 1024 * 1024;
    private string AgentPluginsPath(string profile) => Path.Combine(editionDirectory, "agent-plugins", Key(profile) + ".json");

    public AgentPluginPackage[] ReadAgentPlugins(string profile)
    {
        try
        {
            using var stream = File.OpenRead(AgentPluginsPath(profile));
            if (stream.Length > 128 * 1024 * 1024) throw new JsonException();
            var data = JsonSerializer.Deserialize<AgentPluginPackageData[]>(stream, Json) ?? throw new JsonException();
            if (data.Length > 128 || data.Any(item => item is null)) throw new JsonException();
            var packages = data.Select(AgentPluginPackage.Load).ToArray();
            ValidateAgentPlugins(packages);
            return packages;
        }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
        catch (Exception error) when (error is JsonException or ClientFailure)
        { throw new ClientFailure("Windows could not read the local plugin library. It was not changed."); }
    }

    public AgentPluginPackage[] ChangeAgentPlugins(string profile, Func<AgentPluginPackage[], AgentPluginPackage[]> change)
    {
        var updated = change(ReadAgentPlugins(profile));
        ValidateAgentPlugins(updated);
        Write(AgentPluginsPath(profile), updated.Select(package => package.Data).ToArray());
        return updated;
    }

    public static void ValidateAgentPlugins(AgentPluginPackage[] packages)
    {
        if (packages.Length > 128 || packages.Sum(package => package.Data.Files.Length + package.Data.DeniedPaths.Length) > 8192
            || packages.Sum(package => package.Data.Files.Sum(file => (long)(file.Data?.Length ?? 0))) > AgentPluginLibraryLimit)
            throw new ClientFailure("The plugin library is limited to 128 packages, 8,192 entries and 64 MiB of files.");
        if (packages.Select(package => package.Data.Id).Distinct().Count() != packages.Length
            || packages.Select(package => package.Manifest.Name).Distinct(StringComparer.Ordinal).Count() != packages.Length)
            throw new ClientFailure("A plugin with this name already exists.");
    }

    public IReadOnlyList<LocalSkill> ReadSkills(string profile)
    {
        // Unlike settings, unreadable library data must not be treated as empty and then overwritten.
        try
        {
            using var stream = File.OpenRead(SkillsPath(profile));
            var skills = JsonSerializer.Deserialize<LocalSkill[]>(stream, Json) ?? throw new JsonException();
            if (skills.Any(skill => skill is null || skill.Id == Guid.Empty || skill.Versions is not { Length: > 0 }
                || skill.Versions.Any(version => version is null || version.Number < 1 || version.Draft is not
                    { Name: { Length: > 0 }, Description: not null, Instructions: not null, License: not null,
                        Compatibility: not null, AllowedTools: not null, Files: not null }
                    || version.Draft.Files.Any(file => file is not { Path: not null, Data: not null }))
                || skill.Versions.Select(version => version.Number).Distinct().Count() != skill.Versions.Length
                || !skill.Versions.Any(version => version.Number == skill.DefaultVersion))
                || skills.Select(skill => skill.Id).Distinct().Count() != skills.Length
                || skills.Select(skill => skill.Current.Draft.Name).Distinct(StringComparer.Ordinal).Count() != skills.Length)
                throw new JsonException();
            return skills;
        }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
        catch (JsonException) { throw new ClientFailure("Windows could not read the local skills library. It was not changed."); }
    }

    public IReadOnlyList<LocalSkill> ChangeSkills(string profile, Func<IReadOnlyList<LocalSkill>, LocalSkill[]> change)
    {
        var updated = change(ReadSkills(profile));
        WriteFile(SkillsPath(profile), path =>
        {
            using var stream = File.Create(path);
            JsonSerializer.Serialize(stream, updated, Json);
        }, overwrite: true);
        return updated;
    }

    private string SkillsPath(string profile) => Path.Combine(editionDirectory, "skills", Key(profile) + ".json");

    public IReadOnlyList<Conversation> History(string profile, string query = "")
    {
        var folder = HistoryPath(profile);
        if (!Directory.Exists(folder)) return [];
        return Directory.EnumerateFiles(folder, "*.json").Select(ReadConversation).OfType<Conversation>()
            .Where(c => string.IsNullOrWhiteSpace(query) || c.Title.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase)
                || c.Messages.Any(m => m.Role != Role.system && PortableConversations.Text(m).Contains(query.Trim(), StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(c => c.Pinned).ThenByDescending(c => c.Updated).ToArray();
    }

    public Conversation? Find(string profile, string id) => ReadConversation(ConversationPath(profile, id));
    public void Save(string profile, Conversation conversation) => SaveConversation(profile, conversation, null);

    internal void SaveConversation(string profile, Conversation conversation, string? expected)
    {
        var path = ConversationPath(profile, conversation.Id);
        WithConversationLock(path, () =>
        {
            var stored = ReadConversation(path);
            if (expected is not null ? stored is null || PortableConversations.Write(stored) != expected
                : stored is not null && (stored.Schedule != conversation.Schedule || stored.ScheduleLast != conversation.ScheduleLast))
                throw new IOException("Conversation changed. Reopen it before trying again.");
            WriteText(path, PortableConversations.Write(conversation));
        });
    }

    private static void WithConversationLock(string path, Action action)
    {
        // Coordinate the read and atomic file replacement across app instances.
        var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(path.ToUpperInvariant())));
        using var mutex = new Mutex(false, "Streaik.Conversation." + key);
        try { if (!mutex.WaitOne(TimeSpan.FromSeconds(2))) throw new IOException("Conversation busy."); }
        catch (AbandonedMutexException) { /* Acquired after a previous process exited. */ }
        try { action(); }
        finally { mutex.ReleaseMutex(); }
    }
    public bool Add(string profile, Conversation conversation)
    {
        var path = ConversationPath(profile, conversation.Id);
        // An imported transcript can display tool results, but cannot vouch that they ran in this profile.
        conversation.ClearSchedule();
        foreach (var message in conversation.Messages) message.Metadata?.Remove(LocalToolWire.ProtocolField);
        try { WriteText(path, PortableConversations.Write(conversation), overwrite: false); return true; }
        catch (IOException) when (File.Exists(path)) { return false; }
    }
    public void Delete(string profile, string id)
    {
        var path = ConversationPath(profile, id);
        WithConversationLock(path, () => File.Delete(path));
    }

    private string ConversationPath(string profile, string id) => Path.Combine(HistoryPath(profile), ConversationFile(id));
    private static string ConversationFile(string id) => (Guid.TryParseExact(id, "D", out var guid) && id == guid.ToString()
        ? guid.ToString("N") : "id-" + Key(id)) + ".json";
    private string HistoryPath(string profile) => Path.Combine(editionDirectory, "history", Key(profile));
    private static string Key(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static Conversation? ReadConversation(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            if (PortableConversations.String(root, "id") is not { } id || ConversationFile(id) != Path.GetFileName(path)) return null;
            if (PortableConversations.Value(root, "updated").ValueKind == JsonValueKind.String
                && PortableConversations.Value(root, "target") is { ValueKind: JsonValueKind.Number } target && target.TryGetInt32(out var targetId) && Guid.TryParseExact(id, "D", out _)
                && PortableConversations.Value(root, "metadata").ValueKind == JsonValueKind.Undefined
                && PortableConversations.Value(root, "messages") is { ValueKind: JsonValueKind.Array } messages
                && messages.GetArrayLength() > 0 && messages.EnumerateArray().All(m => PortableConversations.String(m, "content") is not null
                    && (PortableConversations.String(m, "role") is "user" or "assistant" or "system")
                    && PortableConversations.Value(m, "parts").ValueKind == JsonValueKind.Undefined))
            {
                var conversation = new Conversation { Id = id, Model = PortableConversations.String(root, "model"),
                    Target = targetId == (int)ChatTarget.Agents ? ChatTarget.Agents : ChatTarget.Gateway,
                    Pinned = PortableConversations.Value(root, "pinned").ValueKind == JsonValueKind.True };
                conversation.Metadata!["updatedAt"] = root.GetProperty("updated").Clone();
                foreach (var (index, message) in messages.EnumerateArray().Index())
                {
                    var metadata = new Dictionary<string, object>();
                    if (PortableConversations.String(message, "modelId") is { } model) metadata["model"] = model;
                    if (PortableConversations.String(message, "providerId") is { } provider) metadata["provider"] = provider;
                    var partial = PortableConversations.Value(message, "isPartial").ValueKind == JsonValueKind.True;
                    conversation.Messages.Add(new() { Id = $"{id}-{index}", Role = Enum.Parse<Role>(message.GetProperty("role").GetString()!),
                        Parts = [new TextUIPart { Text = message.GetProperty("content").GetString()!, State = partial ? "streaming" : null }],
                        Metadata = metadata.Count == 0 ? null : metadata });
                }
                WriteText(path, PortableConversations.Write(conversation));
                return conversation;
            }
            return PortableConversations.Read(root);
        }
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException) { return null; }
        catch (FileNotFoundException) { return null; }
    }

    private static T? Read<T>(string path)
    {
        if (!File.Exists(path)) return default;
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json); }
        catch (JsonException) { return default; }
        catch (FileNotFoundException) { return default; }
    }

    private static void Write<T>(string path, T value) => WriteText(path, JsonSerializer.Serialize(value, Json));

    private static void WriteText(string path, string text, bool overwrite = true) =>
        WriteFile(path, temporary => File.WriteAllText(temporary, text), overwrite);

    private static void WriteFile(string path, Action<string> write, bool overwrite)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            write(temporary);
            File.Move(temporary, path, overwrite);
        }
        finally { File.Delete(temporary); }
    }
}

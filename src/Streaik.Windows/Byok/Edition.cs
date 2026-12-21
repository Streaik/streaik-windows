using System.Net.Http;
using System.Reflection;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using Streaik.Client;

namespace Streaik.Windows;

[SupportedOSPlatform("windows")]
internal sealed class Edition : IEditionSession
{
    internal const string Id = "byok";
    internal static Uri? HostedGateway { get; } = ReadEndpoint("StreaikGatewayUrl");
    internal static Uri? HostedAgentBackend { get; } = ReadEndpoint("StreaikAgentBackendUrl");
    internal static bool HasHostedEndpoints => HostedGateway is not null || HostedAgentBackend is not null;
    private readonly HttpClient? _http = HasHostedEndpoints ? IEditionSession.CreateRemoteClient() : null;
    private readonly Preferences _preferences;
    private StreaikApi? _cloudGateway, _cloudAgents;
#if STREAIK_BUNDLED
    private const bool Bundled = true;
    private readonly RuntimePair _runtimes = new();
    private StreaikApi? _localGateway, _localAgents;
    internal BundleRouteAvailability BundleRoutes => BundleRouteAvailability.Resolve(_preferences, true, HostedGateway is not null, HostedAgentBackend is not null);
#else
    private const bool Bundled = false;
#endif
    public RouteAvailability Routes => RouteAvailability.Resolve(_preferences, Bundled, true, HostedGateway is not null, HostedAgentBackend is not null);
    internal bool OffersGateway => Routes.Has(InferenceRoute.LocalGateway | InferenceRoute.CloudGateway);
    internal bool OffersAgents => Routes.Has(InferenceRoute.LocalAgents | InferenceRoute.CloudAgents);
    private readonly ProviderKeys _keys;
    public string Profile => Id;
    public string AccountLabel => "BYOK";
    public RequestUserIdentity? UserIdentity => null;
    public StreaikApi? Gateway => RouteApi(SelectedRoute(ChatTarget.Gateway));
    public StreaikApi? Agents => RouteApi(SelectedRoute(ChatTarget.Agents));
    public StreaikApi? AgentDirectory => Routes.AgentDirectoryRoute switch
    {
        InferenceRoute.CloudAgents => _cloudAgents,
#if STREAIK_BUNDLED
        InferenceRoute.LocalAgents => _localAgents,
#endif
        _ => null
    };
    public DirectChatClient Direct { get; }
    public IEnumerable<string> KeyProviders => _keys.Providers;

    public Edition(string dataDirectory, Preferences preferences)
    {
        _keys = new(dataDirectory);
        Direct = new(provider => _keys.TryGet(provider, out var key) ? key : null);
        _preferences = preferences;
    }

    public InferenceRoute SelectedRoute(ChatTarget target) => Routes.Select(Bundled,
        (target == ChatTarget.Agents ? _preferences.PreferCloudAgents : _preferences.PreferCloudGateway)
            ?? (_preferences.BundleRuntime == BundleRuntimeSource.Hosted), target);

    public Uri? RouteUrl(InferenceRoute route) => route switch
    {
        InferenceRoute.CloudGateway => HostedGateway,
        InferenceRoute.CloudAgents => HostedAgentBackend,
#if STREAIK_BUNDLED
        InferenceRoute.LocalGateway => _runtimes.GatewayUrl,
        InferenceRoute.LocalAgents => _runtimes.AgentsUrl,
#endif
        _ => null
    };

    public StreaikApi? RouteApi(InferenceRoute route) => !Routes.Has(route) ? null : route switch
    {
        InferenceRoute.CloudGateway => _cloudGateway,
        InferenceRoute.CloudAgents => _cloudAgents,
#if STREAIK_BUNDLED
        InferenceRoute.LocalGateway => _localGateway,
        InferenceRoute.LocalAgents => _localAgents,
#endif
        _ => null
    };

#if STREAIK_BUNDLED
    public async Task StartAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ConnectHosted();
        _localGateway = _localAgents = null;
        var routes = Routes;
        if (routes.Has(InferenceRoute.LocalGateway))
        {
            var startAgents = routes.Has(InferenceRoute.LocalAgents) || routes.AgentDirectoryRoute == InferenceRoute.LocalAgents;
            var (gateway, agents) = await _runtimes.StartAsync(token, startAgents: startAgents);
            _localGateway = CreateApi(_runtimes.Client, gateway, false, videoGatewayScope: "bundled");
            if (agents is not null) _localAgents = CreateApi(_runtimes.Client, agents, true);
        }
        else _runtimes.Stop();
    }
#else
    public Task StartAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ConnectHosted();
        return Task.CompletedTask;
    }
#endif

    private void ConnectHosted()
    {
        _cloudGateway = _cloudAgents = null;
        if (_http is null || !_keys.Providers.Any()) return;
        var routes = Routes;
        if (routes.Has(InferenceRoute.CloudGateway) && HostedGateway is { } gateway) _cloudGateway = CreateApi(_http, gateway, false);
        if (routes.AgentDirectoryRoute == InferenceRoute.CloudAgents && HostedAgentBackend is { } agents) _cloudAgents = CreateApi(_http, agents, true);
    }

    private static Uri? ReadEndpoint(string key) => typeof(Edition).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(attribute => attribute.Key == key)?.Value is { } value ? new Uri(value, UriKind.Absolute) : null;

    private StreaikApi CreateApi(HttpClient http, Uri endpoint, bool agents, string? videoGatewayScope = null) =>
        new(http, endpoint, (request, access, _) => AddKeys(request, access, agents), videoGatewayScope,
            openAIRealtimeKey: agents ? null : () => _keys.TryGet("openai", out var key) ? key : null);

    public void Dispose()
    {
        Direct.Dispose();
#if STREAIK_BUNDLED
        _runtimes.Dispose();
#endif
        _http?.Dispose();
    }

    public void SetKey(string provider, string? secret, Dictionary<string, string>? settings = null) => _keys.Set(provider, secret, settings);
    internal IReadOnlyDictionary<string, string>? KeySettings(string provider) => _keys.GetSettings(provider);

    private ValueTask AddKeys(HttpRequestMessage request, ApiAccess access, bool agents)
    {
        var ids = access.Operation == ApiOperation.Catalog ? _keys.Providers.ToArray()
            : access.Operation is ApiOperation.Skill or ApiOperation.Decision or ApiOperation.Video or ApiOperation.Speech or ApiOperation.Transcription && access.Provider is { } providerId ? [providerId]
            : agents ? access.Item?.Providers ?? []
            : access.Item?.Id.Split('/', 2) is { Length: 2 } model ? [model[0]] : [];
        if (agents && access.Operation == ApiOperation.Catalog)
        {
            request.Headers.TryAddWithoutValidation("X-Provider-Filter", string.Join(',', ids.Where(_keys.IsGatewayReady)));
            return ValueTask.CompletedTask;
        }
        if (access.CandidateProviders is { } candidates)
        {
            if (access.Provider is not { } selector || !_keys.IsGatewayReady(selector))
                throw new ClientFailure("Add a provider key in Settings → API keys for the Decisions model.");
            ids = ids.Concat(candidates).ToArray();
        }
        var sent = false;
        foreach (var provider in ids.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            sent |= _keys.AddHeaders(request, provider);
        }
        if (!sent && access.Operation != ApiOperation.Catalog)
            throw new ClientFailure("Complete the provider's API key and required fields in Settings → API keys.");
        if (!agents)
            foreach (var provider in (access.SkillProviders ?? []).Concat(access.SearchProviders ?? [])
                .Concat(access.DiscoverSkills ? _keys.Providers : []).Distinct(StringComparer.OrdinalIgnoreCase))
                _keys.AddHeaders(request, provider);
        return ValueTask.CompletedTask;
    }
}

[SupportedOSPlatform("windows")]
internal sealed class ProviderKeys(string directory)
{
    private sealed record Credential(string Key, Dictionary<string, string>? Settings = null);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private string PathName => Path.Combine(directory, "provider-keys.dpapi");
    public IEnumerable<string> Providers => Read().Keys.Order();

    public bool TryGet(string provider, out string? key)
    {
        key = Find(provider)?.Key;
        return key is not null;
    }

    public IReadOnlyDictionary<string, string>? GetSettings(string provider) => Find(provider)?.Settings;
    private Credential? Find(string provider) => Read().GetValueOrDefault(provider.ToLowerInvariant());

    public bool IsGatewayReady(string provider) => IsComplete(Find(provider), ProviderDirectory.Find(provider)?.Headers);

    private static bool IsComplete(Credential? credential, IReadOnlyDictionary<string, string>? fields) =>
        credential is not null && (fields is null || fields.Keys.All(field =>
            credential.Settings?.GetValueOrDefault(field) is { } value && ValidSetting(value)));

    public bool AddHeaders(HttpRequestMessage request, string provider)
    {
        var prefix = $"X-{provider.ToLowerInvariant()}-";
        if (request.Headers.Contains(prefix + "Key")) return false;
        var credential = Find(provider);
        var fields = ProviderDirectory.Find(provider)?.Headers;
        if (credential is null || !IsComplete(credential, fields)) return false;
        request.Headers.Add(prefix + "Key", credential.Key);
        if (fields is not null)
            foreach (var field in fields.Keys) request.Headers.Add(prefix + field, credential.Settings![field]);
        return true;
    }

    internal static bool IsValidProviderId(string id) => id.Length is >= 1 and <= 80
        && char.IsAsciiLetterOrDigit(id[0]) && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    internal static bool ValidSetting(string value) => value.Length is > 0 and <= 256 && value == value.Trim()
        && value.All(c => c is >= ' ' and <= '~' && c != ',');

    public void Set(string provider, string? key, Dictionary<string, string>? settings = null)
    {
        provider = provider.Trim().ToLowerInvariant();
        if (!IsValidProviderId(provider))
            throw new ClientFailure("Enter a Streaik provider ID, such as openai or anthropic.");
        if (key is not null && (key.Length is 0 or > 8192 || key.Any(c => c <= ' ' || c >= '\x7f' || c == ',')))
            throw new ClientFailure("Enter a key without spaces, control characters or commas.");
        if (key is not null && settings is not null && !IsComplete(new(key, settings), ProviderDirectory.Find(provider)?.Headers))
            throw new ClientFailure("Enter a value for each required provider field without commas.");

        var keys = Read();
        if (key is null) keys.Remove(provider);
        else keys[provider] = new(key, settings ?? keys.GetValueOrDefault(provider)?.Settings);
        Directory.CreateDirectory(directory);
        var temporary = PathName + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var plain = JsonSerializer.SerializeToUtf8Bytes(keys.ToDictionary(pair => pair.Key,
            pair => pair.Value.Settings is { Count: > 0 } ? (object)pair.Value : pair.Value.Key), Json);
        try
        {
            var encrypted = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
            File.WriteAllBytes(temporary, encrypted);
            File.Move(temporary, PathName, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            File.Delete(temporary);
        }
    }

    private Dictionary<string, Credential> Read()
    {
        if (!File.Exists(PathName)) return [];
        byte[] plain;
        try { plain = ProtectedData.Unprotect(File.ReadAllBytes(PathName), null, DataProtectionScope.CurrentUser); }
        catch (CryptographicException) { throw new ClientFailure("Windows could not unlock this user's stored provider keys."); }
        try
        {
            var values = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(plain) ?? [];
            return values.ToDictionary(pair => pair.Key, pair => pair.Value.ValueKind == JsonValueKind.String
                ? new Credential(pair.Value.GetString()!) : pair.Value.Deserialize<Credential>(Json) ?? throw new JsonException("Invalid provider credential."));
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
}

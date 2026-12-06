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
#if STREAIK_BUNDLED
    private readonly RuntimePair _runtimes = new();
    private readonly Preferences _preferences;
    internal BundleRuntimeSource RuntimeSource => _preferences.ResolveBundleRuntime(HasHostedEndpoints);
    internal bool OffersGateway => RuntimeSource == BundleRuntimeSource.Local || RuntimeSource == BundleRuntimeSource.Hosted && HostedGateway is not null;
    internal bool OffersAgents => RuntimeSource == BundleRuntimeSource.Local || RuntimeSource == BundleRuntimeSource.Hosted && HostedAgentBackend is not null;
#else
    internal bool OffersGateway => HostedGateway is not null;
    internal bool OffersAgents => HostedAgentBackend is not null;
#endif
    private readonly ProviderKeys _keys;
    public string Profile => Id;
    public string AccountLabel => "BYOK";
    public RequestUserIdentity? UserIdentity => null;
    public StreaikApi? Gateway { get; private set; }
    public StreaikApi? Agents { get; private set; }
    public DirectChatClient Direct { get; }
    public IEnumerable<string> KeyProviders => _keys.Providers;

    public Edition(string dataDirectory, Preferences preferences)
    {
        _keys = new(dataDirectory);
        Direct = new(provider => _keys.TryGet(provider, out var key) ? key : null);
#if STREAIK_BUNDLED
        _preferences = preferences;
#endif
    }

#if STREAIK_BUNDLED
    public async Task StartAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Gateway = Agents = null;
        // Resolve the connection source once. Never start a local service to fill a gap in Hosted.
        var source = RuntimeSource;
        if (source == BundleRuntimeSource.Local)
        {
            var (gateway, agents) = await _runtimes.StartAsync(token);
            Gateway = CreateApi(_runtimes.Client, gateway, false, videoGatewayScope: "bundled");
            Agents = CreateApi(_runtimes.Client, agents, true);
        }
        else
        {
            _runtimes.Stop();
            if (source == BundleRuntimeSource.Hosted) ConnectHosted();
        }
    }
#else
    public Task StartAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Gateway = Agents = null;
        ConnectHosted();
        return Task.CompletedTask;
    }
#endif

    private void ConnectHosted()
    {
        if (_http is null || !_keys.Providers.Any()) return;
        if (HostedGateway is { } gateway) Gateway = CreateApi(_http, gateway, false);
        if (HostedAgentBackend is { } agents) Agents = CreateApi(_http, agents, true);
    }

    private static Uri? ReadEndpoint(string key) => typeof(Edition).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(attribute => attribute.Key == key)?.Value is { } value ? new Uri(value, UriKind.Absolute) : null;

    private StreaikApi CreateApi(HttpClient http, Uri endpoint, bool agents, string? videoGatewayScope = null) =>
        new(http, endpoint, (request, access, _) => AddKeys(request, access, agents), videoGatewayScope);

    public void Dispose()
    {
        Direct.Dispose();
#if STREAIK_BUNDLED
        _runtimes.Dispose();
#endif
        _http?.Dispose();
    }

    public void SetKey(string provider, string? secret) => _keys.Set(provider, secret);

    private ValueTask AddKeys(HttpRequestMessage request, ApiAccess access, bool agents)
    {
        var ids = access.Operation == ApiOperation.Catalog ? _keys.Providers.ToArray()
            : access.Operation is ApiOperation.Skill or ApiOperation.Decision or ApiOperation.Video && access.Provider is { } providerId ? [providerId]
            : agents ? access.Item?.Providers ?? []
            : access.Item?.Id.Split('/', 2) is { Length: 2 } model ? [model[0]] : [];
        if (agents && access.Operation == ApiOperation.Catalog)
        {
            request.Headers.TryAddWithoutValidation("X-Provider-Filter", string.Join(',', ids));
            return ValueTask.CompletedTask;
        }
        if (access.CandidateProviders is { } candidates)
        {
            if (access.Provider is not { } selector || !_keys.TryGet(selector, out _))
                throw new ClientFailure("Add a provider key in Settings → API keys for the Decisions model.");
            ids = ids.Concat(candidates).ToArray();
        }
        var sent = false;
        foreach (var provider in ids.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!_keys.TryGet(provider, out var key)) continue;
            request.Headers.Add($"X-{provider.ToLowerInvariant()}-Key", key);
            sent = true;
        }
        if (!sent && access.Operation != ApiOperation.Catalog)
            throw new ClientFailure("Add a provider key in Settings → API keys for the selected model or agent.");
        if (!agents && access.SkillProviders is { } skillProviders)
            foreach (var provider in skillProviders)
            {
                var header = $"X-{provider.ToLowerInvariant()}-Key";
                if (!request.Headers.Contains(header) && _keys.TryGet(provider, out var key)) request.Headers.Add(header, key);
            }
        return ValueTask.CompletedTask;
    }
}

[SupportedOSPlatform("windows")]
internal sealed class ProviderKeys(string directory)
{
    private string PathName => Path.Combine(directory, "provider-keys.dpapi");
    public IEnumerable<string> Providers => Read().Keys.Order();

    public bool TryGet(string provider, out string? key) => Read().TryGetValue(provider.ToLowerInvariant(), out key);

    internal static bool IsValidProviderId(string id) => id.Length is >= 1 and <= 80
        && char.IsAsciiLetterOrDigit(id[0]) && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    public void Set(string provider, string? key)
    {
        provider = provider.Trim().ToLowerInvariant();
        if (!IsValidProviderId(provider))
            throw new ClientFailure("Enter a Streaik provider ID, such as openai or anthropic.");
        if (key is not null && (key.Length is 0 or > 8192 || key.Any(c => c <= ' ' || c >= '\x7f' || c == ',')))
            throw new ClientFailure("Enter a key without spaces, control characters or commas.");

        var keys = Read();
        if (key is null) keys.Remove(provider); else keys[provider] = key;
        Directory.CreateDirectory(directory);
        var temporary = PathName + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var plain = JsonSerializer.SerializeToUtf8Bytes(keys);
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

    private Dictionary<string, string> Read()
    {
        if (!File.Exists(PathName)) return [];
        byte[] plain;
        try { plain = ProtectedData.Unprotect(File.ReadAllBytes(PathName), null, DataProtectionScope.CurrentUser); }
        catch (CryptographicException) { throw new ClientFailure("Windows could not unlock this user's stored provider keys."); }
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(plain) ?? []; }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
}

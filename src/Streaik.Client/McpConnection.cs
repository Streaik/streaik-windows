using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using static Streaik.Client.McpCatalog;

namespace Streaik.Client;

/// <summary>Checks the MCP handshake without enumerating or invoking tools, prompts, or resources.</summary>
public static class McpConnection
{
    private const string Revision = "2026-07-28";
    private const int ResponseLimit = 256 * 1024;

    public static async Task CheckAsync(HttpClient http, McpServer server, Func<CancellationToken, Task<string>>? acquireBearer, CancellationToken token)
    {
        var endpoint = Endpoint(server.Remote.Endpoint) ?? throw new ClientFailure("Enter a valid MCP server URL.");
        var managed = server.UseAppAccount && acquireBearer is not null && AcceptsManagedBearer(server.Remote.Headers)
            && server.Values.Count == 0 && server.ExtraHeaders.Length == 0;
        if (server.Remote.RequiresEntra && !managed) throw new ClientFailure("Microsoft sign-in or MCP configuration is required.");
        var headers = managed ? new Dictionary<string, string>() : ResolveHeaders(server);
        string? bearer = null;
        if (await ProbeAsync(modern: true)) return;
        if (!await ProbeAsync(modern: false)) throw new ClientFailure("Invalid or unsupported MCP initialization response.");

        async Task<bool> ProbeAsync(bool modern)
        {
            using var initial = await SendAsync(modern);
            if (!managed || bearer is not null || initial.StatusCode != HttpStatusCode.Unauthorized
                || !initial.Headers.WwwAuthenticate.Any(challenge => challenge.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase)))
                return await CompleteAsync(initial, modern);
            initial.Dispose();
            bearer = await acquireBearer!(token);
            using var retry = await SendAsync(modern);
            return await CompleteAsync(retry, modern);
        }

        async Task<HttpResponseMessage> SendAsync(bool modern)
        {
            using var request = Request(HttpMethod.Post);
            request.Headers.Accept.ParseAdd("application/json, text/event-stream");
            var client = new { name = "Streaik Windows", version = "1.0.0" };
            if (modern)
            {
                request.Headers.Add("Mcp-Protocol-Version", Revision);
                request.Headers.Add("Mcp-Method", "server/discover");
                request.Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "server/discover", @params = new
                {
                    _meta = new Dictionary<string, object> { ["io.modelcontextprotocol/protocolVersion"] = Revision,
                        ["io.modelcontextprotocol/clientCapabilities"] = new { }, ["io.modelcontextprotocol/clientInfo"] = client }
                } });
            }
            else request.Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "initialize",
                @params = new { protocolVersion = "2025-11-25", capabilities = new { }, clientInfo = client } });
            return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        }

        HttpRequestMessage Request(HttpMethod method)
        {
            token.ThrowIfCancellationRequested();
            var request = new HttpRequestMessage(method, endpoint);
            foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
            if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            return request;
        }

        async Task<bool> CompleteAsync(HttpResponseMessage response, bool modern)
        {
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new ClientFailure("The MCP server did not accept the credentials.");
            if (modern && response.StatusCode == HttpStatusCode.BadRequest) return false;
            if (!response.IsSuccessStatusCode) throw new ClientFailure("Could not connect to the MCP server.");
            string revision;
            if (response.Content.Headers.ContentType?.MediaType is "text/event-stream") revision = await ReadEventAsync(response.Content, modern, token);
            else
            {
                using var json = await ReadJsonAsync(response.Content, ResponseLimit, token);
                revision = ProbeVersion(json.RootElement, modern) ?? throw new ClientFailure("Invalid MCP initialization response.");
            }
            if (revision.Length == 0) return false;
            // This is only a probe. Release a stateful session without opening a channel for server-initiated messages.
            if (!modern && response.Headers.TryGetValues("Mcp-Session-Id", out var ids) && ids.Take(2).ToArray() is [var id] &&
                id.Length is > 0 and <= 1024 && id.All(c => c is >= '!' and <= '~'))
            {
                response.Dispose();
                using var close = Request(HttpMethod.Delete);
                close.Headers.Add("Mcp-Session-Id", id);
                close.Headers.Add("MCP-Protocol-Version", revision);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(2));
                try { using var ignored = await http.SendAsync(close, HttpCompletionOption.ResponseHeadersRead, timeout.Token); }
                catch (HttpRequestException) { }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            }
            return true;
        }
    }

    private static string? ProbeVersion(JsonElement json, bool modern)
    {
        if (Get(json, "id") is not { ValueKind: JsonValueKind.Number } id || !id.TryGetInt32(out int n) || n != 1) return null;
        var result = Get(json, "result");
        var error = Get(json, "error");
        if (modern && Get(error, "code") is { ValueKind: JsonValueKind.Number } code && code.TryGetInt32(out int unsupported)
            && unsupported is -32600 or -32601) return "";
        var version = modern ? Revision : String(result, "protocolVersion", 32);
        var info = modern ? Get(Get(result, "_meta"), "io.modelcontextprotocol/serverInfo") : Get(result, "serverInfo");
        if (String(json, "jsonrpc") != "2.0" || error.ValueKind != JsonValueKind.Undefined || info.ValueKind != JsonValueKind.Object
            || Get(result, "capabilities").ValueKind != JsonValueKind.Object || version is not (Revision or "2025-11-25" or "2025-06-18" or "2025-03-26"))
            throw new ClientFailure("Invalid or unsupported MCP initialization response.");
        return version;
    }

    private static async Task<string> ReadEventAsync(HttpContent content, bool modern, CancellationToken token)
    {
        using var reader = new StreamReader(await content.ReadAsStreamAsync(token));
        var buffer = new char[4096];
        var line = new StringBuilder();
        var data = new StringBuilder();
        int total = 0;
        var afterCr = false;
        while (await reader.ReadAsync(buffer, token) is var n && n > 0 && (total += n) <= ResponseLimit)
            for (int i = 0; i < n; i++)
            {
                var c = buffer[i];
                var sameLine = c == '\n' && afterCr;
                afterCr = c == '\r';
                if (sameLine) continue;
                if (c is not ('\r' or '\n')) { line.Append(c); continue; }
                if (line.Length == 0 && data.Length != 0)
                {
                    using var json = JsonDocument.Parse(data.ToString());
                    if (ProbeVersion(json.RootElement, modern) is { } version) return version;
                    data.Clear();
                }
                else if (line.ToString() is var field && field.StartsWith("data:", StringComparison.Ordinal))
                    data.AppendLine(field[5..].TrimStart(' '));
                line.Clear();
            }
        throw new ClientFailure("Invalid MCP initialization response.");
    }
}

/// <summary>Entra token exchange for a deployment-configured Streaik MCP runtime.</summary>
public static class McpEntra
{
    private const string Grant = "urn:ietf:params:oauth:grant-type:token-exchange";
    private const string TokenType = "urn:ietf:params:oauth:token-type:access_token";
    private static readonly Regex ServerId = new(@"\A[a-z0-9]+(?:[-_.][a-z0-9]+)*\z");
    private static readonly Regex Profile = new(@"\A[a-z0-9][a-z0-9-]{0,39}\z");

    public static bool ValidProfile(string value) => Profile.IsMatch(value);

    public static bool IsRuntimeEndpoint(Uri root, Uri endpoint)
    {
        if (root.Scheme != "https" || endpoint.Scheme != "https" || root.Host != endpoint.Host || root.Port != endpoint.Port
            || !root.AbsolutePath.EndsWith('/') || !endpoint.AbsolutePath.StartsWith(root.AbsolutePath, StringComparison.Ordinal)
            || Endpoint(endpoint.AbsoluteUri)?.AbsoluteUri != endpoint.AbsoluteUri) return false;
        var id = endpoint.AbsolutePath[root.AbsolutePath.Length..];
        return id.Length is > 0 and <= 80 && ServerId.IsMatch(id) && id is not ("custom" or "oauth" or "v0.1");
    }

    public static async Task<string> ExchangeAsync(HttpClient http, Uri root, Uri endpoint, Guid clientId,
        IReadOnlyDictionary<string, string> scopes, Func<string, CancellationToken, Task<string>> acquireSubject, CancellationToken token) =>
        (await ResolveBearerAsync(http, root, endpoint, clientId, scopes, acquireSubject, allowPublic: false, token))!;

    public static async Task<string?> ResolveBearerAsync(HttpClient http, Uri root, Uri endpoint, Guid clientId,
        IReadOnlyDictionary<string, string> scopes, Func<string, CancellationToken, Task<string>> acquireSubject, bool allowPublic, CancellationToken token)
    {
        if (!IsRuntimeEndpoint(root, endpoint)) throw new ClientFailure("The MCP endpoint is outside the configured Entra host.");
        var origin = root.GetLeftPart(UriPartial.Authority);
        var issuerBase = new Uri(root, "oauth/").AbsoluteUri;
        using var resource = await RequestAsync(HttpMethod.Get, origin + "/.well-known/oauth-protected-resource" + endpoint.AbsolutePath, null, allowPublic);
        if (resource is null) return null;
        var body = resource.RootElement;
        if (String(body, "resource") != endpoint.AbsoluteUri || Array(body, "authorization_servers").ToArray() is not [var authority]
            || String(authority) is not { } issuer || !issuer.StartsWith(issuerBase, StringComparison.Ordinal))
            throw new ClientFailure("Unexpected MCP protected-resource metadata.");
        var profile = issuer[issuerBase.Length..];
        if (!ValidProfile(profile) || !scopes.TryGetValue(profile, out var scope) || !Array(body, "scopes_supported").Any(value => String(value) == scope))
            throw new ClientFailure("No trusted Entra scope is configured for this MCP server.");
        var tokenEndpoint = issuer + "/token";
        using var metadata = await RequestAsync(HttpMethod.Get, origin + "/.well-known/oauth-authorization-server" + new Uri(issuer).AbsolutePath, null);
        var authorization = metadata!.RootElement;
        if (String(authorization, "issuer") != issuer || String(authorization, "token_endpoint") != tokenEndpoint
            || !Array(authorization, "grant_types_supported").Any(value => String(value) == Grant))
            throw new ClientFailure("Unexpected MCP authorization server metadata.");
        var subject = await acquireSubject(scope, token);
        using var result = await RequestAsync(HttpMethod.Post, tokenEndpoint, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = Grant, ["subject_token_type"] = TokenType, ["subject_token"] = subject,
            ["resource"] = endpoint.AbsoluteUri, ["client_id"] = clientId.ToString()
        }));
        var reply = result!.RootElement;
        if (String(reply, "token_type") != "Bearer" || String(reply, "issued_token_type") != TokenType
            || String(reply, "access_token", 24000) is not { } bearer || !Regex.IsMatch(bearer, @"\Amcp1\.[A-Za-z0-9_-]+\z")
            || Get(reply, "expires_in") is not { ValueKind: JsonValueKind.Number } expiry || !expiry.TryGetDouble(out var seconds)
            || !double.IsFinite(seconds) || seconds <= 0)
            throw new ClientFailure("Invalid MCP access token response.");
        return bearer;

        async Task<JsonDocument?> RequestAsync(HttpMethod method, string url, HttpContent? content, bool allowNotFound = false)
        {
            using var request = new HttpRequestMessage(method, url) { Content = content };
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode) throw new ClientFailure("Could not authenticate the MCP connection.");
            return await ReadJsonAsync(response.Content, 64 * 1024, token);
        }
    }
}

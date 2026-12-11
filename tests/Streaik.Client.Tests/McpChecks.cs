using System.Net;
using System.Net.Http.Headers;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Streaik.Client;
using Streaik.Windows;

internal static class McpChecks
{
    private const string Endpoint = "https://mcp.example.test/team/mcp/calendar";
    private const string Discovery = """{"jsonrpc":"2.0","id":1,"result":{"capabilities":{},"_meta":{"io.modelcontextprotocol/serverInfo":{"name":"fixture","version":"1"}}}}""";
    private const string Initialize = """{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":"2025-11-25","capabilities":{},"serverInfo":{"name":"fixture","version":"1"}}}""";
    private const string Scope = "api://example-mcp/access_as_user";
    private const string Issuer = "https://mcp.example.test/team/mcp/oauth/default";
    private const string Grant = "urn:ietf:params:oauth:grant-type:token-exchange";
    private const string TokenType = "urn:ietf:params:oauth:token-type:access_token";

    public static async Task RunAsync(CancellationToken token)
    {
        foreach (var url in new[] { "http://example.test/mcp", "https://name@example.test/mcp", "https://example.test/%2e/mcp",
            "https://example.test/a/../mcp", "https://example.test/mcp?key=secret", "https://example.test/mcp#x" })
            Assert(McpCatalog.Endpoint(url) is null, $"rejected URL: {url}");
        Assert(McpCatalog.Endpoint("http://localhost:8000/mcp") is not null && McpCatalog.Endpoint("http://[::1]:8000/mcp") is not null, "loopback URLs");

        using var registry = new HttpClient(new Handler((request, _) =>
        {
            Assert(request.RequestUri?.Query == "?version=latest&cursor=page%2B2%2F%3F" && request.Headers.Authorization is null, "registry cursor without auth");
            return Task.FromResult(Json("""
                {"metadata":{"nextCursor":"last"},"servers":[{"server":{
                "name":"example/mcp","title":"Example MCP","version":"1.0","remotes":[
                {"type":"sse","url":"https://mcp.example.test/sse"},
                {"type":"streamable-http","url":"https://mcp.example.test/team/mcp/calendar","headers":[
                {"name":"Authorization","isRequired":true,"isSecret":true,"value":"Bearer {access_token}",
                "variables":{"access_token":{"isRequired":true,"isSecret":true}}}]},
                {"type":"streamable-http","url":"https://mcp.example.test/bad","headers":[{"name":"Host","value":"bad"}]}],
                "_meta":{"net.streaik/entra-protected-remotes":["https://mcp.example.test/team/mcp/calendar"]}}}]}
                """));
        }));
        var page = await McpCatalog.ReadAsync(registry, new("https://registry.example.test/v0.1/servers?version=latest"), "page+2/?", token);
        var remote = page.Servers.Single().Remotes.Single();
        Assert(page.NextCursor == "last" && remote.RequiresEntra && remote.Endpoint == Endpoint && McpCatalog.AcceptsManagedBearer(remote.Headers), "registry remote and Entra declaration");
        var installed = Server(remote);
        Reject(() => McpCatalog.ResolveHeaders(installed), "required template value");
        Assert(McpCatalog.ResolveHeaders(installed with { Values = new() { ["authorization:access_token"] = "secret-value" } })["Authorization"]
            == "Bearer secret-value", "required secret template resolution");
        using var input = JsonDocument.Parse("""
            [{"name":"X-Api-Key","isRequired":true,"value":"never-store-this","default":"never-store-this"},
            {"name":"X-Region","choices":["eu","us"],"default":"eu"}]
            """);
        var declarations = McpCatalog.Declarations(input.RootElement)!;
        Assert(declarations[0].Input.Secret && declarations[0].Value is null && declarations[0].Input.Default is null, "secret registry samples discarded");
        var manual = Server(new(Endpoint, declarations)) with { Values = new() { ["x-api-key"] = "masked-input" } };
        Assert(McpCatalog.ResolveHeaders(manual)["X-Region"] == "eu", "nonsecret default");
        Reject(() => McpCatalog.ResolveHeaders(manual with { ExtraHeaders = [new("x-api-key", "dup")] }), "case-insensitive duplicate");
        Reject(() => McpCatalog.ResolveHeaders(manual with { ExtraHeaders = [new("Cookie", "one")] }), "reserved header");
        Reject(() => McpCatalog.ResolveHeaders(manual with { ExtraHeaders = [new("X-Custom", "a\r\nb")] }), "invalid header value");
        Reject(() => McpCatalog.ResolveHeaders(manual with { Values = new() { ["x-api-key"] = "masked-input", ["x-region"] = "unknown" } }), "declared choices");
        if (OperatingSystem.IsWindows()) CheckLibrary(manual);

        int attempts = 0, acquired = 0;
        using var protectedHost = new HttpClient(new Handler(async (request, ct) =>
        {
            Assert(request.RequestUri?.AbsoluteUri == Endpoint && request.Headers.GetValues("Mcp-Protocol-Version").Single() == "2026-07-28"
                && request.Headers.GetValues("Mcp-Method").Single() == "server/discover", "Streaik wire protocol");
            using var call = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Assert(call.RootElement.GetProperty("method").GetString() == "server/discover", "connection checks never request tools");
            if (++attempts == 1)
            {
                Assert(request.Headers.Authorization is null, "probe before bearer release");
                return Challenge();
            }
            Assert(request.Headers.Authorization?.Parameter == "mcp1.test", "bearer on the challenged MCP endpoint only");
            return Json(Discovery);
        }));
        await McpConnection.CheckAsync(protectedHost, installed, _ => { acquired++; return Task.FromResult("mcp1.test"); }, token);
        Assert(attempts == 2 && acquired == 1, "protected connection succeeded after one challenge");

        using var anonymous = new HttpClient(new Handler((request, _) =>
        {
            Assert(request.Headers.Authorization is null, "public connection stays anonymous");
            return Task.FromResult(Json(Discovery));
        }));
        await McpConnection.CheckAsync(anonymous, Server(new(Endpoint, [])), _ => throw new InvalidOperationException("Unexpected token request"), token);
        using var changedAccount = new HttpClient(new Handler((request, _) => { Assert(request.Headers.Authorization is null, "no stale token"); return Task.FromResult(Challenge()); }));
        await RejectAsync(() => McpConnection.CheckAsync(changedAccount, installed, _ => throw new ClientFailure("Microsoft sign-in changed."), token), "changed account");
        await RejectAsync(() => McpConnection.CheckAsync(changedAccount, installed, null, token), "no credentials for protected metadata outside configured host");

        int legacyCalls = 0;
        using var legacy = new HttpClient(new Handler(async (request, ct) =>
        {
            Assert(request.Headers.GetValues("X-Api-Key").Single() == "masked-input", "manual credentials on the selected endpoint");
            switch (++legacyCalls)
            {
                case 1: return Json("""{"jsonrpc":"2.0","id":1,"error":{"code":-32601,"message":"Method not found"}}""");
                case 2:
                    Assert((await request.Content!.ReadAsStringAsync(ct)).Contains("\"method\":\"initialize\""), "legacy initialize fallback");
                    var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"event: message\r\ndata: {Initialize}\r\n\r\n", Encoding.UTF8, "text/event-stream") };
                    response.Headers.Add("Mcp-Session-Id", "local-session");
                    return response;
                default:
                    Assert(request.Method == HttpMethod.Delete && request.Headers.GetValues("Mcp-Session-Id").Single() == "local-session", "legacy session tear-down");
                    return new(HttpStatusCode.NoContent);
            }
        }));
        await McpConnection.CheckAsync(legacy, manual, null, token);
        Assert(legacyCalls == 3, "legacy connection check complete");
        await CheckExchangeAsync(token);
    }

    private static async Task CheckExchangeAsync(CancellationToken token)
    {
        var root = new Uri("https://mcp.example.test/team/mcp/");
        var scopes = new Dictionary<string, string> { ["default"] = Scope };
        var id = Guid.NewGuid();
        var calls = 0;
        using var http = new HttpClient(new Handler(async (request, ct) =>
        {
            Assert(request.RequestUri?.Host == "mcp.example.test" && request.Headers.Authorization is null, "exchange stays on the pinned host");
            switch (++calls)
            {
                case 1:
                    Assert(request.RequestUri?.AbsolutePath == "/.well-known/oauth-protected-resource/team/mcp/calendar", "protected resource URL");
                    return Json(JsonSerializer.Serialize(new { resource = Endpoint, authorization_servers = new[] { Issuer }, scopes_supported = new[] { Scope } }));
                case 2:
                    Assert(request.RequestUri?.AbsolutePath == "/.well-known/oauth-authorization-server/team/mcp/oauth/default", "OAuth metadata URL");
                    return Json(JsonSerializer.Serialize(new { issuer = Issuer, token_endpoint = Issuer + "/token", grant_types_supported = new[] { Grant } }));
                default:
                    Assert(request.RequestUri?.AbsoluteUri == Issuer + "/token" && request.Method == HttpMethod.Post, "exact token exchange endpoint");
                    var form = await request.Content!.ReadAsStringAsync(ct);
                    Assert(form.Contains("subject_token=entra-fixture") && form.Contains($"client_id={id}") && form.Contains("resource=" + Uri.EscapeDataString(Endpoint)), "resource-bound exchange");
                    return Json(JsonSerializer.Serialize(new { access_token = "mcp1.test", token_type = "Bearer", issued_token_type = TokenType, expires_in = 180 }));
            }
        }));
        Assert(await McpEntra.ExchangeAsync(http, root, new(Endpoint), id, scopes, (scope, _) =>
        { Assert(scope == Scope, "use deployment scope"); return Task.FromResult("entra-fixture"); }, token) == "mcp1.test", "exchanged bearer");
        await RejectAsync(() => McpEntra.ExchangeAsync(http, root, new("https://mcp.example.test/team/mcp-other/calendar"), id, scopes,
            (_, _) => throw new InvalidOperationException("Token obtained outside runtime"), token), "same-origin, untrusted path");
        using var untrustedMetadata = new HttpClient(new Handler((_, _) => Task.FromResult(Json(JsonSerializer.Serialize(new
        { resource = Endpoint, authorization_servers = new[] { "https://untrusted.example.test/oauth/default" }, scopes_supported = new[] { Scope } })))));
        await RejectAsync(() => McpEntra.ExchangeAsync(untrustedMetadata, root, new(Endpoint), id, scopes,
            (_, _) => throw new InvalidOperationException("Untrusted token exchange"), token), "foreign issuer");
        Assert(calls == 3, "no requests beyond trusted exchange");

        using var missingMetadata = new HttpClient(new Handler((request, _) =>
        {
            Assert(request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath == "/.well-known/oauth-protected-resource/team/mcp/calendar",
                "descriptor credential resolution never probes the MCP endpoint");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }));
        Assert(await McpEntra.ResolveBearerAsync(missingMetadata, root, new(Endpoint), id, scopes,
            (_, _) => throw new InvalidOperationException("No credential is needed"), allowPublic: true, token) is null,
            "a headerless public descriptor needs no bearer");
        await RejectAsync(() => McpEntra.ResolveBearerAsync(missingMetadata, root, new(Endpoint), id, scopes,
            (_, _) => throw new InvalidOperationException("Missing protected resource metadata"), allowPublic: false, token),
            "required managed authentication cannot fall back to anonymous");
    }

    [SupportedOSPlatform("windows")]
    private static void CheckLibrary(McpServer manual)
    {
        var folder = Directory.CreateTempSubdirectory("streaik-mcp-test-");
        try
        {
            var library = new McpLibrary(folder.FullName);
            library.Change("account-one", _ => [manual]);
            var encrypted = File.ReadAllBytes(Directory.GetFiles(folder.FullName, "*.bin", SearchOption.AllDirectories).Single());
            Assert(!Encoding.UTF8.GetString(encrypted).Contains("masked-input"), "MCP credential is not plaintext on disk");
            Assert(McpCatalog.ResolveHeaders(library.Read("account-one").Single())["X-Api-Key"] == "masked-input", "credential round-trip");
            Assert(library.Read("account-two").Length == 0, "account-scoped library");
            Reject(() => library.Change("account-one", items => [.. items, manual with { Id = Guid.NewGuid() }]), "duplicate endpoint");
            Assert(library.Change("account-one", _ => []).Length == 0 && library.Read("account-one").Length == 0, "library removal");
        }
        finally { folder.Delete(recursive: true); }
    }

    private static McpServer Server(McpRemote remote) => new(Guid.NewGuid(), "Fixture", remote, null, [], []);
    private static HttpResponseMessage Json(string data) => new(HttpStatusCode.OK) { Content = new StringContent(data, Encoding.UTF8, "application/json") };
    private static HttpResponseMessage Challenge()
    {
        var response = new HttpResponseMessage(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.Add(new AuthenticationHeaderValue("Bearer", "realm=fixture"));
        return response;
    }
    private static void Assert(bool ok, string check) { if (!ok) throw new InvalidOperationException($"MCP: {check}"); }
    private static void Reject(Action action, string check)
    {
        try { action(); } catch (ClientFailure) { return; }
        Assert(false, check);
    }
    private static async Task RejectAsync(Func<Task> action, string check)
    {
        try { await action(); } catch (ClientFailure) { return; }
        Assert(false, check);
    }
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
}

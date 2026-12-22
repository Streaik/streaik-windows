using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Streaik.Tools;
using static Streaik.Client.McpCatalog;

namespace Streaik.Client;

public sealed record McpChatTool(string Name, string? Title, string? Description, JsonElement Schema, JsonElement Annotations, JsonElement? OutputSchema = null);
public sealed record McpChatDiscovery(McpChatTool[] Tools, JsonElement[] Resources, JsonElement[] Templates, bool HasResources, bool Anonymous)
{
    public bool ResourcesDeferred { get; init; }
    public JsonElement[]? ManualResources { get; init; }
    public JsonElement[]? ManualTemplates { get; init; }
    public JsonElement[] Prompts { get; init; } = [];
    public bool HasCompletions { get; init; }
    public McpContextBlock? Context { get; init; }
}

/// <summary>Streamable HTTP MCP. A session is scoped to discovery or one operation, never to a saved chat.</summary>
public sealed class McpChatConnection(HttpClient http, McpServer server, Func<CancellationToken, Task<string>>? acquireBearer = null)
{
    private const string Revision = "2026-07-28";
    private const int Limit = 256 * 1024;
    public const int ArgumentLimit = 1024;
    private static readonly Regex NamePattern = new(@"\A[A-Za-z0-9_-]{1,256}\z");
    private static readonly Regex UriPattern = new(@"\A[A-Za-z][A-Za-z0-9+.-]*:[^\s\x00-\x1f\x7f]*\z");
    private static readonly object Client = new { name = "Streaik Windows", version = "1.0.0" };
    internal TimeProvider Clock { get; init; } = TimeProvider.System;
    public static bool ResourceUri(string? value) => value is { Length: <= 8192 } && UriPattern.IsMatch(value);

    public Task<McpChatDiscovery> DiscoverAsync(CancellationToken token, bool includeResources = true, bool includeManualResources = false) => RunAsync(TimeSpan.FromSeconds(25), async (session, ct) =>
    {
        var tools = await List("tools/list", "tools", "name", entry => String(entry, "name", 256) is { } name && NamePattern.IsMatch(name)
            && Get(entry, "inputSchema").ValueKind == JsonValueKind.Object, session.Tools, optional: session.Resources || session.Prompts);
        var prompts = await List("prompts/list", "prompts", "name", entry => PromptName(String(entry, "name", 512)), session.Prompts, optional: true);
        var listResources = (includeResources || includeManualResources) && session.Resources;
        var resources = await List("resources/list", "resources", "uri", entry => ResourceUri(String(entry, "uri", 8192)), listResources, optional: true);
        var templates = await List("resources/templates/list", "resourceTemplates", "uriTemplate", entry => ResourceUri(String(entry, "uriTemplate", 8192)), listResources, optional: true);
        return new McpChatDiscovery(tools.Select(tool => new McpChatTool(String(tool, "name", 256)!, String(tool, "title", 160),
            String(tool, "description", 4096), Get(tool, "inputSchema"), Get(tool, "annotations"),
            Get(tool, "outputSchema") is { ValueKind: JsonValueKind.Object } output ? output : null)).ToArray(), includeResources ? resources : [],
            includeResources ? templates : [], session.Resources, session.Anonymous)
        {
            ResourcesDeferred = session.Resources && !includeResources, Context = session.Context, Prompts = prompts,
            ManualResources = includeManualResources && !includeResources ? resources : null,
            ManualTemplates = includeManualResources && !includeResources ? templates : null,
            HasCompletions = session.Completions
        };

        async Task<JsonElement[]> List(string method, string field, string key, Func<JsonElement, bool> accept, bool enabled, bool optional = false)
        {
            if (!enabled) return [];
            var entries = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            string? cursor = null;
            for (var i = 0; i < 4 && entries.Count < 64; i++)
            {
                JsonElement page;
                try { page = await session.SendAsync(method, cursor is null ? null : new() { ["cursor"] = cursor }, null, ct); }
                catch (ClientFailure) when (optional) { break; }
                foreach (var entry in Array(page, field))
                {
                    if (accept(entry) && String(entry, key, 8192) is { } id) entries.TryAdd(id, entry);
                    if (entries.Count == 64) break;
                }
                cursor = String(page, "nextCursor", 2048);
                if (string.IsNullOrEmpty(cursor) || !cursors.Add(cursor)) break;
            }
            return entries.Values.ToArray();
        }
    }, token);

    public Task<string> GetPromptAsync(string name, IReadOnlyDictionary<string, string> arguments, CancellationToken token,
        Func<ProviderInputForm, CancellationToken, Task<ProviderInputAnswer>>? elicit = null) => RunAsync(TimeSpan.FromSeconds(45), async (session, ct) =>
    {
        if (!session.Prompts || !PromptName(name)) throw new ClientFailure("Invalid MCP prompt.");
        var parameters = new JsonObject { ["name"] = name, ["arguments"] = JsonSerializer.SerializeToNode(arguments) };
        var result = await SendWithFormsAsync(session, "prompts/get", name, parameters, elicit, null, ct);
        var text = string.Join("\n\n", Array(result, "messages").Select(message => Get(message, "content")).Select(content =>
            String(content, "type", 32) switch
            {
                "text" => Get(content, "text"),
                "resource" => Get(Get(content, "resource"), "text"),
                _ => default
            }).Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString()));
        return text.Length > 128 * 1024 ? text[..(128 * 1024)] : text;
    }, token, elicit);

    public Task<string[]> CompleteAsync(bool prompt, string reference, string argument, string value,
        IReadOnlyDictionary<string, string> context, CancellationToken token) => RunAsync(TimeSpan.FromSeconds(10), async (session, ct) =>
    {
        if (!session.Completions || !(prompt ? PromptName(reference) : ResourceUri(reference))) return [];
        var parameters = new JsonObject
        {
            ["ref"] = new JsonObject { ["type"] = prompt ? "ref/prompt" : "ref/resource", [prompt ? "name" : "uri"] = reference },
            ["argument"] = new JsonObject { ["name"] = argument, ["value"] = value }
        };
        if (context.Count != 0) parameters["context"] = new JsonObject { ["arguments"] = JsonSerializer.SerializeToNode(context) };
        var result = await session.SendAsync("completion/complete", parameters, null, ct);
        return Array(Get(result, "completion"), "values").Take(100).Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString()!).Where(item => item.Length <= ArgumentLimit && !string.IsNullOrWhiteSpace(item) && !item.Contains('\r') && !item.Contains('\n'))
            .Distinct(StringComparer.Ordinal).ToArray();
    }, token);

    private static bool PromptName(string? name) => name is { Length: > 0 and <= 512 } && !name.Any(char.IsControl);

    public Task<JsonElement> CallAsync(string name, JsonElement input, CancellationToken token,
        Func<ProviderInputForm, CancellationToken, Task<ProviderInputAnswer>>? elicit = null,
        int toolTimeoutMinutes = ChatMcpSettings.DefaultToolTimeoutMinutes, bool resetTimeoutOnProgress = true)
    {
        var timeout = TimeSpan.FromMinutes(Math.Clamp(toolTimeoutMinutes, ChatMcpSettings.MinToolTimeoutMinutes, ChatMcpSettings.MaxToolTimeoutMinutes));
        // Progress can extend an individual request, never the deadline for the whole call (including form input).
        return RunAsync(resetTimeoutOnProgress ? timeout * 2 : timeout,
            (session, ct) => CallToolAsync(session, name, input, elicit, resetTimeoutOnProgress ? timeout : null, ct), token, elicit);
    }

    private static async Task<JsonElement> CallToolAsync(Session session, string name, JsonElement input,
        Func<ProviderInputForm, CancellationToken, Task<ProviderInputAnswer>>? elicit, TimeSpan? idleTimeout, CancellationToken ct)
    {
        if (!session.Tools || !NamePattern.IsMatch(name) || input.ValueKind != JsonValueKind.Object) throw new ClientFailure("Invalid MCP tool call.");
        var parameters = new JsonObject { ["name"] = name, ["arguments"] = JsonNode.Parse(input.GetRawText()) };
        var result = await SendWithFormsAsync(session, "tools/call", name, parameters, elicit, idleTimeout, ct);
        return Project(result, "content", "structuredContent", "isError", "_meta");
    }

    private static async Task<JsonElement> SendWithFormsAsync(Session session, string method, string name, JsonObject parameters,
        Func<ProviderInputForm, CancellationToken, Task<ProviderInputAnswer>>? elicit, TimeSpan? idleTimeout, CancellationToken ct)
    {
        for (var round = 0; ; round++)
        {
            var result = await session.SendAsync(method, (JsonObject)parameters.DeepClone(), name, ct, idleTimeout);
            if (String(result, "resultType", 32) != "input_required") return result;
            if (elicit is null || !session.Stateless || round == 8 || result.GetRawText().Length > 256 * 1024 ||
                Get(result, "inputRequests") is not { ValueKind: JsonValueKind.Object } requests)
                throw new ClientFailure("The MCP server returned an unsupported form request.");
            var forms = new Dictionary<string, ProviderInputForm>(StringComparer.Ordinal);
            foreach (var request in requests.EnumerateObject())
                if (forms.Count == 16 || request.Name.Length is 0 or > 1024 || String(request.Value, "method", 32) != "elicitation/create" ||
                    ProviderInputForm.ParseForm(Get(request.Value, "params")) is not { } form || !forms.TryAdd(request.Name, form))
                    throw new ClientFailure("The MCP server returned an unsupported form request.");
            var state = Get(result, "requestState");
            if (forms.Count == 0 || state.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.String))
                throw new ClientFailure("The MCP server returned an invalid form continuation.");

            var answers = new JsonObject();
            foreach (var (key, form) in forms)
            {
                var answer = await elicit(form, ct);
                ct.ThrowIfCancellationRequested();
                answers[key] = JsonNode.Parse(form.Result(answer).GetRawText());
            }
            if (state.ValueKind == JsonValueKind.String) parameters["requestState"] = state.GetString();
            else parameters.Remove("requestState");
            parameters["inputResponses"] = answers;
        }
    }

    public Task<JsonElement> ReadAsync(string uri, string? cursor, int? limit, CancellationToken token,
        Func<ProviderInputForm, CancellationToken, Task<ProviderInputAnswer>>? elicit = null) => RunAsync(TimeSpan.FromSeconds(45), async (session, ct) =>
    {
        if (!session.Resources || !ResourceUri(uri)) throw new ClientFailure("Invalid MCP resource URI.");
        var parameters = new JsonObject { ["uri"] = uri };
        if (cursor is not null || limit is not null)
        {
            var meta = new JsonObject();
            if (cursor is not null) meta["cursor"] = cursor;
            if (limit is not null) meta["limit"] = limit.Value;
            parameters["_meta"] = meta;
        }
        var result = await SendWithFormsAsync(session, "resources/read", uri, parameters, elicit, null, ct);
        var contents = Array(result, "contents").Select(entry => Project(entry, "uri", "mimeType", "text", "blob")).ToArray();
        var next = String(Get(result, "_meta"), "nextCursor", 4096) ?? Array(result, "contents")
            .Select(entry => String(Get(entry, "_meta"), "nextCursor", 4096)).FirstOrDefault(value => value is not null);
        return next is null ? JsonSerializer.SerializeToElement(new { contents }) : JsonSerializer.SerializeToElement(new { contents, nextCursor = next });
    }, token, elicit);

    private static JsonElement Project(JsonElement value, params string[] fields) => JsonSerializer.SerializeToElement(fields
        .Select(field => (field, value: Get(value, field))).Where(pair => pair.value.ValueKind != JsonValueKind.Undefined)
        .ToDictionary(pair => pair.field, pair => pair.value));

    private async Task<T> RunAsync<T>(TimeSpan timeout, Func<Session, CancellationToken, Task<T>> operation, CancellationToken token,
        Func<ProviderInputForm, CancellationToken, Task<ProviderInputAnswer>>? elicit = null)
    {
        using var deadline = new CancellationTokenSource(timeout, Clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
        var session = new Session(http, server, acquireBearer, elicit, Clock);
        try
        {
            await session.OpenAsync(linked.Token);
            var result = await operation(session, linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new ClientFailure("The MCP request timed out."); }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException) { throw new ClientFailure("The MCP request failed."); }
        finally { await session.CloseAsync(token); }
    }

    private sealed class Session(HttpClient http, McpServer server, Func<CancellationToken, Task<string>>? acquire,
        Func<ProviderInputForm, CancellationToken, Task<ProviderInputAnswer>>? elicit, TimeProvider clock)
    {
        private readonly Uri _endpoint = Endpoint(server.Remote.Endpoint) ?? throw new ClientFailure("Invalid MCP server URL.");
        private Dictionary<string, string> _headers = [];
        private string? _session, _bearer, _version;
        private int _id;
        public bool Tools { get; private set; }
        public bool Resources { get; private set; }
        public bool Prompts { get; private set; }
        public bool Completions { get; private set; }
        public McpContextBlock? Context { get; private set; }
        public bool Anonymous => _headers.Count == 0 && _bearer is null;
        public bool Stateless => _version == Revision;
        private JsonObject ClientCapabilities() => elicit is null ? new() :
            new() { ["elicitation"] = new JsonObject { ["form"] = new JsonObject() } };

        public async Task OpenAsync(CancellationToken token)
        {
            var managed = server.UseAppAccount && acquire is not null && server.Values.Count == 0 && server.ExtraHeaders.Length == 0
                && AcceptsManagedBearer(server.Remote.Headers);
            if (server.Remote.RequiresEntra && !managed) throw new ClientFailure("Microsoft sign-in or MCP configuration is required.");
            if (!managed) _headers = ResolveHeaders(server);
            _version = Revision;
            var response = await DiscoverAsync();
            if (response.StatusCode == HttpStatusCode.Unauthorized && managed && response.Headers.WwwAuthenticate
                .Any(challenge => challenge.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase)))
            {
                response.Dispose();
                _bearer = await acquire!(token);
                response = await DiscoverAsync();
            }
            JsonElement result = default;
            using (response)
            {
                if (response.StatusCode != HttpStatusCode.BadRequest)
                {
                    var body = await ReceiveAsync(response, _id, token);
                    var code = Get(Get(body, "error"), "code");
                    if (code.ValueKind != JsonValueKind.Number || !code.TryGetInt32(out var n) || n is not (-32600 or -32601)) result = Result(body);
                }
            }
            bool legacy = result.ValueKind == JsonValueKind.Undefined;
            if (legacy)
            {
                _version = null;
                using var initial = await SendHttpAsync("initialize", JsonSerializer.SerializeToNode(new
                { protocolVersion = "2025-11-25", capabilities = ClientCapabilities(), clientInfo = Client })!.AsObject(), null, ++_id, token);
                if (initial.StatusCode == HttpStatusCode.Unauthorized && managed && _bearer is null && initial.Headers.WwwAuthenticate
                    .Any(challenge => challenge.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase)))
                {
                    initial.Dispose();
                    _bearer = await acquire!(token);
                    using var retry = await SendHttpAsync("initialize", JsonSerializer.SerializeToNode(new
                        { protocolVersion = "2025-11-25", capabilities = ClientCapabilities(), clientInfo = Client })!.AsObject(), null, ++_id, token);
                    result = await LegacyResultAsync(retry);
                }
                else result = await LegacyResultAsync(initial);
            }
            var caps = Get(result, "capabilities");
            var info = legacy ? Get(result, "serverInfo") : Get(Get(result, "_meta"), "io.modelcontextprotocol/serverInfo");
            if (caps.ValueKind != JsonValueKind.Object || info.ValueKind != JsonValueKind.Object) throw new ClientFailure("Invalid MCP initialization response.");
            var listing = server.Listing;
            Context = new(new(String(info, "name", 160) ?? McpContextBlock.Text(listing?.Name, 160),
                String(info, "title", 160) ?? McpContextBlock.Text(listing?.Title ?? server.Title, 160),
                String(info, "version", 128) ?? McpContextBlock.Text(listing?.Version, 128),
                String(info, "description", 512) ?? McpContextBlock.Text(listing?.Description, 512), McpContextBlock.Url(_endpoint.AbsoluteUri),
                McpContextBlock.Url(String(info, "websiteUrl", 2048)) ?? McpContextBlock.Url(listing?.Website),
                McpContextBlock.Url(listing?.Repository), McpContextBlock.Text(listing?.Name, 160), server.Id.ToString("D")),
                McpContextBlock.Text(Get(result, "instructions") is { ValueKind: JsonValueKind.String } instructions ? instructions.GetString() : null, 4096));
            Tools = Get(caps, "tools").ValueKind == JsonValueKind.Object;
            Resources = Get(caps, "resources").ValueKind == JsonValueKind.Object;
            Prompts = Get(caps, "prompts").ValueKind == JsonValueKind.Object;
            Completions = Get(caps, "completions").ValueKind == JsonValueKind.Object;
            if (legacy)
            {
                using var ready = await SendHttpAsync("notifications/initialized", null, null, null, token);
                if (!ready.IsSuccessStatusCode) throw new ClientFailure("Could not initialize the MCP session.");
            }

            Task<HttpResponseMessage> DiscoverAsync() => SendHttpAsync("server/discover", null, null, ++_id, token);
            async Task<JsonElement> LegacyResultAsync(HttpResponseMessage message)
            {
                var handshake = Result(await ReceiveAsync(message, _id, token));
                _version = String(handshake, "protocolVersion", 32);
                if (_version is not ("2025-11-25" or "2025-06-18" or "2025-03-26")) throw new ClientFailure("Unsupported MCP protocol revision.");
                if (message.Headers.TryGetValues("Mcp-Session-Id", out var ids))
                {
                    if (ids.Take(2).ToArray() is not [var id] || id.Length is < 1 or > 1024 || id.Any(c => c is < '!' or > '~'))
                        throw new ClientFailure("Invalid MCP session identifier.");
                    _session = id;
                }
                return handshake;
            }
        }

        public async Task<JsonElement> SendAsync(string method, JsonObject? parameters, string? name, CancellationToken token, TimeSpan? idleTimeout = null)
        {
            var id = ++_id;
            using var idle = idleTimeout is { } duration ? new CancellationTokenSource(duration, clock) : null;
            using var linked = idle is not null ? CancellationTokenSource.CreateLinkedTokenSource(token, idle.Token) : null;
            if (idle is not null)
            {
                parameters ??= new();
                var meta = parameters["_meta"] as JsonObject ?? new();
                meta["progressToken"] = id;
                if (meta.Parent is null) parameters["_meta"] = meta;
                token = linked!.Token;
            }
            using var response = await SendHttpAsync(method, parameters, name, id, token);
            var body = await ReceiveAsync(response, id, token, allowLegacyForms: method is "tools/call" or "resources/read",
                onProgress: idle is null ? null : () => idle.CancelAfter(idleTimeout!.Value));
            token.ThrowIfCancellationRequested();
            return Result(body);
        }

        private async Task<HttpResponseMessage> SendHttpAsync(string method, JsonObject? parameters, string? name, int? id, CancellationToken token)
        {
            using var request = Request(HttpMethod.Post);
            request.Headers.Accept.ParseAdd("application/json, text/event-stream");
            if (_version == Revision)
            {
                request.Headers.Add("Mcp-Method", method);
                if (name is not null) request.Headers.TryAddWithoutValidation("Mcp-Name", name);
                parameters ??= new();
                var meta = parameters["_meta"] as JsonObject ?? new();
                meta["io.modelcontextprotocol/protocolVersion"] = Revision;
                meta["io.modelcontextprotocol/clientCapabilities"] = ClientCapabilities();
                meta["io.modelcontextprotocol/clientInfo"] = JsonSerializer.SerializeToNode(Client);
                if (meta.Parent is null) parameters["_meta"] = meta;
            }
            var body = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
            if (id.HasValue) body["id"] = id.Value;
            if (parameters is not null) body["params"] = parameters;
            request.Content = JsonContent.Create(body);
            return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        }

        private HttpRequestMessage Request(HttpMethod method)
        {
            var request = new HttpRequestMessage(method, _endpoint);
            foreach (var (name, value) in _headers) request.Headers.TryAddWithoutValidation(name, value);
            if (_bearer is not null) request.Headers.Authorization = new("Bearer", _bearer);
            if (_version is not null) request.Headers.Add("Mcp-Protocol-Version", _version);
            if (_session is not null) request.Headers.Add("Mcp-Session-Id", _session);
            return request;
        }

        public async Task CloseAsync(CancellationToken token)
        {
            if (_session is null) return;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            using var request = Request(HttpMethod.Delete);
            try { using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token); }
            catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException) { }
        }

        private async Task<JsonElement> ReceiveAsync(HttpResponseMessage response, int id, CancellationToken token,
            bool allowLegacyForms = false, Action? onProgress = null)
        {
            if (!response.IsSuccessStatusCode) throw new ClientFailure($"The MCP server rejected the request (HTTP {(int)response.StatusCode}).");
            if (_version == Revision && response.Headers.Contains("Mcp-Session-Id")) throw new ClientFailure("Unexpected MCP session identifier.");
            if (response.Content.Headers.ContentType?.MediaType != "text/event-stream")
            {
                using var document = await ReadJsonAsync(response.Content, Limit, token);
                if (Matches(document.RootElement, id)) return document.RootElement.Clone();
            }
            else
            {
                using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(token));
                var line = new StringBuilder(); var data = new StringBuilder();
                var buffer = new char[4096]; int total = 0, forms = 0; bool cr = false;
                var lastProgress = double.NegativeInfinity;
                while (await reader.ReadAsync(buffer, token) is var count && count > 0 && (total += count) <= Limit)
                    for (int i = 0; i < count; i++)
                    {
                        var c = buffer[i]; bool skip = c == '\n' && cr; cr = c == '\r';
                        if (skip) continue;
                        if (c is not ('\n' or '\r')) { line.Append(c); continue; }
                        if (line.Length == 0 && data.Length != 0)
                        {
                            using var document = JsonDocument.Parse(data.ToString());
                            var message = document.RootElement;
                            if (allowLegacyForms && elicit is not null && _version is "2025-11-25" or "2025-06-18" &&
                                String(message, "method", 32) == "elicitation/create" && Get(message, "id") is { ValueKind: JsonValueKind.String or JsonValueKind.Number } requestId)
                            {
                                if (++forms > 16 || ProviderInputForm.ParseForm(Get(message, "params")) is not { } form)
                                    throw new ClientFailure("The MCP server returned an unsupported form request.");
                                var answer = await elicit(form, token);
                                token.ThrowIfCancellationRequested();
                                using var reply = Request(HttpMethod.Post);
                                reply.Headers.Accept.ParseAdd("application/json, text/event-stream");
                                reply.Content = JsonContent.Create(new { jsonrpc = "2.0", id = requestId, result = form.Result(answer) });
                                using var acknowledgment = await http.SendAsync(reply, HttpCompletionOption.ResponseHeadersRead, token);
                                if (!acknowledgment.IsSuccessStatusCode) throw new ClientFailure("The MCP server rejected the form answer.");
                            }
                            else if (Matches(message, id)) return message.Clone();
                            else if (onProgress is not null && Progress(message, id, out var progress) && progress > lastProgress)
                            {
                                lastProgress = progress;
                                onProgress();
                            }
                            data.Clear();
                        }
                        else if (line.ToString() is var field && field.StartsWith("data:", StringComparison.Ordinal)) data.AppendLine(field[5..].TrimStart(' '));
                        line.Clear();
                    }
            }
            throw new ClientFailure("Invalid or oversized MCP response.");
        }

        private static bool Matches(JsonElement body, int expected) => String(body, "jsonrpc") == "2.0" &&
            Get(body, "id") is { ValueKind: JsonValueKind.Number } id && id.TryGetInt32(out var number) && number == expected;

        private static bool Progress(JsonElement body, int expected, out double progress)
        {
            progress = 0;
            var parameters = Get(body, "params");
            return String(body, "jsonrpc") == "2.0" && String(body, "method") == "notifications/progress" &&
                Get(body, "id").ValueKind == JsonValueKind.Undefined &&
                Get(parameters, "progressToken") is { ValueKind: JsonValueKind.Number } id && id.TryGetInt32(out var number) && number == expected &&
                Get(parameters, "progress") is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out progress) && double.IsFinite(progress);
        }

        private static JsonElement Result(JsonElement body) => Get(body, "error").ValueKind == JsonValueKind.Undefined &&
            Get(body, "result") is { ValueKind: JsonValueKind.Object } result ? result : throw new ClientFailure("The MCP server could not complete the request.");
    }
}

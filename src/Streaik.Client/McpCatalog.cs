using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Streaik.Client;

public sealed record McpInput(bool Required, bool Secret, string? Default, string[]? Choices, string? Format);
public sealed record McpHeader(string Name, McpInput Input, string? Value, Dictionary<string, McpInput>? Variables, bool ManualOnly);
public sealed record McpField(string Key, string Label, McpInput Input, string Value, bool Fixed = false);
public sealed record McpHeaderRow(string Name, string Value);
public sealed record McpRemote(string Endpoint, McpHeader[] Headers, bool RequiresEntra = false);
public sealed record McpIcon(string Url, string? Theme);
public sealed record McpListing(string Name, string Title, string? Description, string? Version, string? Website,
    string? Repository, McpIcon[] Icons, McpRemote[] Remotes);
public sealed record McpServer(Guid Id, string Title, McpRemote Remote, McpListing? Listing,
    Dictionary<string, string> Values, McpHeaderRow[] ExtraHeaders, bool UseAppAccount = true);
public sealed record McpCatalogPage(McpListing[] Servers, string? NextCursor);

public static class McpCatalog
{
    public const int ServerLimit = 64;
    public const int HeaderLimit = 24;
    private static readonly Regex EndpointShape = new(@"\Ahttps?://[^/?#@\s\\]+(?:/[\w.~-]+)*/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex HeaderName = new(@"\A[!#$%&'*+.^_`|~0-9A-Za-z-]{1,128}\z");
    private static readonly Regex Reserved = new(@"\A(?:accept(?:-.*)?|connection|content-.*|cookie2?|host|origin|referer|user-agent|upgrade|transfer-encoding|expect|te|trailer|via|access-control-.*|set-cookie|permissions-policy|keep-alive|mcp-.*|proxy-.*|sec-.*|x-http-method(?:-override)?|x-method-override)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Variable = new(@"\{([a-zA-Z0-9_.-]{1,128})\}");
    private static readonly Regex SecretTemplate = new(@"\A(?:(?:Bearer|Client-ID) )?\{[a-zA-Z0-9_.-]{1,128}\}\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static Uri? Endpoint(string? value)
    {
        var raw = value?.Trim();
        if (raw is not { Length: > 0 and <= 2048 } || !EndpointShape.IsMatch(raw) || Regex.IsMatch(raw, @"/(?:\.|\.\.)(?:/|\z)")
            || !Uri.TryCreate(raw, UriKind.Absolute, out var uri) || !uri.IsWellFormedOriginalString()) return null;
        return uri.Scheme == "https" || uri.Host is "localhost" or "127.0.0.1" or "[::1]" ? uri : null;
    }

    public static Uri? WebUrl(string? value, bool allowLocalHttp = false)
    {
        if (value is not { Length: > 0 and <= 2048 } || !Uri.TryCreate(value, UriKind.Absolute, out var url)
            || !url.IsWellFormedOriginalString() || url.Authority.Length == 0 || url.UserInfo.Length > 0
            || url.GetLeftPart(UriPartial.Authority).Contains('@')) return null;
        return url.Scheme == "https" || (allowLocalHttp && url.Scheme == "http" && url.Host is "localhost" or "127.0.0.1" or "[::1]") ? url : null;
    }

    public static bool ValidHeader(string name) => HeaderName.IsMatch(name) &&
        (name.Equals("Accept-Crs", StringComparison.OrdinalIgnoreCase) || !Reserved.IsMatch(name));
    private static bool ValidValue(string value) => value.Length <= 8192 && !string.IsNullOrWhiteSpace(value) && value.All(c => c is >= ' ' and <= '~');

    public static McpField[] Fields(McpHeader[] headers, IReadOnlyDictionary<string, string> saved) => headers.SelectMany(header =>
    {
        var key = header.Name.ToLowerInvariant();
        return header.Variables is null
            ? new[] { new McpField(key, header.Name, header.Input, header.Value ?? saved.GetValueOrDefault(key) ?? header.Input.Default ?? "", header.Value is not null) }
            : header.Variables.Select(pair =>
            {
                var id = $"{key}:{pair.Key}";
                return new McpField(id, $"{header.Name}: {pair.Key}", pair.Value with { Required = header.Input.Required || pair.Value.Required },
                    saved.GetValueOrDefault(id) ?? pair.Value.Default ?? "");
            });
    }).ToArray();

    public static Dictionary<string, string> ResolveHeaders(McpServer server)
    {
        var fields = Fields(server.Remote.Headers, server.Values).ToDictionary(field => field.Key);
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var names = server.Remote.Headers.Select(h => h.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var header in server.Remote.Headers)
        {
            var key = header.Name.ToLowerInvariant();
            if (header.Variables is { } variables)
            {
                if (!variables.Keys.Select(name => fields[$"{key}:{name}"]).Any(field => field.Input.Required || field.Value.Length > 0)) continue;
                Add(header.Name, Variable.Replace(header.Value!, match => Validate(fields[$"{key}:{match.Groups[1].Value}"])));
            }
            else if (fields[key] is var field && (field.Input.Required || field.Value.Length > 0)) Add(header.Name, Validate(field));
        }
        if (server.ExtraHeaders.Length > HeaderLimit) throw new ClientFailure("Too many custom headers.");
        foreach (var row in server.ExtraHeaders)
        {
            if (!names.Add(row.Name)) throw new ClientFailure("Header names must be unique.");
            Add(row.Name, row.Value);
        }
        return result;

        void Add(string name, string value)
        {
            if (!ValidHeader(name) || !ValidValue(value)) throw new ClientFailure("Enter a valid HTTP header name and value.");
            result.Add(name, value.Trim());
        }

        static string Validate(McpField field)
        {
            var value = field.Value;
            if (string.IsNullOrWhiteSpace(value)) throw new ClientFailure($"Enter {field.Label}.");
            if (!ValidValue(value) || Variable.IsMatch(value) || field.Input.Choices is { } choices && !choices.Contains(value)
                || field.Input.Format == "number" && (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number))
                || field.Input.Format == "boolean" && value is not ("true" or "false"))
                throw new ClientFailure($"Enter a valid value for {field.Label}.");
            return value;
        }
    }

    public static bool AcceptsManagedBearer(McpHeader[] headers) => headers.Length == 0 ||
        (headers is [var header] && header.Name.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
        && !header.ManualOnly && header.Input is { Required: true, Secret: true, Default: null, Choices: null, Format: null }
        && header.Value == "Bearer {access_token}" && header.Variables is { Count: 1 } vars
        && vars.GetValueOrDefault("access_token") is { Required: true, Secret: true, Default: null, Choices: null, Format: null });

    public static async Task<McpCatalogPage> ReadAsync(HttpClient http, Uri registry, string? cursor, CancellationToken token)
    {
        var uri = new UriBuilder(registry) { Fragment = "" };
        if (cursor is not null) uri.Query = (uri.Query.Length > 1 ? uri.Query[1..] + "&" : "") + "cursor=" + Uri.EscapeDataString(cursor);
        using var response = await http.GetAsync(uri.Uri, HttpCompletionOption.ResponseHeadersRead, token);
        if (!response.IsSuccessStatusCode) throw new ClientFailure("Could not load the MCP registry.");
        using var json = await ReadJsonAsync(response.Content, 8 * 1024 * 1024, token);
        var root = json.RootElement;
        if (Get(root, "servers").ValueKind != JsonValueKind.Array) throw new ClientFailure("Invalid MCP registry response.");
        var next = String(Get(root, "metadata"), "nextCursor", 2048);
        return new(Parse(root), !string.IsNullOrWhiteSpace(next) && next != cursor ? next : null);
    }

    public static McpListing[] Parse(JsonElement root)
    {
        var items = new List<McpListing>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in Array(root, "servers").Take(2000))
        {
            var server = Get(item, "server");
            if (String(server, "name", 240)?.Trim() is not { Length: > 0 } name || !names.Add(name)) continue;
            var protectedEndpoints = Array(Get(server, "_meta"), "net.streaik/entra-protected-remotes").Take(32)
                .Select(v => Endpoint(String(v))?.AbsoluteUri).ToHashSet(StringComparer.Ordinal);
            var remotes = new List<McpRemote>();
            foreach (var remote in Array(server, "remotes").Take(32))
            {
                if (String(remote, "type") != "streamable-http" || Endpoint(String(remote, "url")) is not { } url
                    || Declarations(Get(remote, "headers")) is not { } headers || remotes.Any(r => r.Endpoint == url.AbsoluteUri)) continue;
                remotes.Add(new(url.AbsoluteUri, headers, protectedEndpoints.Contains(url.AbsoluteUri)));
            }
            var title = String(server, "title", 160)?.Trim();
            var icons = Array(server, "icons").Take(8).Select(icon => (Url: WebUrl(String(icon, "src")), Theme: String(icon, "theme")))
                .Where(icon => icon.Url is { IsLoopback: false }).Select(icon => new McpIcon(icon.Url!.AbsoluteUri,
                    icon.Theme is "light" or "dark" ? icon.Theme : null)).ToArray();
            items.Add(new(name, string.IsNullOrEmpty(title) ? name[..Math.Min(name.Length, 160)] : title, String(server, "description", 1600),
                String(server, "version", 80), WebUrl(String(server, "websiteUrl"))?.AbsoluteUri,
                WebUrl(String(Get(server, "repository"), "url"))?.AbsoluteUri, icons, remotes.ToArray()));
        }
        return items.ToArray();
    }

    public static McpHeader[]? Declarations(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Undefined) return [];
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > HeaderLimit) return null;
        var result = new List<McpHeader>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in value.EnumerateArray())
        {
            if (String(item, "name", 128) is not { } name || !ValidHeader(name) || !names.Add(name)) return null;
            var raw = String(item, "value", 2048);
            var definitions = Get(item, "variables");
            var explicitSecret = Flag(item, "isSecret");
            var secret = explicitSecret || Regex.IsMatch(name, "authorization|token|api[-_]?key|secret", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
                || definitions.ValueKind == JsonValueKind.Object && definitions.EnumerateObject().Any(pair => Flag(pair.Value, "isSecret"));
            var keys = raw is not null ? Variable.Matches(raw).Select(match => match.Groups[1].Value).Distinct().ToArray() : [];
            if (keys.Length > HeaderLimit) return null;
            var safeTemplate = raw is not null && keys.Length > 0 && !Variable.Replace(raw, "").ContainsAnyBrace()
                && ValidValue(raw) && (!secret || (SecretTemplate.IsMatch(raw) && (!raw.StartsWith("Client-ID ", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Authorization", StringComparison.OrdinalIgnoreCase))));
            var variables = safeTemplate ? keys.ToDictionary(key => key, key => Input(Get(definitions, key), secret)) : null;
            var manual = Flag(item, "manualOnly") || (secret && (!safeTemplate && !explicitSecret
                || Defined(item, "default") || Defined(item, "choices") || (!safeTemplate && (Defined(item, "value") || Defined(item, "variables")))
                || keys.Any(key => Defined(Get(definitions, key), "default") || Defined(Get(definitions, key), "choices"))));
            result.Add(new(name, Input(item, secret), safeTemplate || (!secret && raw is not null && !raw.ContainsAnyBrace() && ValidValue(raw)) ? raw : null, variables, manual));
        }
        return result.ToArray();
    }

    private static McpInput Input(JsonElement value, bool secret) => new(Flag(value, "isRequired"), secret,
        secret ? null : String(value, "default", 2048), secret ? null : Array(value, "choices").Take(32)
            .Select(v => String(v)).OfType<string>().Where(ValidValue).ToArray() is { Length: > 0 } choices ? choices : null,
        String(value, "format", 24));

    private static bool ContainsAnyBrace(this string value) => value.Contains('{') || value.Contains('}');
    private static bool Flag(JsonElement item, string name) => Get(item, name).ValueKind == JsonValueKind.True;
    private static bool Defined(JsonElement item, string name) => Get(item, name).ValueKind != JsonValueKind.Undefined;
    internal static JsonElement Get(JsonElement item, string name) => item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) ? value : default;
    internal static IEnumerable<JsonElement> Array(JsonElement item, string name) => Get(item, name) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];
    internal static string? String(JsonElement item, string name, int max = 8192) => String(Get(item, name), max);
    internal static string? String(JsonElement item, int max = 8192) => item.ValueKind == JsonValueKind.String && item.GetString() is { } s && s.Length <= max ? s : null;

    internal static async Task<JsonDocument> ReadJsonAsync(HttpContent content, int limit, CancellationToken token) =>
        JsonDocument.Parse(await ReadBodyAsync(content, limit, token));

    public static async Task<byte[]> ReadBodyAsync(HttpContent content, int limit, CancellationToken token)
    {
        if (content.Headers.ContentLength > limit) throw new ClientFailure("The MCP response is too large.");
        await using var stream = await content.ReadAsStreamAsync(token);
        using var memory = new MemoryStream();
        var buffer = new byte[8192];
        while (await stream.ReadAsync(buffer, token) is var count && count > 0)
        {
            if (memory.Length + count > limit) throw new ClientFailure("The MCP response is too large.");
            memory.Write(buffer, 0, count);
        }
        return memory.ToArray();
    }
}

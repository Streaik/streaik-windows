using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Streaik.Responses;
using Streaik.Vercel.Models;
using static Streaik.Client.RealtimeTranscriptionRequest;

namespace Streaik.Client;

public sealed partial class StreaikApi
{
    public async Task<OmnioChat> ConnectOmnioAsync(CatalogItem model, IEnumerable<UIMessage> history, JsonObject? native,
        string? instructions, IEnumerable<LocalTool> tools, LocalToolContext context, ToolOutputPreferences output,
        ChatToolChoice toolChoice, ChatToolPolicy toolPolicy, CancellationToken cancellationToken)
    {
        if (!model.SupportsOmnio()) throw new ClientFailure("Choose a supported Soniox Omnio model.");
        var setup = OmnioSetup.Build(history, native, instructions, tools, toolChoice != ChatToolChoice.None);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        startup.CancelAfter(TimeSpan.FromSeconds(25));
        var socket = new ClientWebSocket();
        var connected = false;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(root, "api/realtime/token/" + model.Id)) {
                Content = JsonContent.Create(new { sessionConfig = new { providerOptions = new { soniox = setup.Payload } } })
            };
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.CacheControl = new() { NoStore = true };
            var access = new ApiAccess(ApiOperation.Chat, model, "soniox");
            await authenticate(request, access, startup.Token).ConfigureAwait(false);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, startup.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                if ((int)response.StatusCode >= 400 && await OmnioErrorAsync(response, request, startup.Token).ConfigureAwait(false) is { } diagnostic)
                    throw new ClientFailure(diagnostic, response.StatusCode);
                RequireSuccess(response, access);
            }
            await using var body = await response.Content.ReadAsStreamAsync(startup.Token).ConfigureAwait(false);
            var bytes = new byte[32 * 1024 + 1];
            var length = await body.ReadAtLeastAsync(bytes, bytes.Length, false, startup.Token).ConfigureAwait(false);
            if (length == bytes.Length) throw new ClientFailure("The gateway returned an oversized Omnio credential.");
            using var json = JsonDocument.Parse(bytes.AsMemory(0, length));
            var target = OmnioSetup.ReadTarget(json.RootElement, DateTimeOffset.UtcNow);
            socket.Options.SetRequestHeader("Authorization", "Bearer " + target.Token);
            await socket.ConnectAsync(target.Uri, RealtimeSocketHttp, startup.Token).ConfigureAwait(false);
            var session = await OmnioChat.StartAsync(socket, target.Id, setup.Tools, context, output, toolPolicy.Normalized().ForTools(setup.Tools.Values),
                cancellationToken, startup.Token).ConfigureAwait(false);
            connected = true;
            return session;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw new ClientFailure("The Omnio connection timed out."); }
        catch (Exception error) when (error is WebSocketException or JsonException) { throw new ClientFailure("Could not connect to Soniox Omnio."); }
        finally { if (!connected) socket.Dispose(); }
    }

    private async Task<string?> OmnioErrorAsync(HttpResponseMessage response, HttpRequestMessage request, CancellationToken token)
    {
        const int limit = 16 * 1024;
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (response.Content.Headers.ContentLength > limit || mediaType is null ||
            !(mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase) || mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase))) return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await using var body = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            var bytes = new byte[limit + 1];
            var length = await body.ReadAtLeastAsync(bytes, bytes.Length, false, deadline.Token).ConfigureAwait(false);
            if (length > limit) return null;
            using var json = JsonDocument.Parse(bytes.AsMemory(0, length));
            var credentials = request.Headers.Concat(http.DefaultRequestHeaders)
                .Where(header => ResponseErrorDiagnostics.IsCredentialHeader(header.Key))
                .SelectMany(header => header.Value).SelectMany(ResponseErrorDiagnostics.CredentialValues);
            return ResponseErrorDiagnostics.Sanitize(Text(Property(json.RootElement, "error"), "message"), credentials);
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is HttpRequestException or JsonException or InvalidOperationException or IOException or OperationCanceledException)
        { return null; } // Keep the existing HTTP status fallback, not the body-read error.
    }
}

internal static partial class OmnioSetup
{
    private const string Endpoint = "wss://interactions-rt.soniox.com/v1/interactions-websocket?interaction_id=";
    internal sealed record Target(Uri Uri, Guid Id, string Token);
    internal sealed record Configuration(JsonObject Payload, IReadOnlyDictionary<string, LocalTool> Tools);

    internal static Target ReadTarget(JsonElement payload, DateTimeOffset now)
    {
        var url = ReadString(payload, "url");
        var token = ReadString(payload, "token");
        var expires = Field(payload, "expiresAt");
        if (url is null || !url.StartsWith(Endpoint, StringComparison.Ordinal) || url.Length != Endpoint.Length + 36
            || !Guid.TryParseExact(url[Endpoint.Length..], "D", out var id) || token is not { Length: > 0 and <= 4096 }
            || token == "soniox-api-key" || token.Any(c => !char.IsAsciiLetterOrDigit(c) && !"!#$%&'*+-.^_`|~".Contains(c))
            || expires.ValueKind != JsonValueKind.Number || !expires.TryGetInt64(out var expiry) || expiry <= now.ToUnixTimeSeconds())
            throw new ClientFailure("The gateway did not return a valid Omnio credential.");
        return new(new Uri(url), id, token);
    }

    [GeneratedRegex(@"\A[a-zA-Z0-9_.-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ValidToolName();

    private static bool ToolName(string? name) => name is not null && ValidToolName().IsMatch(name) && !name.StartsWith("snx_", StringComparison.OrdinalIgnoreCase);

    internal static Configuration Build(IEnumerable<UIMessage> history, JsonObject? native, string? instructions, IEnumerable<LocalTool> tools, bool enabled)
    {
        var payload = (JsonObject?)native?.DeepClone() ?? new();
        var instructionsText = string.Join("\n\n", new[] { instructions, Text(payload["instructions"]) }.Where(s => !string.IsNullOrWhiteSpace(s)));
        payload["instructions"] = instructionsText.Length == 0 ? null : instructionsText[..Math.Min(8000, instructionsText.Length)];
        if (payload["instructions"] is null) payload.Remove("instructions");
        var definitions = new JsonArray();
        var names = new Dictionary<string, LocalTool>(StringComparer.Ordinal);
        if (enabled && payload["tools"] is JsonArray configured)
            foreach (var item in configured.OfType<JsonObject>().Where(item => Text(item["type"]) is "mcp" or "webhook").Take(64))
                definitions.Add(item.DeepClone());
        var budget = 30_000 - (Text(payload["instructions"])?.Length ?? 0) - definitions.ToJsonString(PortableConversations.Json).Length;
        if (enabled)
            foreach (var tool in tools)
            {
                if (tool.RequiresGatewayApproval || tool.Name == "local_conversations_delete_conversation" || names.ContainsKey(tool.Name)
                    || !ToolName(tool.Name) || tool.Schema.ValueKind != JsonValueKind.Object || tool.Schema.GetRawText().Length > 12_000
                    || definitions.OfType<JsonObject>().Any(item => Text(item["name"]) == tool.Name
                        || Text(item["type"]) == "mcp" && tool.Name.StartsWith($"{Text(item["server_label"])}_", StringComparison.Ordinal))) continue;
                var function = new JsonObject { ["type"] = "function", ["name"] = tool.Name, ["description"] = tool.Description[..Math.Min(1024, tool.Description.Length)],
                    ["parameters"] = JsonNode.Parse(tool.Schema.GetRawText()) };
                var size = function.ToJsonString(PortableConversations.Json).Length + 1;
                if (definitions.Count >= 64 || size > budget) continue;
                names.Add(tool.Name, tool); definitions.Add(function); budget -= size;
            }
        payload["tools"] = definitions;
        payload["history"] = History(history);
        payload["typing_enabled"] = true;
        payload["input_audio_format"] = "pcm_s16le";
        payload["input_num_channels"] = 1;
        payload["input_sample_rate"] = 16_000;
        payload["output_audio_format"] = "pcm_s16le";
        payload["output_sample_rate"] = 24_000;
        return new(payload, names);
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    internal static JsonArray History(IEnumerable<UIMessage> messages)
    {
        var recent = new LinkedList<JsonObject>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var budget = 45_000;
        foreach (var row in messages.TakeLast(500).Reverse())
        {
            if (row.Role is not (Role.user or Role.assistant)) continue;
            foreach (var part in row.Parts.AsEnumerable().Reverse())
            {
                var value = PortableConversations.Element(part);
                if (part.Type == "text" && ReadString(value, "text") is { } text && !string.IsNullOrWhiteSpace(text))
                {
                    var line = new JsonObject { ["type"] = row.Role == Role.user ? "user_input" : "agent_output", ["text"] = text[^Math.Min(4000, text.Length)..] };
                    if (row.Role == Role.user)
                        line["typed"] = row.Metadata?.GetValueOrDefault("omnioTyped") is not false and not JsonElement { ValueKind: JsonValueKind.False };
                    if (!Add(line)) return new(recent.ToArray<JsonNode?>());
                }
                else if (row.Role == Role.assistant && (part.Type == "dynamic-tool" || part.Type.StartsWith("tool-", StringComparison.Ordinal))
                    && ReadString(value, "state") is "output-available" or "output-error"
                    && ReadString(value, "toolCallId") is { Length: > 0 } id
                    && (part.Type == "dynamic-tool" ? ReadString(value, "toolName") : part.Type[5..]) is { } name && ToolName(name) && seen.Add(id))
                {
                    var error = ReadString(value, "state") == "output-error";
                    var args = Raw(value, "input", "{}");
                    var result = error ? ReadString(value, "errorText") ?? "Tool failed." : Raw(value, "output", "null");
                    if (args.Length + result.Length > 12_000) continue;
                    if (!Add(new JsonObject { ["type"] = "tool_call", ["call_id"] = id, ["name"] = name, ["arguments"] = args },
                        new JsonObject { ["type"] = "tool_result", ["call_id"] = id, ["output"] = result,
                            ["status"] = error ? "error" : "ok" })) return new(recent.ToArray<JsonNode?>());
                }
            }
        }
        return new(recent.ToArray<JsonNode?>());

        static string Raw(JsonElement value, string property, string fallback) =>
            Field(value, property) is { ValueKind: not JsonValueKind.Undefined } part ? part.GetRawText() : fallback;

        bool Add(params JsonObject[] items)
        {
            var size = items.Sum(item => item.ToJsonString(PortableConversations.Json).Length + 1);
            if (size > budget || recent.Count + items.Length > 500) return false;
            budget -= size;
            for (var i = items.Length - 1; i >= 0; i--) recent.AddFirst(items[i]);
            return true;
        }
    }
}

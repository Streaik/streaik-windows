using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Vercel.Models;
using static Streaik.Client.RealtimeTranscriptionRequest;

namespace Streaik.Client;

public sealed partial class StreaikApi
{
    public async Task<GeminiLiveInteraction> ConnectGeminiLiveInteractionAsync(CatalogItem model, IEnumerable<UIMessage> history,
        string? instructions, IEnumerable<LocalTool> tools, LocalToolContext context, ToolOutputPreferences output,
        CancellationToken cancellationToken, GoogleSingleSpeech? speech = null, ChatReasoningLevel reasoning = ChatReasoningLevel.Default)
    {
        if (!model.SupportsGeminiLiveInteraction()) throw new ClientFailure("Choose a Gemini Live Interactions model.");
        var configured = tools.Where(tool => tool.Name is { Length: > 0 and <= 64 } &&
            tool.Name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') && tool.Schema.ValueKind == JsonValueKind.Object)
            .DistinctBy(tool => tool.Name, StringComparer.Ordinal).ToDictionary(tool => tool.Name, StringComparer.Ordinal);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        startup.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            var payload = new { sessionConfig = new { providerOptions = new { google = GeminiLiveInteractionSetup.Build(history, instructions, configured.Values, speech, reasoning) } } };
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(root, "api/realtime/token/" + model.Id)) { Content = JsonContent.Create(payload) };
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.CacheControl = new() { NoStore = true };
            using var response = await SendAsync(request, new(ApiOperation.Chat, model, "google"), startup.Token).ConfigureAwait(false);
            await using var body = await response.Content.ReadAsStreamAsync(startup.Token).ConfigureAwait(false);
            var bytes = new byte[32 * 1024 + 1];
            var length = await body.ReadAtLeastAsync(bytes, bytes.Length, false, startup.Token).ConfigureAwait(false);
            if (length == bytes.Length) throw new ClientFailure("The gateway returned an oversized Gemini Live credential.");
            using var document = JsonDocument.Parse(bytes.AsMemory(0, length));
            var target = GeminiLiveInteractionSetup.ReadTarget(document.RootElement, DateTimeOffset.UtcNow);
            return await GeminiLiveInteraction.StartAsync(model, target.Id, OpenSocketAsync, configured, context, output, cancellationToken,
                startup.Token).ConfigureAwait(false);

            async Task<WebSocket> OpenSocketAsync(CancellationToken token)
            {
                if (target.Expires <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                    throw new ClientFailure("The Gemini Live credential expired. Start a new voice session.");
                var socket = new ClientWebSocket();
                try
                {
                    await socket.ConnectAsync(target.Uri, RealtimeSocketHttp, token).ConfigureAwait(false);
                    return socket;
                }
                catch { socket.Dispose(); throw; }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw new ClientFailure("The Gemini Live connection timed out."); }
        catch (Exception error) when (error is JsonException or WebSocketException) { throw new ClientFailure("Could not connect to Gemini Live."); }
    }
}

internal static class GeminiLiveInteractionSetup
{
    internal const string Endpoint = "wss://generativelanguage.googleapis.com/v1beta/interactions/live";
    private const string Resource = "https://generativelanguage.googleapis.com/v1beta/interactions/";

    internal static (string Id, Uri Uri, long Expires) ReadTarget(JsonElement payload, DateTimeOffset now)
    {
        if (ReadString(payload, "url") is not { } url || !url.StartsWith(Resource, StringComparison.Ordinal) ||
            Field(payload, "expiresAt") is not { ValueKind: JsonValueKind.Number } expiry || !expiry.TryGetInt64(out var seconds) ||
            seconds <= now.ToUnixTimeSeconds() || ReadString(payload, "token") is not { Length: 76 } token ||
            !token.StartsWith("auth_tokens/", StringComparison.Ordinal) || !token[12..].All(char.IsAsciiHexDigit))
            throw new ClientFailure("The gateway did not return a valid Gemini Live credential.");
        var id = url[Resource.Length..];
        if (id.Length is 0 or > 512 || id is "." or ".." || id.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')))
            throw new ClientFailure("The gateway did not return a valid Gemini Live interaction ID.");
        return (id, new($"{Endpoint}?auth_token={Uri.EscapeDataString(token)}"), seconds);
    }

    internal static JsonObject Build(IEnumerable<UIMessage> history, string? instructions, IEnumerable<LocalTool> tools,
        GoogleSingleSpeech? speech = null, ChatReasoningLevel reasoning = ChatReasoningLevel.Default)
    {
        var payload = new JsonObject { ["store"] = false };
        if (!string.IsNullOrWhiteSpace(instructions)) payload["system_instruction"] = instructions;
        var historySteps = new LinkedList<object>();
        var budget = 24_000;
        foreach (var message in history.TakeLast(48).Reverse())
        {
            if (message.Role is not (Role.user or Role.assistant)) continue;
            var text = PortableConversations.Text(message).Trim();
            if (text.Length == 0) continue;
            var length = Math.Min(Math.Min(text.Length, 4000), budget);
            historySteps.AddFirst(new { type = message.Role == Role.user ? "user_input" : "model_output",
                content = new[] { new { type = "text", text = text[^length..] } } });
            if ((budget -= length) == 0) break;
        }
        if (historySteps.Count > 0)
        {
            payload["input_mode"] = "silent";
            payload["input"] = JsonSerializer.SerializeToNode(historySteps);
        }
        var declarations = tools.Select(tool => new { type = "function", name = tool.Name, description = tool.Description, parameters = tool.Schema }).ToArray();
        if (declarations.Length != 0) payload["tools"] = JsonSerializer.SerializeToNode(declarations);
        var generation = new JsonObject();
        if (speech?.SpeechConfig() is { } voice) generation["speech_config"] = voice;
        var thinking = reasoning switch
        {
            ChatReasoningLevel.Low => "low", ChatReasoningLevel.Medium => "medium", ChatReasoningLevel.High => "high",
            _ => declarations.Length != 0 ? "low" : null
        };
        if (thinking is not null) generation["thinking_level"] = thinking;
        if (generation.Count != 0) payload["generation_config"] = generation;
        return payload;
    }
}

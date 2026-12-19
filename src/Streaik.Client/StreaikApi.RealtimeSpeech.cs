using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;

namespace Streaik.Client;

public sealed partial class StreaikApi
{
    private async Task<SpeechAudio> GenerateRealtimeSpeechAsync(CatalogItem model, string text, SpeechSettings settings,
        Action<SpeechChunk>? preview, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var config = new RealtimeSpeechRequest(model, text, settings);
        using var socket = new ClientWebSocket();
        try
        {
            RealtimeSocketTarget target;
            using (var credential = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                credential.CancelAfter(TimeSpan.FromSeconds(15));
                target = await RequestRealtimeSpeechTargetAsync(model, config, credential.Token).ConfigureAwait(false);
            }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(60));
            if (target.Bearer is { } bearer) socket.Options.SetRequestHeader("Authorization", "Bearer " + bearer);
            foreach (var protocol in target.Subprotocols) socket.Options.AddSubProtocol(protocol);
            await socket.ConnectAsync(target.Uri, RealtimeSocketHttp, deadline.Token).ConfigureAwait(false);
            return await config.RunAsync(socket, preview, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new ClientFailure("The speech WebSocket timed out."); }
        catch (JsonException) { throw new ClientFailure("The service returned an unreadable speech WebSocket response."); }
        catch (Exception error) when (error is WebSocketException or HttpRequestException or IOException)
        {
            token.ThrowIfCancellationRequested();
            throw new ClientFailure("The speech WebSocket could not connect or was disconnected.");
        }
    }

    internal async Task<RealtimeSocketTarget> RequestRealtimeSpeechTargetAsync(CatalogItem model, RealtimeSpeechRequest config, CancellationToken token)
    {
        var access = new ApiAccess(ApiOperation.Speech, model, config.Provider);
        if (config.Provider == "openai") return await OpenAIRealtimeTargetAsync(model, config.Credential, access, token).ConfigureAwait(false);
        var lease = await ReadRealtimeCredentialAsync(config.Path, config.Credential, access, token).ConfigureAwait(false);
        return config.ReadTarget(lease, DateTimeOffset.UtcNow);
    }

    private async Task<JsonElement> ReadRealtimeCredentialAsync(string path, object payload, ApiAccess access, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(root, path)) { Content = JsonContent.Create(payload) };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.CacheControl = new() { NoStore = true };
        using var response = await SendAsync(request, access, token).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var bytes = new byte[32 * 1024 + 1];
        var length = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, token).ConfigureAwait(false);
        if (length == bytes.Length) throw new ClientFailure("The gateway returned an oversized Realtime credential.");
        using var document = JsonDocument.Parse(bytes.AsMemory(0, length));
        return document.RootElement.Clone();
    }
}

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
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(root, config.Path)) { Content = JsonContent.Create(config.Credential) };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.CacheControl = new() { NoStore = true };
        using var response = await SendAsync(request, new(ApiOperation.Speech, model, config.Provider), token).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var bytes = new byte[32 * 1024 + 1];
        var length = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, token).ConfigureAwait(false);
        if (length == bytes.Length) throw new ClientFailure("The gateway returned an oversized speech credential.");
        using var document = JsonDocument.Parse(bytes.AsMemory(0, length));
        return config.ReadTarget(document.RootElement, DateTimeOffset.UtcNow);
    }
}

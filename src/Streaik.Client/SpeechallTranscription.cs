using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace Streaik.Client;

internal static class SpeechallTranscription
{
    private const int MaxMessageBytes = 1_000_000;
    private static readonly Transcript Empty = new("", []);

    internal static async Task<string> RunAsync(WebSocket socket, IPcmAudioSource source, CancellationToken stop,
        CancellationToken cancel, CancellationToken startup, IProgress<RealtimeTranscriptionUpdate>? preview, Action listening)
    {
        await using var capture = await source.StartAsync(16000, startup).ConfigureAwait(false);
        startup.ThrowIfCancellationRequested();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop, cancel);
        var token = lifetime.Token;
        var latest = "";
        listening();
        var receive = ReceiveAsync();
        var send = SendAsync();
        try
        {
            await await Task.WhenAny(receive, send).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            throw new ClientFailure("Speechall microphone transcription disconnected. Start again.");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested && !cancel.IsCancellationRequested) { }
        finally
        {
            lifetime.Cancel();
            capture.Stop();
            try { await Task.WhenAll(receive, send).ConfigureAwait(false); }
            catch (Exception error) when (error is OperationCanceledException or WebSocketException or ClientFailure or IOException) { }
        }
        return latest;

        async Task ReceiveAsync()
        {
            var buffer = new byte[8192];
            using var message = new MemoryStream();
            while (true)
            {
                var frame = await socket.ReceiveAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                if (frame.MessageType == WebSocketMessageType.Close) return;
                if (frame.MessageType != WebSocketMessageType.Text || message.Length + frame.Count > MaxMessageBytes)
                    throw new ClientFailure("Speechall returned an invalid microphone message.");
                message.Write(buffer, 0, frame.Count);
                if (!frame.EndOfMessage) continue;
                if (!token.IsCancellationRequested && Snapshot(message.GetBuffer().AsMemory(0, (int)message.Length)) is { } text)
                {
                    latest = text;
                    preview?.Report(new(Empty, text));
                }
                message.SetLength(0);
            }
        }

        async Task SendAsync()
        {
            await foreach (var bytes in capture.ReadAsync(token).ConfigureAwait(false))
            {
                if ((bytes.Length & 1) != 0) throw new ClientFailure("The microphone returned an incomplete PCM sample.");
                if (bytes.IsEmpty) continue;
                using var frame = CancellationTokenSource.CreateLinkedTokenSource(token);
                frame.CancelAfter(TimeSpan.FromSeconds(5));
                await socket.SendAsync(bytes, WebSocketMessageType.Binary, true, frame.Token).ConfigureAwait(false);
            }
        }
    }

    internal static string? Snapshot(ReadOnlyMemory<byte> message)
    {
        try
        {
            using var json = JsonDocument.Parse(message);
            var root = json.RootElement;
            return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String
                ? text.GetString() : null;
        }
        catch (JsonException) { return Encoding.UTF8.GetString(message.Span); }
    }
}

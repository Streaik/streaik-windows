using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Vercel.Models;

namespace Streaik.Client;

public sealed partial class StreaikApi
{
    // Never follow a redirect or attach gateway credentials/cookies to the provider connection.
    private static readonly HttpMessageInvoker RealtimeSocketHttp = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });

    /// <summary>Streams mono PCM16 from an audio source. Cancellation abandons the session.
    /// Snapshot-only providers report no confirmed transcript and deliver the latest preview to snapshotOnStop on explicit stop.
    /// Callbacks are not marshalled to the UI thread.</summary>
    public async Task<Transcript> TranscribeRealtimeAsync(CatalogItem model, IPcmAudioSource source, CancellationToken stop,
        CancellationToken cancellationToken, IProgress<RealtimeTranscriptionUpdate>? preview = null, Action? onListening = null,
        string? language = null, string? region = null, JsonObject? native = null, Action<string>? snapshotOnStop = null)
        => await RunRealtimeTranscriptionAsync(model, source, stop, cancellationToken, preview, onListening,
            language, utterances: null, region, native, snapshotOnStop: snapshotOnStop).ConfigureAwait(false);

    public async Task ListenForChatTurnsAsync(ChatTranscriber transcriber, IPcmAudioSource source, IProgress<string> utterances,
        CancellationToken cancellationToken, Action? onListening = null, IProgress<UIMessage>? usage = null,
        Action? speechStarted = null, CancellationToken? stop = null)
    {
        if (!RealtimeTranscriptionModels.SupportsChatTurns(transcriber.Model, transcriber.Language)) throw new ClientFailure("Choose a compatible voice chat transcription model.");
        await RunRealtimeTranscriptionAsync(transcriber.Model, source, stop ?? cancellationToken, cancellationToken, preview: null,
            onListening, transcriber.Language, utterances, native: transcriber.Native, usage: usage, speechStarted: speechStarted).ConfigureAwait(false);
    }

    private async Task<Transcript> RunRealtimeTranscriptionAsync(CatalogItem model, IPcmAudioSource source, CancellationToken stop,
        CancellationToken cancellationToken, IProgress<RealtimeTranscriptionUpdate>? preview, Action? onListening, string? language,
        IProgress<string>? utterances, string? region = null, JsonObject? native = null, IProgress<UIMessage>? usage = null, Action<string>? snapshotOnStop = null,
        Action? speechStarted = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (RealtimeTranscriptionModels.Provider(model) is not { } provider)
            throw new ClientFailure("Choose a compatible microphone transcription model.");

        var request = new RealtimeTranscriptionRequest(model, provider, language, region, chat: utterances is not null, native);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stop);
        startup.CancelAfter(TimeSpan.FromSeconds(25));
        using var socket = new ClientWebSocket();
        var listening = false;
        try
        {
            if (provider == "meetwave")
            {
                async Task<WebSocket> Connect(CancellationToken token)
                {
                    var lease = await RequestRealtimeTargetAsync(model, request, token).ConfigureAwait(false);
                    var connection = new ClientWebSocket();
                    try { await connection.ConnectAsync(lease.Uri, RealtimeSocketHttp, token).ConfigureAwait(false); return connection; }
                    catch { connection.Dispose(); throw; }
                }
                var sessionId = await new MeetWaveSession(request, stop, preview, utterances, speechStarted)
                    .RunAsync(Connect, source, Listening, cancellationToken).ConfigureAwait(false);
                using var resultRequest = new HttpRequestMessage(HttpMethod.Post, new Uri(root, "api/transcriptions"))
                {
                    Content = JsonContent.Create(new { model = model.Id, audio = "", providerOptions = new { meetwave = new { transcript_id = sessionId } } })
                };
                resultRequest.Headers.CacheControl = new() { NoStore = true };
                using var response = await SendAsync(resultRequest, new(ApiOperation.Transcription, model, provider), cancellationToken).ConfigureAwait(false);
                var result = await TranscriptionWire.ReadAsync(response, TranscriptionRoute.ApiTranscriptions, null, null, cancellationToken, model.Id).ConfigureAwait(false);
                preview?.Report(new(result, ""));
                if (usage != null && result.GatewayCost is { } cost)
                {
                    var row = PortableConversations.Message(Role.assistant, [], timestamp: DateTimeOffset.UtcNow);
                    row.Metadata!["model"] = model.Id;
                    row.Metadata["providerMetadata"] = new JsonObject { ["gateway"] = new JsonObject { ["cost"] = cost } };
                    usage.Report(row);
                }
                return result;
            }
            var target = await RequestRealtimeTargetAsync(model, request, startup.Token).ConfigureAwait(false);
            if (provider == "breadtts")
                return await BreadTranscriptionSession.RunAsync(target, RealtimeSocketHttp, source, stop, cancellationToken, startup.Token,
                    preview, Listening, utterances).ConfigureAwait(false);
            foreach (var protocol in target.Subprotocols) socket.Options.AddSubProtocol(protocol);
            if (target.Bearer is { } bearer) socket.Options.SetRequestHeader("Authorization", "Bearer " + bearer);
            await socket.ConnectAsync(target.Uri, RealtimeSocketHttp, startup.Token).ConfigureAwait(false);
            if (provider == "speechall")
            {
                var snapshot = await SpeechallTranscription.RunAsync(socket, source, stop, cancellationToken, startup.Token, preview, Listening).ConfigureAwait(false);
                if (stop.IsCancellationRequested && !cancellationToken.IsCancellationRequested) snapshotOnStop?.Invoke(snapshot);
                return new("", []);
            }
            if (provider is "duudlaga" or "voicelab")
                return await new UtteranceSession(socket, request, stop, preview, utterances, speechStarted)
                    .RunAsync(source, Listening, startup.Token, cancellationToken).ConfigureAwait(false);
            if (request.TicketedBinary)
                return await TicketedBinaryTranscription.RunAsync(socket, source, stop, cancellationToken, startup.Token, preview, Listening).ConfigureAwait(false);
            var session = new RealtimeTranscriptionSession(socket, request, target.InputToken)
                { ReportUsage = usage is null ? null : ReportUsage, SpeechStarted = speechStarted };
            return await session.RunAsync(source, stop, cancellationToken, startup.Token, preview, Listening, utterances).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) when (stop.IsCancellationRequested && !listening)
        { return new("", []); }
        catch (OperationCanceledException) { throw new ClientFailure("Microphone transcription timed out."); }
        catch (JsonException) { throw new ClientFailure("The service returned an unreadable microphone session response."); }
        catch (Exception error) when (error is WebSocketException or HttpRequestException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (stop.IsCancellationRequested && !listening) return new("", []);
            throw new ClientFailure("The microphone session could not connect or was disconnected.");
        }

        void Listening() { listening = true; onListening?.Invoke(); }
        void ReportUsage(JsonElement sample, string shape)
        {
            var row = PortableConversations.Message(Role.assistant, [], timestamp: DateTimeOffset.UtcNow);
            row.Metadata!["model"] = model.Id;
            RealtimeUsage.Apply(row, sample, shape, "transcription");
            usage?.Report(row);
        }
    }

    internal async Task<RealtimeSocketTarget> RequestRealtimeTargetAsync(CatalogItem model, RealtimeTranscriptionRequest config, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(root, config.Path)) { Content = JsonContent.Create(config.Body()) };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.CacheControl = new() { NoStore = true };
        using var response = await SendAsync(request, new(ApiOperation.Transcription, model, config.Provider), token).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var bytes = new byte[32 * 1024 + 1];
        var length = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, token).ConfigureAwait(false);
        if (length == bytes.Length) throw new ClientFailure("The gateway returned an oversized microphone session credential.");
        using var document = JsonDocument.Parse(bytes.AsMemory(0, length));
        return config.ReadTarget(document.RootElement, DateTimeOffset.UtcNow);
    }
}

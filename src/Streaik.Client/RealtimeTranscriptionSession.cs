using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using static Streaik.Client.RealtimeTranscriptionRequest;

namespace Streaik.Client;

public interface IPcmAudioSource
{
    /// <summary>Starts mono, signed 16-bit little-endian PCM capture at the requested rate.</summary>
    ValueTask<IPcmAudioCapture> StartAsync(int sampleRate, CancellationToken cancellationToken);
}

public interface IPcmAudioCapture : IAsyncDisposable
{
    /// <summary>Stops collecting new audio, allowing the reader to drain any already captured PCM.</summary>
    void Stop();
    IAsyncEnumerable<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken);
}

public sealed record RealtimeTranscriptionUpdate(Transcript Confirmed, string Partial);

internal sealed class RealtimeTranscriptionSession(WebSocket socket, RealtimeTranscriptionRequest request, string? inputToken = null)
{
    private const int OpenAIMinimumBytes = 4800; // 100 ms of 24 kHz mono PCM16
    private const int ScribeMinimumBytes = 11200; // 350 ms of 16 kHz mono PCM16
    private const int MaxMessage = 4_000_000;
    private const int MaxTranscript = 2_000_000;
    private readonly byte[] receiveBuffer = new byte[8192];
    private readonly StringBuilder confirmed = new();
    private readonly StringBuilder partial = new();
    private readonly List<TranscriptSegment> voiceMakerSegments = [];
    private readonly Dictionary<(string Item, long Index), JsonElement> openAIUsage = [];
    private readonly MorphTranscript? morph = request.Provider == "morph" ? new(request.ManualCommit) : null;
    private readonly GoogleLiveTranscriptionMeter? googleMeter = request.GooglePricing();
    private readonly BinaryNativeTranscript? native = request.Provider is "speechmatics" or "smallestai" or "cartesia" ? new(request) : null;
    private readonly NovaDeepLTranscript? liveText = request.Provider is "deepgram" or "deepl" or "shihab" ? new(request) : null;
    internal Action? SpeechStarted { get; init; }
    private readonly StreamingSttTranscript? streamingStt = request.Provider is "fourhz" or "assemblyai" or "elevenlabs" or "soniox" or "gladia" ? new(request) : null;
    private readonly AirCapsTranscript? airCaps = request.Provider == "aircapsai" ? new(request.NativeModel) : null;
    private readonly PlotWeaverTranscript? plotWeaver = request.Provider == "plotweaver" ? new() : null;
    private readonly Reson8Transcript? reson8 = request.Provider == "reson8" ? new(request.Reson8Turns) : null;
    private readonly VatisTranscript? vatis = request.Provider == "vatistech" ? new(request.NativeModel, request.VatisCommit) : null;
    private readonly GiggyLiveTranscript? giggy = request.Provider == "giggy" ? new() : null;
    private string? googleLanguage;
    private string? committedOpenAIItem;
    private string? completedOpenAIItem;
    private int ending;
    private bool Ending => Volatile.Read(ref ending) != 0;
    private bool IsOpenAI => request.Provider == "openai";
    private bool IsGoogle => request.Provider == "google";
    private bool IsFish => request.Provider == "fishaudio";
    private bool IsVoiceMaker => request.Provider == "voicemaker";
    private bool IsAddis => request.Provider == "addisai";
    private Transcript? addisCompletion;
    private readonly AquaDictation? aqua = request.Provider == "aquavoice" ? new() : null;
    private readonly List<TranscriptSegment> addisSegments = [];

    internal async Task<Transcript> RunAsync(IPcmAudioSource source, CancellationToken stop, CancellationToken cancellationToken,
        CancellationToken startup, IProgress<RealtimeTranscriptionUpdate>? preview = null, Action? onListening = null,
        IProgress<string>? utterances = null)
    {
        await ConfigureAsync(startup).ConfigureAwait(false);
        if (addisCompletion is { } replay)
        {
            preview?.Report(new(replay, ""));
            return replay;
        }
        var capture = await source.StartAsync(request.SampleRate, startup).ConfigureAwait(false);
        using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var onStop = stop.Register(() => run.CancelAfter(TimeSpan.FromSeconds(request.Provider == "fourhz" ? 70 : 15)));
        using var vatisStop = vatis is null ? default : stop.Register(() => Volatile.Write(ref ending, 1));
        var receive = ReceiveAsync(preview, run.Token, utterances);
        var send = SendAudioAsync(capture, stop, run.Token, onListening, utterances is not null);
        try
        {
            if (await Task.WhenAny(receive, send).ConfigureAwait(false) == receive)
            {
                await receive.ConfigureAwait(false);
                if (addisCompletion is { } completed) return completed;
                if (aqua is not null) return aqua.Result;
                if (airCaps is not null) return airCaps.Snapshot();
                if (plotWeaver is not null) return plotWeaver.Snapshot();
                if (vatis is not null) return vatis.Snapshot();
            }
            if (await send.ConfigureAwait(false))
            {
                if (morph is not null)
                {
                    if (await Task.WhenAny(receive, morph.Drained).WaitAsync(run.Token).ConfigureAwait(false) == receive)
                        await receive.ConfigureAwait(false);
                }
                else if (reson8 is not null)
                {
                    try { await receive.WaitAsync(TimeSpan.FromSeconds(3), run.Token).ConfigureAwait(false); }
                    catch (TimeoutException)
                    {
                        await run.CancelAsync().ConfigureAwait(false);
                        await receive.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                        if (!reson8.IdleTurn) throw new ClientFailure("Reson8 did not finish transcription.");
                    }
                }
                else if (plotWeaver is not null)
                {
                    // The end event flushes speech but does not require the server to close the session.
                    try { await receive.WaitAsync(TimeSpan.FromMilliseconds(2500), run.Token).ConfigureAwait(false); }
                    catch (TimeoutException)
                    {
                        await run.CancelAsync().ConfigureAwait(false);
                        try { await receive.ConfigureAwait(false); } catch (OperationCanceledException) when (run.IsCancellationRequested) { }
                        if (plotWeaver.Pending) throw new ClientFailure("PlotWeaver did not finish the last utterance.");
                    }
                }
                else if (IsGoogle)
                {
                    // Google finals can arrive independently from turnComplete. Give the final tail time to arrive.
                    try { await receive.WaitAsync(TimeSpan.FromMilliseconds(2500), run.Token).ConfigureAwait(false); }
                    catch (TimeoutException)
                    {
                        await run.CancelAsync().ConfigureAwait(false);
                        await receive.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    }
                    if (partial.Length > 0) throw new ClientFailure("Google did not finish the last microphone segment.");
                }
                else await receive.ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (morph is not null && socket.State == WebSocketState.Open)
            {
                // Close the provider session normally, including sessions that never committed a turn.
                try { await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, run.Token).ConfigureAwait(false); }
                catch (WebSocketException) { /* Already disconnected after the final result. */ }
            }
            return aqua?.Result ?? reson8?.Snapshot() ?? morph?.Result() ?? addisCompletion ?? plotWeaver?.Snapshot() ?? airCaps?.Snapshot() ?? streamingStt?.Snapshot() ?? Snapshot();
        }
        finally
        {
            if (!receive.IsCompleted || !send.IsCompleted)
            {
                await run.CancelAsync().ConfigureAwait(false);
                socket.Abort();
            }
            // Observe the other pump without replacing the original failure.
            await Task.WhenAll(send, receive).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task ConfigureAsync(CancellationToken token)
    {
        if (aqua is not null)
        {
            using var start = await ReceivePacketAsync(token).ConfigureAwait(false) ?? throw Disconnected();
            aqua.Start(start.RootElement);
            if (request.AquaContext is { Count: > 0 } context)
                await SendAsync(new() { ["type"] = "input.context", ["context"] = context }, token).ConfigureAwait(false);
            return;
        }
        if (reson8 is not null) return;
        if (plotWeaver is not null)
        {
            if (request.PlotWeaverSetup() is { } setup) await SendAsync(setup, token).ConfigureAwait(false);
            return;
        }
        if (giggy is not null)
        {
            await SendAsync(request.GiggySetup(), token).ConfigureAwait(false);
            while (true)
            {
                using var packet = await ReceivePacketAsync(token).ConfigureAwait(false) ?? throw Disconnected();
                if (giggy.Ready(packet.RootElement)) return;
            }
        }
        if (vatis is not null)
        {
            using var packet = await ReceivePacketAsync(token).ConfigureAwait(false) ?? throw Disconnected();
            vatis.Start(packet.RootElement);
            return;
        }
        if (airCaps is not null)
        {
            await SendAsync(request.AirCapsSetup(), token).ConfigureAwait(false);
            while (true)
            {
                using var packet = await ReceivePacketAsync(token).ConfigureAwait(false) ?? throw Disconnected();
                if (airCaps.Ready(packet.RootElement)) return;
            }
        }
        if (IsAddis)
        {
            await SendAsync(AddisRealtime.Authenticate(inputToken), token).ConfigureAwait(false);
            using var packet = await ReceivePacketAsync(token).ConfigureAwait(false) ?? throw Disconnected();
            var root = packet.RootElement;
            if (ReadString(root, "type") == "transcript.completed")
                addisCompletion = AddisRealtime.ScribeResult(Field(root, "data"), request.AddisLanguage, request.AddisRequestId);
            else if (ReadString(root, "type") != "session.created" || ReadString(root, "format") != "pcm_s16le"
                || Field(root, "sample_rate").ValueKind != JsonValueKind.Number || Field(root, "sample_rate").GetInt32() != 16000)
                throw new ClientFailure($"Addis Scribe rejected the session. Request ID: {request.AddisRequestId}.");
            return;
        }
        if (request.IsOpenAIWire || liveText is not null) return; // These protocols are configured before the socket opens.
        if (streamingStt is not null)
        {
            if (request.Provider == "soniox") { await SendAsync(request.SonioxSetup(), token).ConfigureAwait(false); return; }
            while (true)
            {
                using var packet = await ReceivePacketAsync(token).ConfigureAwait(false) ?? throw Disconnected();
                if (!streamingStt.IsReady(packet.RootElement)) continue;
                if (request.Provider == "fourhz" && request.RejectBackground is { } reject)
                    await SendAsync(new() { ["type"] = "UpdateConfiguration", ["reject_background_speech"] = reject }, token).ConfigureAwait(false);
                return;
            }
        }
        if (native is not null)
        {
            if (request.Provider == "smallestai") return;
            if (request.Provider == "speechmatics") await SendAsync(request.SpeechmaticsSetup(), token).ConfigureAwait(false);
            while (true)
            {
                using var packet = await ReceivePacketAsync(token).ConfigureAwait(false) ?? throw Disconnected();
                var root = packet.RootElement;
                CheckError(root);
                if (request.Provider == "cartesia")
                {
                    if (ReadString(root, "type") == "connected") return;
                    continue;
                }
                if (ReadString(root, "message") != "RecognitionStarted") continue;
                native.Recognized(root);
                return;
            }
        }
        if (IsVoiceMaker)
        {
            using var packet = await ReceivePacketAsync(token).ConfigureAwait(false) ?? throw Disconnected();
            var root = packet.RootElement;
            CheckError(root);
            if (ReadString(root, "type") != "session.begin" || ReadString(root, "encoding") != "linear16" || !EqualsInt(root, "sample_rate", 16000)
                || ReadString(root, "language") != request.VoiceMakerLanguage) throw InvalidEvent();
            googleLanguage = request.VoiceMakerLanguage;
            return;
        }
        if (IsFish)
        {
            var setup = request.FishConfig();
            if (setup["language_hints"] is null) setup.Remove("language_hints");
            await SendAsync(setup, token).ConfigureAwait(false);
            while (true)
            {
                using var packet = await ReceivePacketAsync(token).ConfigureAwait(false) ?? throw Disconnected();
                CheckError(packet.RootElement);
                if (ReadString(packet.RootElement, "type") != "session_started") continue;
                if (ReadString(Field(packet.RootElement, "config"), "model") != request.NativeModel) throw InvalidEvent();
                return;
            }
        }
        if (IsGoogle)
        {
            await SendAsync(new() { ["setup"] = request.GoogleSetup() }, token).ConfigureAwait(false);
            while (true)
            {
                using var packet = await ReceivePacketAsync(token).ConfigureAwait(false) ?? throw Disconnected();
                CheckError(packet.RootElement);
                if (Field(packet.RootElement, "setupComplete").ValueKind == JsonValueKind.Object) return;
            }
        }

        var created = false;
        while (true)
        {
            using var packet = await ReceivePacketAsync(token).ConfigureAwait(false) ?? throw Disconnected();
            var root = packet.RootElement;
            CheckError(root);
            if (!created && ReadString(root, "type") == "session.created")
            {
                created = true;
                await SendAsync(request.MistralUpdate(), token).ConfigureAwait(false);
            }
            else if (created && ReadString(root, "type") == "session.updated")
            {
                var session = Field(root, "session");
                var format = Field(session, "audio_format");
                if (ReadString(format, "encoding") != "pcm_s16le" || !EqualsInt(format, "sample_rate", 16000)
                    || !EqualsInt(session, "target_streaming_delay_ms", 480))
                    throw new ClientFailure("Mistral returned incompatible microphone settings.");
                return;
            }
        }
    }

    private async Task<bool> SendAudioAsync(IPcmAudioCapture capture, CancellationToken stop, CancellationToken token, Action? onListening, bool chat)
    {
        var sent = 0;
        var sentLimit = request.Provider == "elevenlabs" ? ScribeMinimumBytes : OpenAIMinimumBytes;
        var lastHeartbeat = Environment.TickCount64;
        var chatAudio = chat && request.IsOpenAIWire && request.ManualCommit ? new OpenAIChatAudio(request.SampleRate) : null;
        var pcmChunk = request.Provider == "fourhz" ? new byte[16000] : plotWeaver is not null ? new byte[1280] : airCaps is not null ? new byte[640] : request.Provider is "deepl" or "assemblyai" or "elevenlabs" or "addisai" or "vatistech" ? new byte[3200] : null;
        var buffered = 0;
        ValueTask Send(ReadOnlyMemory<byte> frame) => SendFrameAsync(frame, token);
        ValueTask Commit() => SendAsync(new() { ["type"] = "input_audio_buffer.commit" }, token);
        await using (capture.ConfigureAwait(false))
        using (stop.Register(capture.Stop))
        using (token.Register(capture.Stop))
        {
            token.ThrowIfCancellationRequested();
            if (!stop.IsCancellationRequested) onListening?.Invoke();
            var frames = request.Provider is "shihab" or "vatistech" ? WithKeepAlive(capture, token) : capture.ReadAsync(token);
            await foreach (var frame in frames.WithCancellation(token).ConfigureAwait(false))
            {
                if (frame.IsEmpty) continue;
                if (frame.Length % 2 != 0 || frame.Length > 128_000) throw new ClientFailure("The microphone returned an invalid audio frame.");
                if (request.Provider == "smallestai" && !stop.IsCancellationRequested && Environment.TickCount64 - lastHeartbeat >= 10_000)
                {
                    await SendAsync(new() { ["type"] = "keepalive" }, token).ConfigureAwait(false);
                    lastHeartbeat = Environment.TickCount64;
                }
                if (chatAudio is not null) await chatAudio.PushAsync(frame, Send, Commit).ConfigureAwait(false);
                else if (pcmChunk is not null)
                {
                    var remaining = frame;
                    while (!remaining.IsEmpty)
                    {
                        var count = Math.Min(remaining.Length, pcmChunk.Length - buffered);
                        remaining[..count].CopyTo(pcmChunk.AsMemory(buffered));
                        remaining = remaining[count..];
                        buffered += count;
                        if (buffered != pcmChunk.Length) continue;
                        await Send(pcmChunk).ConfigureAwait(false);
                        buffered = 0;
                    }
                }
                else await Send(frame).ConfigureAwait(false);
                sent = Math.Min(sentLimit, sent + frame.Length);
            }
        }
        token.ThrowIfCancellationRequested();
        if (aqua is not null)
        {
            Volatile.Write(ref ending, 1);
            await SendAsync(new() { ["type"] = "input.close" }, token).ConfigureAwait(false);
            return true;
        }
        if (reson8 is not null && stop.IsCancellationRequested)
        {
            Volatile.Write(ref ending, 1);
            await SendAsync(reson8.Flush, token).ConfigureAwait(false);
            return true;
        }
        if (chat && stop.IsCancellationRequested && airCaps is null && plotWeaver is null && vatis is null && request.Provider != "shihab") return false;
        if (!stop.IsCancellationRequested) throw new ClientFailure("The microphone stopped unexpectedly.");
        if (plotWeaver is not null)
        {
            Volatile.Write(ref ending, 1);
            if (buffered > 0) await Send(pcmChunk!.AsMemory(0, buffered)).ConfigureAwait(false);
            await SendAsync(new() { ["event"] = "end" }, token).ConfigureAwait(false);
            return true;
        }
        if (vatis is not null)
        {
            if (buffered > 0) await Send(pcmChunk!.AsMemory(0, buffered)).ConfigureAwait(false);
            if (request.VatisCommit == "manual") await SendAsync(new() { ["type"] = "commit" }, token).ConfigureAwait(false);
            await SendAsync(new() { ["type"] = "end" }, token).ConfigureAwait(false);
            return true;
        }
        if (airCaps is not null)
        {
            Volatile.Write(ref ending, 1);
            if (buffered > 0) await Send(pcmChunk!.AsMemory(0, buffered)).ConfigureAwait(false);
            await SendAsync(new() { ["type"] = "finish" }, token).ConfigureAwait(false);
            return true;
        }
        if (IsAddis)
        {
            if (buffered > 0) await Send(pcmChunk!.AsMemory(0, buffered)).ConfigureAwait(false);
            await SendAsync(new() { ["type"] = "audio.finish" }, token).ConfigureAwait(false);
            return true;
        }
        if (streamingStt is not null)
        {
            if (request.Provider == "fourhz" && buffered > 0)
            {
                Array.Clear(pcmChunk!, buffered, 16000 - buffered);
                await Send(pcmChunk!.AsMemory()).ConfigureAwait(false);
            }
            if (request.Provider == "assemblyai" && buffered > 0)
            {
                // AssemblyAI rejects audio frames shorter than 20 ms, even at Stop.
                if (buffered < 640) Array.Clear(pcmChunk!, buffered, 640 - buffered);
                await Send(pcmChunk!.AsMemory(0, Math.Max(640, buffered))).ConfigureAwait(false);
            }
            if (request.Provider == "elevenlabs" && sent == 0) return false;
            Volatile.Write(ref ending, 1);
            switch (request.Provider)
            {
                case "fourhz":
                case "assemblyai": await SendAsync(new() { ["type"] = "Terminate" }, token).ConfigureAwait(false); break;
                case "gladia": await SendAsync(new() { ["type"] = "stop_recording" }, token).ConfigureAwait(false); break;
                case "soniox": await SendTextAsync("", token).ConfigureAwait(false); break;
                case "elevenlabs":
                    // Bundle the unsent tail into the commit; leave enough audio to finalize short captures.
                    var commit = new byte[Math.Max(2, ScribeMinimumBytes - sent + buffered)];
                    pcmChunk!.AsSpan(0, buffered).CopyTo(commit);
                    await SendAsync(StreamingSttTranscript.ScribeAudio(commit, commit: true), token).ConfigureAwait(false);
                    break;
            }
            return true;
        }
        if (sent == 0 && !IsVoiceMaker && native is null && giggy is null && request.Provider != "shihab") return false;
        if (morph is not null)
        {
            if (!request.ManualCommit) await Task.Delay(TimeSpan.FromMilliseconds(500), token).ConfigureAwait(false);
            morph.BeginDrain();
            if (request.ManualCommit) await Commit().ConfigureAwait(false);
            return true;
        }
        if (IsOpenAI && sent < OpenAIMinimumBytes)
            await SendFrameAsync(new byte[OpenAIMinimumBytes - sent], token).ConfigureAwait(false);
        Volatile.Write(ref ending, 1);
        if (giggy is not null)
        {
            await SendAsync(new() { ["type"] = "stop" }, token).ConfigureAwait(false);
            return true;
        }
        if (liveText is not null)
        {
            if (request.Provider == "shihab") await SendAsync(new() { ["type"] = "Finalize" }, token).ConfigureAwait(false);
            if (pcmChunk is not null)
            {
                if (buffered > 0) await Send(pcmChunk.AsMemory(0, buffered)).ConfigureAwait(false);
                await SendAsync(new() { ["end_of_source_media"] = new JsonObject() }, token).ConfigureAwait(false);
            }
            else await SendAsync(new() { ["type"] = "CloseStream" }, token).ConfigureAwait(false);
            return true;
        }
        if (native is not null)
        {
            if (request.Provider == "cartesia" && !request.IsCartesiaAuto) await SendTextAsync("finalize", token).ConfigureAwait(false);
            else await SendAsync(request.Provider == "speechmatics" ? new() { ["message"] = "EndOfStream", ["last_seq_no"] = native.Sent }
                : new() { ["type"] = request.Provider == "smallestai" ? "close_stream" : "close" }, token).ConfigureAwait(false);
            return true;
        }
        await SendAsync(IsGoogle ? new() { ["realtimeInput"] = new JsonObject { ["audioStreamEnd"] = true } }
            : new() { ["type"] = IsOpenAI ? "input_audio_buffer.commit" : IsFish ? "audio_done" : IsVoiceMaker ? "CloseStream" : "input_audio.end" }, token).ConfigureAwait(false);
        return true;
    }

    private ValueTask SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken token)
    {
        if (giggy is not null)
        {
            giggy.SendingFrame(frame.Length);
            return SendNativeFrameAsync(frame, WebSocketMessageType.Binary, token);
        }
        if (IsFish) return FishAudioWire.SendPcmAsync(socket, frame, token);
        if (streamingStt is not null)
            return request.Provider == "elevenlabs" ? SendAsync(StreamingSttTranscript.ScribeAudio(frame), token)
                : SendNativeFrameAsync(frame, WebSocketMessageType.Binary, token);
        if (native is not null)
        {
            if (request.Provider == "speechmatics") native.SendingFrame();
            return SendNativeFrameAsync(frame, WebSocketMessageType.Binary, token);
        }
        if (aqua is not null || reson8 is not null || plotWeaver is not null || vatis is not null || airCaps is not null || IsVoiceMaker || IsAddis || request.Provider is "deepgram" or "shihab") return SendNativeFrameAsync(frame, WebSocketMessageType.Binary, token);
        var audio = Convert.ToBase64String(frame.Span);
        if (request.Provider == "deepl") return SendAsync(new() { ["source_media_chunk"] = new JsonObject { ["data"] = audio } }, token);
        return SendAsync(IsGoogle ? new() { ["realtimeInput"] = new JsonObject
        {
            ["audio"] = new JsonObject { ["data"] = audio, ["mimeType"] = "audio/pcm;rate=16000" }
        } } : new() { ["type"] = request.IsOpenAIWire ? "input_audio_buffer.append" : "input_audio.append", ["audio"] = audio }, token);
    }

    private async Task ReceiveAsync(IProgress<RealtimeTranscriptionUpdate>? preview, CancellationToken token, IProgress<string>? turns)
    {
        var utterances = turns is null || reson8 is not null || plotWeaver is not null || vatis is not null || airCaps is not null || native is not null || liveText is not null || streamingStt is not null ? null : new RealtimeChatUtterances(request.Provider, turns);
        while (true)
        {
            using var packet = await ReceivePacketAsync(token).ConfigureAwait(false);
            if (packet is null)
            {
                if (IsGoogle && Ending && socket.CloseStatus == WebSocketCloseStatus.NormalClosure) return;
                if (plotWeaver is { Pending: false } && Ending && socket.CloseStatus == WebSocketCloseStatus.NormalClosure) return;
                if (request.Provider == "cartesia" && Ending && socket.CloseStatus == WebSocketCloseStatus.NormalClosure)
                { native!.Finish(preview); return; }
                throw Disconnected();
            }
            var root = packet.RootElement;
            if (aqua is not null)
            {
                if (aqua.Receive(root, preview)) return;
                continue;
            }
            if (reson8 is not null)
            {
                if (reson8.Receive(root, Ending, preview, turns, SpeechStarted)) return;
                continue;
            }
            if (plotWeaver is not null)
            {
                if (plotWeaver.Receive(root, Ending, preview, turns, SpeechStarted)) return;
                continue;
            }
            if (giggy is not null)
            {
                if (giggy.Receive(root, Ending, preview)) return;
                continue;
            }
            if (vatis is not null)
            {
                if (vatis.Receive(root, Ending, preview, turns, SpeechStarted)) return;
                continue;
            }
            if (airCaps is not null)
            {
                if (airCaps.Receive(root, Ending, preview, turns)) return;
                continue;
            }
            if (IsAddis)
            {
                var kind = ReadString(root, "type");
                if (kind == "transcript.completed")
                {
                    addisCompletion = AddisRealtime.ScribeResult(Field(root, "data"), request.AddisLanguage, request.AddisRequestId);
                    preview?.Report(new(addisCompletion, ""));
                    return;
                }
                if (kind == "error") throw new ClientFailure($"Addis Scribe interrupted. Recover with request ID {request.AddisRequestId}.");
                if (kind == "transcript.segment") addisSegments.AddRange(AddisRealtime.Segments(Field(root, "segments")));
                if (kind is "transcript.partial" or "transcript.segment")
                    preview?.Report(new(new(string.Join(' ', addisSegments.Select(s => s.Text)), addisSegments.ToArray(), Language: request.AddisLanguage),
                        ReadString(root, "uncommitted") ?? ReadString(root, "text") ?? ""));
                continue;
            }
            if (streamingStt is not null)
            {
                token.ThrowIfCancellationRequested();
                if (streamingStt.Receive(root, Ending, preview, turns, SpeechStarted))
                {
                    if (request.Provider == "fourhz") ReportUsage?.Invoke(root.Clone(), "fourhz");
                    return;
                }
                continue;
            }
            var type = ReadString(root, "type");
            if (morph is not null)
            {
                if (!MorphTranscript.IsTurnError(root)) CheckError(root);
                if (utterances is not null) utterances.Receive(root);
                else morph.Receive(root, preview);
                continue;
            }
            if (IsFish && type == "error" && Field(root, "recoverable").ValueKind == JsonValueKind.True && ReadString(root, "error_type") != "server_restarting") continue;
            CheckError(root);
            if (liveText is not null)
            {
                if (request.Provider == "shihab" && type == "SpeechStarted" && !Ending) SpeechStarted?.Invoke();
                if (liveText.Receive(root, Ending, preview, turns))
                {
                    if (request.Provider == "shihab") ReportUsage?.Invoke(root.Clone(), "shihab");
                    return;
                }
                continue;
            }
            if (native is not null)
            {
                var terminal = request.Provider switch
                {
                    "speechmatics" => ReadString(root, "message") == "EndOfTranscript",
                    "smallestai" => type == "transcription" && Field(root, "is_last").ValueKind == JsonValueKind.True,
                    _ => type is "flush_done" or "done"
                };
                if (terminal && !Ending) throw Disconnected();
                native.Receive(root, preview, turns);
                if (!terminal) continue;
                if (request.Provider == "cartesia" && !request.IsCartesiaAuto && type == "flush_done")
                    await SendTextAsync("close", token).ConfigureAwait(false);
                native.Finish(preview);
                return;
            }
            if (IsOpenAI && type == "conversation.item.input_audio_transcription.completed" && Field(root, "usage") is var sample && RealtimeUsage.Has(sample) &&
                (ReadString(root, "item_id") ?? ReadString(root, "event_id")) is { } key &&
                openAIUsage.TryAdd((key, RealtimeUsage.Count(Field(root, "content_index")) ?? 0), sample.Clone()))
                ReportUsage?.Invoke(sample, "openai");
            if (IsGoogle && googleMeter?.Observe(root, Field(root, "serverContent"), Ending) is { } measured && RealtimeUsage.Has(measured))
                ReportUsage?.Invoke(measured, "google-live");
            if (utterances is not null) { utterances.Receive(root); continue; }
            if (IsGoogle)
            {
                var content = Field(root, "serverContent");
                var finalPart = Field(content, "inputTranscription");
                var final = ReadString(finalPart, "text");
                var interim = ReadString(Field(content, "interimInputTranscription"), "text");
                if (final is null && interim is null) continue;
                if (final is not null)
                {
                    googleLanguage = ReadString(finalPart, "languageCode") ?? googleLanguage;
                    AppendConfirmed(final);
                    partial.Clear();
                }
                if (interim is not null) AppendPartial(interim.Trim(), replace: true);
            }
            else if (IsOpenAI)
            {
                var id = ReadString(root, "item_id");
                if (string.IsNullOrEmpty(id)) continue;
                if (type == "input_audio_buffer.committed" && Ending) committedOpenAIItem = id;
                else if (type == "conversation.item.input_audio_transcription.completed" && id != completedOpenAIItem)
                {
                    completedOpenAIItem = id;
                    AppendConfirmed(ReadString(root, "transcript") ?? throw InvalidEvent());
                    partial.Clear();
                }
                else if (type == "conversation.item.input_audio_transcription.delta" && id != completedOpenAIItem)
                    AppendPartial(ReadString(root, "delta") ?? throw InvalidEvent());
                else continue;
                if (Ending && committedOpenAIItem is not null && committedOpenAIItem == completedOpenAIItem)
                {
                    Publish(preview);
                    return;
                }
            }
            else if (IsFish)
            {
                if (type == "draft") AppendPartial(ReadString(root, "text") ?? throw InvalidEvent(), replace: true);
                else if (type == "committed")
                {
                    AppendConfirmed(ReadString(root, "text") ?? throw InvalidEvent());
                    partial.Clear();
                    googleLanguage = ReadString(root, "language_code") ?? googleLanguage;
                }
                else if (type == "session_done" && Ending) return;
                else continue;
            }
            else if (IsVoiceMaker)
            {
                if (type == "session.end")
                {
                    if (!Ending || ReadString(root, "reason") != "client_close") throw Disconnected();
                    return;
                }
                if (type != "transcript") continue;
                var text = ReadString(root, "text") ?? throw InvalidEvent();
                if (Field(root, "is_final").ValueKind == JsonValueKind.True)
                {
                    AppendConfirmed(text);
                    partial.Clear();
                    if (voiceMakerSegments.Count < 100_000 && Field(root, "start") is { ValueKind: JsonValueKind.Number } start
                        && start.TryGetDouble(out var from) && double.IsFinite(from) && from >= 0
                        && Field(root, "end") is { ValueKind: JsonValueKind.Number } end && end.TryGetDouble(out var to) && double.IsFinite(to) && to >= from)
                        voiceMakerSegments.Add(new(text, from, to));
                }
                else AppendPartial(text, replace: true);
            }
            else if (type == "transcription.text.delta") AppendPartial(ReadString(root, "text") ?? throw InvalidEvent());
            else if (type == "transcription.done")
            {
                if (!Ending) throw Disconnected();
                AppendConfirmed(ReadString(root, "text") ?? throw InvalidEvent());
                partial.Clear();
                Publish(preview);
                return;
            }
            else continue;

            Publish(preview);
        }
    }

    private void AppendConfirmed(string text)
    {
        text = text.Trim();
        if (text.Length == 0) return;
        if (confirmed.Length + text.Length + 1 > MaxTranscript) throw InvalidEvent();
        if (confirmed.Length > 0) confirmed.Append(' ');
        confirmed.Append(text);
    }

    private void AppendPartial(string text, bool replace = false)
    {
        if (replace) partial.Clear();
        if (partial.Length + text.Length > MaxTranscript) throw InvalidEvent();
        partial.Append(text);
    }

    private Transcript Snapshot()
    {
        if (giggy?.Result is { } completed) return completed;
        if (vatis is not null) return vatis.Snapshot();
        var transcript = liveText?.Snapshot() ?? native?.Snapshot() ?? new(confirmed.ToString(), voiceMakerSegments.ToArray(), Language: googleLanguage);
        if (googleMeter?.Metadata() is { } google) return transcript with { ProviderMetadata = google };
        if (openAIUsage.Count == 0) return transcript;
        var usage = RealtimeUsage.Sum(openAIUsage.Values, "openai");
        var turns = openAIUsage.Select(entry => new { item_id = entry.Key.Item, content_index = entry.Key.Index, usage = entry.Value });
        return transcript with { DurationInSeconds = usage.GetValueOrDefault("durationInSeconds") as double?,
            ProviderMetadata = JsonSerializer.SerializeToElement(new { openai = new { usage, turns } }) };
    }
    internal Action<JsonElement, string>? ReportUsage { get; init; }

    // Keep control frames on the same writer as microphone frames. Never issue concurrent socket sends.
    private async IAsyncEnumerable<ReadOnlyMemory<byte>> WithKeepAlive(IPcmAudioCapture capture,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        await using var frames = capture.ReadAsync(token).GetAsyncEnumerator(token);
        while (true)
        {
            var next = frames.MoveNextAsync().AsTask();
            while (!next.IsCompleted)
            {
                try { await next.WaitAsync(TimeSpan.FromSeconds(8)).ConfigureAwait(false); }
                catch (TimeoutException) when (!next.IsFaulted)
                {
                    if (next.IsCompleted) break;
                    try { await SendAsync(new() { ["type"] = vatis is null ? "KeepAlive" : "ping" }, token).ConfigureAwait(false); }
                    catch
                    {
                        capture.Stop();
                        await ((Task)next).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                        throw;
                    }
                }
            }
            if (!await next.ConfigureAwait(false)) yield break;
            yield return frames.Current;
        }
    }
    private void Publish(IProgress<RealtimeTranscriptionUpdate>? preview) => preview?.Report(new(Snapshot(), partial.ToString().Trim()));

    private async ValueTask SendAsync(JsonObject json, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        if (IsFish) { await FishAudioWire.SendAsync(socket, json, deadline.Token).ConfigureAwait(false); return; }
        await socket.SendAsync(Encoding.UTF8.GetBytes(json.ToJsonString()).AsMemory(), WebSocketMessageType.Text, true, deadline.Token).ConfigureAwait(false);
    }

    private ValueTask SendTextAsync(string message, CancellationToken token) => SendNativeFrameAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, token);

    private async ValueTask SendNativeFrameAsync(ReadOnlyMemory<byte> frame, WebSocketMessageType type, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        await socket.SendAsync(frame, type, true, deadline.Token).ConfigureAwait(false);
    }

    private ValueTask<JsonDocument?> ReceivePacketAsync(CancellationToken token) => ReadPacketAsync(socket, receiveBuffer, token, IsFish);

    internal static async ValueTask<JsonDocument?> ReadPacketAsync(WebSocket socket, byte[] receiveBuffer, CancellationToken token, bool fish = false)
    {
        var result = await socket.ReceiveAsync(receiveBuffer.AsMemory(), token).ConfigureAwait(false);
        if (result.MessageType == WebSocketMessageType.Close) return null;
        if (fish && result.MessageType != WebSocketMessageType.Binary) throw InvalidEvent();
        if (result.EndOfMessage) return Decode(receiveBuffer.AsMemory(0, result.Count));
        // Google may deliver JSON in binary frames. Reassemble fragmented messages before parsing either form.
        using var message = new MemoryStream();
        while (true)
        {
            if (result.MessageType == WebSocketMessageType.Close) throw Disconnected();
            if (message.Length + result.Count > (fish ? 1024 * 1024 : MaxMessage)) throw InvalidEvent();
            message.Write(receiveBuffer, 0, result.Count);
            if (result.EndOfMessage) return Decode(message.GetBuffer().AsMemory(0, (int)message.Length));
            result = await socket.ReceiveAsync(receiveBuffer.AsMemory(), token).ConfigureAwait(false);
        }
        JsonDocument Decode(ReadOnlyMemory<byte> bytes) => fish ? FishAudioWire.Decode(bytes) : JsonDocument.Parse(bytes);
    }

    private static bool EqualsInt(JsonElement value, string key, int expected) => Field(value, key) is { ValueKind: JsonValueKind.Number } number
        && number.TryGetInt32(out var actual) && actual == expected;

    private static void CheckError(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw InvalidEvent();
        if (ReadString(root, "type") is "error" or "conversation.item.input_audio_transcription.failed" || ReadString(root, "message") == "Error"
            || Field(root, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            throw new ClientFailure("The provider rejected the microphone session.");
    }

    private static ClientFailure InvalidEvent() => new("The provider returned an invalid microphone session event.");
    private static ClientFailure Disconnected() => new("The microphone session disconnected before finishing.");
}

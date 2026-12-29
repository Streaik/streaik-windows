using Streaik.Client;
using Streaik.Vercel.Models;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private async Task RunVoiceChatAsync(RealtimeRun run, ChatTranscriber transcriber)
    {
        var microphone = run.TranscriptionMic = new WindowsMicrophone();
        run.InterruptiblePlayback = transcriber.SupportsSpeechStart;
        var utterances = new Progress<string>(text =>
        {
            if (!CurrentRealtime(run) || microphone.PlaybackMuted) return;
            if (run.Utterances.Count >= 8) { SetStatus("Wait for the assistant before speaking again."); return; }
            run.Utterances.Enqueue(text);
            _ = DrainVoiceChatAsync(run);
        });
        await run.Gateway.ListenForChatTurnsAsync(transcriber, microphone, utterances,
            transcriber.ReportsFinalUsage ? _lifetime.Token : run.Lifetime.Token,
            () => _chat.DispatcherQueue.TryEnqueue(() =>
            {
                if (!CurrentRealtime(run)) return;
                run.Listening = true;
                SetStatus("");
                RefreshChatControls();
            }), new Progress<UIMessage>(row =>
            {
                if (!CurrentRealtime(run) && !(transcriber.ReportsFinalUsage && !_closed && ReferenceEquals(_conversation, run.Conversation)
                    && ReferenceEquals(_edition.Gateway, run.Gateway))) return;
                run.Conversation.Messages.Add(row);
                SaveRealtimeConversation(run);
            }), speechStarted: () => _chat.DispatcherQueue.TryEnqueue(() =>
            {
                if (CurrentRealtime(run)) run.Playback?.Cancel();
            }), stop: run.Lifetime.Token);
    }

    private async Task DrainVoiceChatAsync(RealtimeRun run)
    {
        if (run.Native || !run.Listening || run.Dispatching || !CurrentRealtime(run)) return;
        run.Dispatching = true;
        try
        {
            // Keep unsubmitted speech out of history while the existing chat path is waiting on tools or a reply.
            while (CurrentRealtime(run) && CanSubmitSpokenChat() && run.Utterances.TryDequeue(out var text))
                await SendAsync(spoken: text);
        }
        finally { run.Dispatching = false; }
    }

    private async Task PlayVoiceReplyAsync(RealtimeRun run, AppAgentDefinition? agent, string text)
    {
        var speaker = ChatSpeech.Choose(_models, agent,
            _agentMode ? null : ResolveAppAgent(AppAgentRole.Speech)?.Definition, _speechSettings);
        if (speaker is null || !CurrentRealtime(run) || run.TranscriptionMic is not { } microphone) return;
        using var playback = CancellationTokenSource.CreateLinkedTokenSource(run.Lifetime.Token);
        run.Playback = playback;
        playback.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            using var live = speaker.Settings.Route.Resolve(speaker.Model) == SpeechRoute.WebSocket ? new SpeechLivePreview(DispatcherQueue) : null;
            var receivedAudio = false;
            if (live is not null) microphone.PlaybackMuted = !run.InterruptiblePlayback;
            var clip = await run.Gateway.GenerateSpeechAsync(speaker.Model, text, speaker.Settings, playback.Token, live is null ? null : chunk =>
            {
                receivedAudio = true;
                live.Append(chunk);
            });
            if (!CurrentRealtime(run)) return;
            if (live is not null)
            {
                live.Complete();
                if (await live.Playback.WaitAsync(playback.Token)) return;
                if (receivedAudio) throw new ClientFailure("Voice reply audio could not be played.");
                // Automatic mode may have used gateway clip synthesis without any live chunks.
            }
            using var stream = new MemoryStream(clip.Bytes, writable: false).AsRandomAccessStream();
            using var source = MediaSource.CreateFromStream(stream, clip.MediaType);
            using var player = new MediaPlayer { Source = source };
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            player.MediaEnded += (_, _) => ended.TrySetResult();
            player.MediaFailed += (_, _) => ended.TrySetException(new ClientFailure("Voice reply audio could not be played."));
            microphone.PlaybackMuted = !run.InterruptiblePlayback;
            player.Play();
            await ended.Task.WaitAsync(playback.Token);
        }
        catch (OperationCanceledException) when (playback.IsCancellationRequested) { }
        catch (Exception error) when (error is ClientFailure or IOException or InvalidOperationException or ArgumentException or System.Runtime.InteropServices.COMException)
        { if (CurrentRealtime(run)) SetStatus("Voice reply audio is unavailable."); }
        finally { run.Playback = null; microphone.PlaybackMuted = false; }
    }
}

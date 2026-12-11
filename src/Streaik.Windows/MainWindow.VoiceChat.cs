using Streaik.Client;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private async Task RunVoiceChatAsync(RealtimeRun run, ChatTranscriber transcriber)
    {
        var microphone = run.TranscriptionMic = new WindowsMicrophone();
        var utterances = new Progress<string>(text =>
        {
            if (!CurrentRealtime(run)) return;
            if (run.Utterances.Count >= 8) { SetStatus("Wait for the assistant before speaking again."); return; }
            run.Utterances.Enqueue(text);
            _ = DrainVoiceChatAsync(run);
        });
        await run.Gateway.ListenForChatTurnsAsync(transcriber, microphone, utterances, run.Lifetime.Token,
            () => _chat.DispatcherQueue.TryEnqueue(() =>
            {
                if (!CurrentRealtime(run)) return;
                run.Listening = true;
                SetStatus("");
                RefreshChatControls();
            }));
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
}

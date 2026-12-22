using Streaik.Client;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private async Task RunTelenowChatAsync(RealtimeRun run)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(run.Lifetime.Token);
        var token = lifetime.Token;
        await using var session = await run.Gateway.ConnectTelenowAsync(run.Model, token);
        using var speaker = await WindowsOmnioSpeaker.StartAsync(session.Audio, token);
        if (!CurrentRealtime(run)) return;
        run.Session = session;
        RefreshChatControls();
        var receiving = session.ReceiveTurnsAsync(new Progress<RealtimeChatUpdate>(update => OnRealtimeMessageUpdate(run, update)));
        var capture = ToggleRealtimeDeviceAsync(camera: false);
        try
        {
            if (await Task.WhenAny(receiving, speaker.Failed) == speaker.Failed)
            {
                await lifetime.CancelAsync();
                await receiving.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                throw new ClientFailure("Telenow audio output stopped unexpectedly.");
            }
            await receiving;
            if (CurrentRealtime(run)) SetStatus("The voice session ended.");
        }
        finally
        {
            run.Microphone?.Cancel();
            await capture;
        }
    }
}

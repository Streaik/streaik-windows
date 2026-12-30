using Streaik.Client;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private async Task RunPhoneAudioChatAsync(RealtimeRun run)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(run.Lifetime.Token);
        var token = lifetime.Token;
        await using IRealtimeChatSession session = run.Model.SupportsDb60()
            ? await run.Gateway.ConnectDb60Async(run.Model, token)
            : await run.Gateway.ConnectTelenowAsync(run.Model, token);
        var audio = session is Db60Chat call ? call.Audio : ((TelenowChat)session).Audio;
        using var speaker = await WindowsOmnioSpeaker.StartAsync(audio, token);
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
                throw new ClientFailure("Voice audio output stopped unexpectedly.");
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

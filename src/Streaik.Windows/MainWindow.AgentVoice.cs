using Streaik.Client;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private async Task RunAgentVoiceChatAsync(RealtimeRun run)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(run.Lifetime.Token);
        var token = lifetime.Token;
        var profile = _edition.Profile ?? throw new ClientFailure("Connect a profile before starting a voice session.");
        var toolEnabled = (run.Model.Id.StartsWith("cartesia/", StringComparison.Ordinal) || run.Model.Id.StartsWith("opperai/", StringComparison.Ordinal))
            && _preferences.ToolChoice != ChatToolChoice.None;
        var skills = toolEnabled ? await CaptureChatSkillsAsync(ModelChatRoute, profile, token) : null;
        if (!CurrentRealtime(run)) return;
        var mcp = toolEnabled ? CaptureChatMcp(ModelChatRoute, skills: skills, elicit: RealtimeElicitation(run)) : null;
        var context = new LocalToolContext(_models, _state, profile, run.Conversation.Id, (_, _) => Task.FromResult(false), _conversationLibrary);
        await using var session = await run.Gateway.ConnectAgentVoiceAsync(run.Model, mcp?.Tools ?? [], context, _preferences.ToolOutput, token, ActiveChatInstructions(run.Model));
        using var speaker = await WindowsOmnioSpeaker.StartAsync(session.Audio, token);
        if (!CurrentRealtime(run)) return;
        run.Session = session;
        RefreshChatControls();
        var updates = new Progress<RealtimeChatUpdate>(update => OnRealtimeMessageUpdate(run, update));
        var receiving = session.ReceiveTurnsAsync(updates);
        var capturing = ToggleRealtimeDeviceAsync(camera: false);
        try
        {
            if (await Task.WhenAny(receiving, speaker.Failed) == speaker.Failed)
            {
                await lifetime.CancelAsync();
                await receiving.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                throw new ClientFailure("Voice agent audio stopped unexpectedly.");
            }
            await receiving;
            if (CurrentRealtime(run) && !run.Stopping) SetStatus("The voice session ended.");
        }
        finally
        {
            run.Microphone?.Cancel();
            await capturing;
        }
    }
}

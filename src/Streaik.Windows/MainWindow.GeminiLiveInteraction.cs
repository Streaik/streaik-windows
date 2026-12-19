using Streaik.Client;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private async Task RunGeminiLiveInteractionAsync(RealtimeRun run)
    {
        var token = run.Lifetime.Token;
        var profile = _edition.Profile ?? throw new ClientFailure("Connect a profile before starting a voice session.");
        var choice = _preferences.ToolChoice;
        var route = ModelChatRoute;
        var skills = choice == ChatToolChoice.None ? null : await CaptureChatSkillsAsync(route, profile, token);
        if (!CurrentRealtime(run)) return;
        var mcp = choice == ChatToolChoice.None ? null : CaptureChatMcp(route, skills: skills, elicit: RealtimeElicitation(run));
        var context = CaptureContext(ChatTarget.Gateway);
        if (mcp is not null) context = mcp.Apply(context);
        var instructions = string.Join("\n\n", new[] { context?.SystemText(), context?.UserText(), context?.McpResourceInstructions }
            .Where(text => !string.IsNullOrWhiteSpace(text)));
        var local = new LocalToolContext(_models, _state, profile, run.Conversation.Id, (_, _) => Task.FromResult(false), _conversationLibrary);
        await using var session = await run.Gateway.ConnectGeminiLiveInteractionAsync(run.Model, run.Conversation.Messages,
            instructions, mcp?.Tools ?? [], local, _preferences.ToolOutput, token, _preferences.GoogleLiveSpeech, _preferences.Reasoning);
        using var speaker = await WindowsOmnioSpeaker.StartAsync(session.Audio, token);
        if (!CurrentRealtime(run)) return;
        run.Session = session;
        RefreshChatControls();
        var updates = new Progress<RealtimeChatUpdate>(update =>
        {
            OnRealtimeMessageUpdate(run, update);
            if (update.TurnComplete && CurrentRealtime(run)) { run.Waiting = false; RefreshChatControls(); }
        });
        _ = ToggleRealtimeDeviceAsync(camera: false);
        var receiving = session.ReceiveTurnsAsync(updates);
        if (await Task.WhenAny(receiving, speaker.Failed) == speaker.Failed)
        {
            session.Stop();
            await receiving.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw new ClientFailure("The Gemini Live audio output stopped unexpectedly.");
        }
        await receiving;
        if (CurrentRealtime(run) && !run.Stopping) SetStatus("The voice session ended.");
    }
}

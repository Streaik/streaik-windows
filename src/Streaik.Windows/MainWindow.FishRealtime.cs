using Streaik.Client;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private async Task RunFishRealtimeChatAsync(RealtimeRun run)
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
        var local = new LocalToolContext(_models, _state, profile, run.Conversation.Id, _conversationLibrary);
        if (run.Model.SupportsAmphion())
        {
            await using var live = await run.Gateway.ConnectAmphionAsync(run.Model, _chatProviderOptions.GetValueOrDefault("fourhz"),
                instructions, mcp?.Tools ?? [], local, _preferences.ToolOutput, PlayAmphionAsync, ConfirmAmphionAsync, token);
            if (!CurrentRealtime(run)) return;
            run.Session = live;
            RefreshChatControls();
            var microphone = ToggleRealtimeDeviceAsync(camera: false);
            try
            {
                await live.ReceiveTurnsAsync(new Progress<RealtimeChatUpdate>(update =>
                {
                    if (!CurrentRealtime(run)) return;
                    OnRealtimeMessageUpdate(run, update);
                    if (update.TurnComplete) { run.Waiting = false; RefreshChatControls(); }
                }));
            }
            finally { run.Microphone?.Cancel(); await microphone; }
            return;
        }
        await using var session = await run.Gateway.ConnectFishRealtimeAsync(run.Model, _chatProviderOptions.GetValueOrDefault("fishaudio"),
            instructions, mcp?.Tools ?? [], local, _preferences.ToolOutput, token);
        using var speaker = await WindowsOmnioSpeaker.StartAsync(session.Audio, token);
        if (!CurrentRealtime(run)) return;
        run.Session = session;
        RefreshChatControls();
        var updates = new Progress<RealtimeChatUpdate>(update => OnRealtimeUpdate(run, update));
        _ = ToggleRealtimeDeviceAsync(camera: false);
        var receiving = session.ReceiveTurnsAsync(updates);
        if (await Task.WhenAny(receiving, speaker.Failed) == speaker.Failed)
        {
            await run.Lifetime.CancelAsync();
            await receiving.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw new ClientFailure("The Fish Audio output stopped unexpectedly.");
        }
        await receiving;
        if (CurrentRealtime(run)) SetStatus("The voice session ended.");
    }
}

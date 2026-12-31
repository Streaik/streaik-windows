using Streaik.Client;
using Streaik.Vercel.Models;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private async Task RunToolVoiceChatAsync(RealtimeRun run)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(run.Lifetime.Token);
        var token = lifetime.Token;
        var profile = _edition.Profile ?? throw new ClientFailure("Connect a profile before starting a voice session.");
        var route = ModelChatRoute;
        var choice = _preferences.ToolChoice;
        var skills = choice == ChatToolChoice.None ? null : await CaptureChatSkillsAsync(route, profile, token);
        if (!CurrentRealtime(run)) return;
        var mcp = choice == ChatToolChoice.None ? null : CaptureChatMcp(route, skills: skills, elicit: RealtimeElicitation(run));
        var context = CaptureContext(ChatTarget.Gateway);
        if (mcp is not null) context = mcp.Apply(context);
        var instructions = string.Join("\n\n", new[] { context?.SystemText(), context?.UserText(), context?.McpResourceInstructions }
            .Where(text => !string.IsNullOrWhiteSpace(text)));
        var local = new LocalToolContext(_models, _state, profile, run.Conversation.Id, _conversationLibrary);
        var dispatcher = DispatcherQueue;
        async Task<bool> ApproveAsync(ChatToolApproval request, CancellationToken ct)
        {
            var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!dispatcher.TryEnqueue(async () =>
            {
                try
                {
                    await _realtimeElicitation.WaitAsync(ct);
                    try { answer.TrySetResult(CurrentRealtime(run) && !run.Stopping && await ShowToolApprovalAsync(request, ct)); }
                    finally { _realtimeElicitation.Release(); }
                }
                catch (Exception error) { answer.TrySetException(error); }
            })) return false;
            return await answer.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        await using IRealtimeChatSession session = run.Model.SupportsPhonic()
            ? await run.Gateway.ConnectPhonicAsync(run.Model, _chatProviderOptions.GetValueOrDefault("phonic"),
                instructions, mcp?.Tools ?? [], local, _preferences.ToolOutput, choice, _preferences.ToolPolicy, ApproveAsync, token)
            : await run.Gateway.ConnectSuisseSpeechAsync(run.Model, _chatProviderOptions.GetValueOrDefault("suissespeech"),
                instructions, mcp?.Tools ?? [], local, _preferences.ToolOutput, choice, _preferences.ToolPolicy, token);
        var audio = session is PhonicChat phonic ? phonic.Audio : ((SuisseSpeechChat)session).Audio;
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
            if (CurrentRealtime(run) && !run.Stopping) SetStatus("The voice session ended.");
        }
        finally
        {
            run.Microphone?.Cancel();
            await capture;
        }
    }

    private async Task SuisseVoiceActionAsync(Func<SuisseSpeechChat, Task> action)
    {
        if (_realtimeChat is not { Session: SuisseSpeechChat session } run || !CurrentRealtime(run)) return;
        try { await action(session); }
        catch (OperationCanceledException) when (run.Lifetime.IsCancellationRequested) { }
        catch (ClientFailure error) { if (CurrentRealtime(run)) { SetStatus(error.Message); StopRealtimeChat(); } }
    }
}

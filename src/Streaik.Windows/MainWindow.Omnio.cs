using Streaik.Client;
using Streaik.Vercel.Models;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private async Task RunOmnioChatAsync(RealtimeRun run)
    {
        var token = run.Lifetime.Token;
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
        await using var session = await run.Gateway.ConnectOmnioAsync(run.Model, run.Conversation.Messages, _chatProviderOptions.GetValueOrDefault("soniox"),
            instructions, mcp?.Tools ?? [], local,
            _preferences.ToolOutput with { }, choice, _preferences.ToolPolicy, token);
        using var speaker = await WindowsOmnioSpeaker.StartAsync(session.Audio, token);
        if (!CurrentRealtime(run)) return;
        run.Session = session;
        RefreshChatControls();
        var updates = new Progress<RealtimeChatUpdate>(update => OnRealtimeMessageUpdate(run, update));
        _ = ToggleRealtimeDeviceAsync(camera: false);
        var receiving = session.ReceiveTurnsAsync(updates);
        if (await Task.WhenAny(receiving, speaker.Failed) == speaker.Failed)
        {
            session.Stop();
            await receiving;
            throw new ClientFailure("The Omnio audio output stopped unexpectedly.");
        }
        await receiving;
        if (CurrentRealtime(run) && !run.Stopping) SetStatus("The voice session ended.");
    }

    private void OnRealtimeMessageUpdate(RealtimeRun run, RealtimeChatUpdate update)
    {
        if (!CurrentRealtime(run)) return;
        if (update.Caption is { } caption)
        {
            if (!string.IsNullOrWhiteSpace(caption) || !string.IsNullOrEmpty(run.Caption)) SetStatus(caption);
            run.Caption = caption;
        }
        if (update.Notice is { } notice) SetStatus(notice);
        if (update.Message is not { } row) return;
        var measured = PortableConversations.HasRealtimeUsage(row);

        var index = run.OmnioRows.IndexOf(row.Id);
        if (index < 0 && (row.Parts.Count > 0 || measured || row.Role == Role.user && update.Provisional))
        { index = run.OmnioRows.Count; run.OmnioRows.Add(row.Id); }
        if (row.Role == Role.user) { if (row.Parts.Count > 0) AppendUserTurn(row); }
        else if (row.Parts.Count > 0)
        {
            if (!run.OmnioReplies.TryGetValue(row.Id, out var reply))
                run.OmnioReplies.Add(row.Id, reply = AppendReply(ChatTarget.Gateway, run.Model.Id, ReplyIdentity.ProviderId(ChatTarget.Gateway, run.Model)));
            UpdateReply(reply, row, live: update.Provisional, foldTrailing: !update.Provisional);
        }
        else if (run.OmnioReplies.Remove(row.Id, out var removed))
        {
            _turns.Children.Remove(removed.Root);
            _replyViews.Remove(removed);
        }

        // Preserve event order even if an earlier speech output finishes playback after a tool/user row.
        // Provisional captions, calls and unplayed assistant text are not written to history.
        var messages = run.Conversation.Messages;
        if (!update.Provisional && index >= 0)
        {
            var existing = messages.FindIndex(item => item.Id == row.Id);
            if (row.Parts.Count == 0 && !measured) { if (existing >= 0) { messages.RemoveAt(existing); SaveRealtimeConversation(run); } }
            else
            {
                if (measured && !row.Metadata!.ContainsKey("model")) row.Metadata["model"] = run.Model.Id;
                if (existing >= 0) { messages[existing] = row; }
                else
                {
                    var later = run.OmnioRows.Skip(index + 1).ToHashSet(StringComparer.Ordinal);
                    var next = messages.FindIndex(item => later.Contains(item.Id));
                    if (next < 0) messages.Add(row); else messages.Insert(next, row);
                }
                SaveRealtimeConversation(run);
            }
        }
        PlaceComposer(); FollowTranscript();
    }
}

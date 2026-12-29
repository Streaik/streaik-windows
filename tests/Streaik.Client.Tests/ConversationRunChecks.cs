using Streaik.Client;
using Streaik.Vercel.Models;

internal static class ConversationRunChecks
{
    public static async Task RunAsync()
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var now = DateTimeOffset.Parse("2026-03-29T11:10Z");
        foreach (var (frequency, due, next) in new[]
        {
            ("Once", "2026-03-22T01:30Z", (string?)null),
            ("Hourly", "2026-03-29T10:30Z", "2026-03-29T11:30Z"),
            ("Daily", "2026-03-29T01:30Z", "2026-03-30T00:30Z"),
            ("Weekly", "2026-03-29T01:30Z", "2026-04-05T00:30Z")
        })
        {
            var rule = ConversationSchedule.Parse($"{frequency}|2026-03-22T02:30|Europe/Amsterdam")!;
            var occurrence = rule.Occurrence(null, now);
            Check(occurrence == DateTimeOffset.Parse(due).ToUnixTimeMilliseconds());
            Check(rule.Occurrence(occurrence, now) == (next is null ? null : DateTimeOffset.Parse(next).ToUnixTimeMilliseconds()));
        }
        Check(ConversationSchedule.Parse("Daily|2026-10-24T02:30|Europe/Amsterdam")!.Occurrence(null,
            DateTimeOffset.Parse("2026-10-25T01:05Z")) == DateTimeOffset.Parse("2026-10-25T00:30Z").ToUnixTimeMilliseconds());
        Check(ConversationSchedule.Parse("Hourly|2026-02-31T12:00|UTC") is null);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var state = new LocalState(directory.FullName);
            var library = new ConversationLibrary(state, "test");
            var chat = new Conversation { Schedule = "Hourly|2026-03-22T02:30|UTC", ScheduleRoute = new("gateway", "/api/chat"),
                Messages = [PortableConversations.Message(Role.user, [new TextUIPart { Text = "scheduled" }], timestamp: now)] };
            await library.SaveAsync(chat, lifetime.Token);
            var stale = (await library.FindAsync(chat.Id, lifetime.Token))!;
            var at = ConversationSchedule.Parse(chat.Schedule)!.Occurrence(null, now);
            await library.UpdateScheduleAsync(chat, at, lifetime.Token);
            try { await library.UpdateScheduleAsync(stale, at, lifetime.Token); Check(false); }
            catch (IOException) { Check(stale.ScheduleLast is null); }
            Check((await library.FindAsync(chat.Id, lifetime.Token))!.ScheduleLast == at);
            await library.UpdateScheduleAsync(chat, null, lifetime.Token);
            Check((await library.FindAsync(chat.Id, lifetime.Token))!.Schedule is null);
            var imported = new Conversation { Schedule = "Once|2026-01-01T10:00|UTC", Messages = chat.Messages };
            Check(state.Add("test", imported) && state.Find("test", imported.Id)!.Schedule is null);
        }
        finally { directory.Delete(recursive: true); }
        var runs = new ConversationRuns();
        var a = runs.Start(new Conversation(), lifetime.Token)!;
        var b = runs.Start(new Conversation(), lifetime.Token)!;
        Check(runs.Start(new Conversation { Id = a.Conversation.Id }, lifetime.Token) is null);
        Check(runs.Active.Count() == 2);
        a.Reply = new(null, ChatTarget.Gateway, DateTimeOffset.UtcNow);
        a.Reply.PrependDecision(new TextUIPart { Text = "partial" });
        a.Progress = "running";
        var resumed = runs.Find(a.Conversation.Id)!;
        Check(resumed.Progress == "running" && PortableConversations.Text(resumed.Reply!.Snapshot(false)) == "partial");

        var presented = 0;
        var review = a.RequestInputAsync(_ => Task.FromResult(++presented), lifetime.Token);
        b.Attach(true);
        Check(a.WaitingForInput && !b.WaitingForInput && !review.IsCompleted && presented == 0);
        b.Attach(false);
        resumed.Attach(true);
        Check(await review == 1 && !a.WaitingForInput);
        resumed.Attach(true);
        Check(presented == 1);

        var pending = b.RequestInputAsync(_ => Task.FromResult(++presented), lifetime.Token);
        b.Cancellation.Cancel();
        try { await pending; throw new Exception("A cancelled form was presented."); }
        catch (OperationCanceledException) { }
        Check(!b.WaitingForInput && !a.Cancellation.IsCancellationRequested && presented == 1);
        runs.Finish(b);
        var retry = runs.Start(b.Conversation, lifetime.Token)!;
        runs.Finish(b);
        Check(runs.Find(b.Conversation.Id) == retry);
        runs.Finish(retry);
        resumed.Attach(false);
        var detached = resumed.RequestInputAsync(_ => Task.FromResult(++presented), CancellationToken.None);
        lifetime.Cancel();
        try { await detached; throw new Exception("Shutdown left a request alive."); }
        catch (OperationCanceledException) { }
        runs.Finish(a);
        Check(!runs.Active.Any() && presented == 1);

        static void Check(bool value)
        {
            if (!value) throw new Exception("Conversation run isolation failed.");
        }
    }
}

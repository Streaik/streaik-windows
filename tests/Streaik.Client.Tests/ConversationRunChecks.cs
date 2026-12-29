using Streaik.Client;
using Streaik.Vercel.Models;

internal static class ConversationRunChecks
{
    public static async Task RunAsync()
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(10));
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

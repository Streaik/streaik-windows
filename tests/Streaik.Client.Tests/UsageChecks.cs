using System.Text.Json;
using Streaik.Client;

internal static class UsageChecks
{
    internal static void Run()
    {
        using var sample = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "usage.json")));
        var records = sample.RootElement.GetProperty("conversations").EnumerateArray().Select(record => PortableConversations.Read(record, allowEmpty: true)).ToArray();
        var before = records.Select(PortableConversations.Write).ToArray();
        var usage = UsageAnalytics.Build(records, timeZone: TimeZoneInfo.Utc);
        Require(usage.Conversations == 4 && usage.Messages == 8 && usage.AgenticScore == 75, "history and Agentic parity");
        Require(usage.DailyMessages["2026-12-10"] == 1 && usage.DailyMessages["2026-12-11"] == 1 && usage.HourCounts["00"] == 1, "activity buckets");
        Require(usage.TotalCost == .125 && usage.MessagesWithCost == 2, "legacy cost fallback and canonical zero");
        Require(usage.TotalTokens == 29 && usage.InputTokens == 12 && usage.OutputTokens == 8 && usage.MessagesWithUsage == 3, "token aliases and missing usage");
        Require(usage.MessageFacts.Single(f => f.MessageId == "a1").Ttft == 0, "canonical timing zero");
        Require(usage.ToolStats["lookup"].Success == 1 && usage.AttachmentTypeCounts["image"] == 1 && usage.MessagesWithStructuredOutput == 1, "saved parts");
        Require(usage.AgentStats["Researcher"].Count == 1 && usage.ModelStats["echo/example"].Count == 2, "imported agent and model counts");
        Require(records.Select(PortableConversations.Write).SequenceEqual(before), "no changes to portable records");
        Require(UsageAnalytics.Build(records[2..]).AgenticScore is null && UsageAnalytics.Build(records[..1]).AgenticScore == 100, "unanswered and perfect histories");
        var exchange = records[0].Messages.Skip(1).ToArray();
        Require(UsageAnalytics.Build([new() { Messages = Enumerable.Range(0, 5).SelectMany(_ => exchange).ToList() }]).AgenticScore == 20, "five-turn score");
        Require(UsageAnalytics.Build([new() { Messages = exchange.Reverse().ToList() }]).AgenticScore is null, "assistant without a preceding user");

        var media = sample.RootElement.GetProperty("media");
        MediaUsage Read(string key, ContentCollection kind)
        {
            var items = media.GetProperty(key).EnumerateArray().Select(record => MediaUsage.FromDocument(kind, record)).ToArray();
            var costs = items.Where(item => item.Cost is not null).ToArray();
            return new(items.Sum(item => item.Count), items.Sum(item => item.Priced), costs.Length == 0 ? null : costs.Sum(item => item.Cost),
                items.Sum(item => item.Completed), items.Sum(item => item.Pending), items.Sum(item => item.Failed));
        }
        Require(Read("images", ContentCollection.Images) == new MediaUsage(4, 3, .75), "batch takes priority over overlapping image prices");
        Require(Read("speech", ContentCollection.Speech).Cost == 0 && Read("transcriptions", ContentCollection.Transcriptions).Cost == .125, "standalone audio prices");
        Require(Read("videos", ContentCollection.Videos) == new MediaUsage(3, 0, null, 1, 1, 1), "video job statuses and unavailable price");
    }

    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException("Usage: " + message);
    }
}

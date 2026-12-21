using System.Globalization;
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
        CheckModelCosts();
    }

    private static void CheckModelCosts()
    {
        static object Assistant(string id, string model, double? cost = null, int? totalTokens = null, string? day = null, string? author = null) => new
        {
            id, role = "assistant", parts = Array.Empty<object>(), metadata = new
            {
                model, author, timestamp = day is null ? null : $"2026-12-{day}T08:00:00Z", providerMetadata = new { gateway = new { cost, usage = new { totalTokens } } }
            }
        };
        var records = new[] { Assistant("a1", "a/shared", .125, 250_000, "01"), Assistant("a2", "a/shared", 0, 250_000, "02"),
            Assistant("a3", "a/shared", totalTokens: 9_000_000, day: "03"), Assistant("a4", "a/shared", .375, day: "02"),
            Assistant("a5", "a/shared", .5), Assistant("tiny", "b/shared", .001, day: "02"), Assistant("free", "c/free", 0, 50, "03"),
            Assistant("missing", "d/missing"), Assistant("agent", "a/shared", 9, 50, "03", "Researcher") };
        var conversation = PortableConversations.Read(JsonSerializer.SerializeToElement(new { id = "models", messages = records }), allowEmpty: true);
        var usage = UsageAnalytics.Build([conversation], timeZone: TimeZoneInfo.Utc);
        var (total, rows) = ModelCosts.Build(usage.MessageFacts);
        Require(rows.Select(row => row.Model).SequenceEqual(["a/shared", "b/shared", "c/free", "d/missing"]), "ranked provider-qualified models, excluding agents");
        Require(total == new ModelCosts.Metrics(8, 6, 1.001, 1.001 / 6, .125 / 500_050 * 1_000_000) && total.Coverage == .75, "model-only totals and paired rates");
        Require(rows[0].Metrics == new ModelCosts.Metrics(5, 4, 1, .25, .25) && rows[0].Share == 1 / 1.001, "partial reporting and undated model cost");
        Require(rows[1].Metrics.PerMillion is null && rows[2].Metrics.PerMillion == 0 && rows[2].Share == 0, "free versus insufficient token coverage");
        Require(rows[3].Metrics.Cost is null && rows[3].Metrics.Coverage == 0 && rows[3].Share is null, "unreported cost stays absent");
        Require(ModelCosts.Build(usage.MessageFacts.Where(f => f.MessageId == "free")).Rows[0].Share is null, "share undefined with no spend");
        var (labels, series) = ModelCosts.Timeline(rows[..3]);
        Require(labels.SequenceEqual(["2026-12-01", "2026-12-02", "2026-12-03"]) && series[0].Values.SequenceEqual([.125, .5, .5])
            && series[1].Values.SequenceEqual([0, .001, .001]) && series[2].Values.SequenceEqual([0d, 0d, 0d]), "aligned trend only adds dated reported costs");
        var byDay = Enumerable.Range(0, 68).ToDictionary(i => new DateOnly(2026, 1, 1).AddDays(i).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), _ => 1d);
        (labels, series) = ModelCosts.Timeline([rows[0] with { ByDay = byDay }]);
        Require(labels.SequenceEqual(["2026-01", "2026-02", "2026-03"]) && series[0].Values.SequenceEqual([31d, 59d, 68d]), "long trend keeps full history");
        var nl = CultureInfo.GetCultureInfo("nl-NL");
        Require(UsageFormatting.ReportedCost(null, nl) == "—" && UsageFormatting.ReportedCost(0, nl) == "0"
            && UsageFormatting.ReportedCost(.0049, nl) == "0,00>" && UsageFormatting.ReportedCost(.005, nl) == "0,01"
            && UsageFormatting.ReportedCost(1234.125, CultureInfo.GetCultureInfo("en-US")) == "1,234.13", "locale-aware currency-free display");
    }

    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException("Usage: " + message);
    }
}

namespace Streaik.Client;

public static class ModelCosts
{
    public sealed record Metrics(int Requests, int Reported, double? Cost, double? Average, double? PerMillion)
    {
        public double? Coverage => Requests > 0 ? (double)Reported / Requests : null;
    }
    public sealed record Row(string Model, Metrics Metrics, double? Share, IReadOnlyDictionary<string, double> ByDay);
    public sealed record Summary(Metrics Total, Row[] Rows);
    public sealed record Series(string Name, double[] Values);

    private sealed class Totals
    {
        public int Requests, Reported;
        public double Spend, PairedCost, PairedTokens;
        public Dictionary<string, double> ByDay { get; } = new(StringComparer.Ordinal);

        public void Add(UsageMessageFact fact)
        {
            Requests++;
            if (fact.ReportedCost is not { } cost) return;
            Reported++;
            Spend += cost;
            if (double.IsFinite(fact.Tokens) && fact.Tokens > 0)
            {
                PairedTokens += fact.Tokens;
                PairedCost += cost;
            }
        }

        public Metrics Measure() => new(Requests, Reported, Reported > 0 ? Spend : null,
            Reported > 0 ? Spend / Reported : null, PairedTokens > 0 ? PairedCost / PairedTokens * 1_000_000 : null);
    }

    public static Summary Build(IEnumerable<UsageMessageFact> facts)
    {
        var total = new Totals();
        var groups = new Dictionary<string, Totals>(StringComparer.Ordinal);
        foreach (var fact in facts)
        {
            if (fact.EntityKind != "model" || fact.ModelKey is not { Length: > 0 } key) continue;
            if (!groups.TryGetValue(key, out var group)) groups[key] = group = new();
            total.Add(fact);
            group.Add(fact);
            if (fact.Day is { } day && fact.ReportedCost is { } cost) group.ByDay[day] = group.ByDay.GetValueOrDefault(day) + cost;
        }
        return new(total.Measure(), groups.Select(pair => new Row(pair.Key, pair.Value.Measure(),
            pair.Value.Reported > 0 && total.Spend > 0 ? pair.Value.Spend / total.Spend : null, pair.Value.ByDay))
            .OrderByDescending(row => row.Metrics.Cost).ThenBy(row => row.Model, StringComparer.Ordinal).ToArray());
    }

    public static (string[] Labels, Series[] Series) Timeline(IReadOnlyList<Row> rows)
    {
        var days = rows.SelectMany(row => row.ByDay.Keys).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var labels = days;
        static string Bucket(string day, int width) => width switch
        {
            0 => "—", >= 4 => day[..width], _ => day[..width].PadRight(4, '0') + "s"
        };
        int width = 10;
        foreach (var next in new[] { 7, 4, 3, 2, 1, 0 })
        {
            if (labels.Length <= 60) break;
            width = next;
            labels = days.Select(day => Bucket(day, width)).Distinct(StringComparer.Ordinal).ToArray();
        }
        var series = rows.Select(row =>
        {
            var sums = row.ByDay.GroupBy(pair => Bucket(pair.Key, width)).ToDictionary(g => g.Key, g => g.Sum(pair => pair.Value));
            // Cumulative reported spend does not treat an unreported request as a free request.
            double running = 0;
            return new Series(row.Model, labels.Select(label => running += sums.GetValueOrDefault(label)).ToArray());
        }).ToArray();
        return (labels, series);
    }
}

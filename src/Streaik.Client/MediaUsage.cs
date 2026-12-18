using System.Text.Json;
using static Streaik.Client.PortableConversations;

namespace Streaik.Client;

public sealed record MediaUsage(int Count, int Priced, double? Cost, int Completed = 0, int Pending = 0, int Failed = 0)
{
    public static MediaUsage FromDocument(ContentCollection kind, JsonElement document) => kind switch
    {
        ContentCollection.Images => FromImageDocument(Value(document, "imageResponse")),
        ContentCollection.Speech => One(Price(Value(document, "gatewayCost"))),
        ContentCollection.Transcriptions => One(Price(Value(Gateway(Value(document, "transcript")), "cost"))),
        ContentCollection.Videos => Video(PortableConversations.String(document, "status"),
            Price(Value(document, "gatewayCost")) ?? Price(Value(Gateway(document), "cost"))),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static MediaUsage FromImageDocument(JsonElement response) => Images(Value(response, "images") is { ValueKind: JsonValueKind.Array } images
        ? Enumerable.Range(0, images.GetArrayLength()) : [], Value(response, "providerMetadata"));

    internal static MediaUsage Images(IEnumerable<int> outputIndices, JsonElement providers)
    {
        var indices = outputIndices.ToArray();
        var gateway = Value(providers, "gateway");
        if (indices.Length > 0 && Price(Value(gateway, "cost")) is { } batch) return new(indices.Length, indices.Length, batch);
        var prices = Value(gateway, "images");
        return Sum(indices.Select(i => One(prices.ValueKind == JsonValueKind.Array && i < prices.GetArrayLength()
            ? Price(Value(prices[i], "cost")) : null)));
    }

    private static JsonElement Gateway(JsonElement document) => Value(Value(document, "providerMetadata"), "gateway");
    private static double? Price(JsonElement value) => value.ValueKind == JsonValueKind.Number ? UsageAnalytics.Nonnegative(value) : null;
    internal static MediaUsage One(decimal? cost) => One(cost is >= 0 ? (double)cost.Value : null);
    private static MediaUsage One(double? cost) => new(1, cost is null ? 0 : 1, cost);
    internal static MediaUsage Video(string? status, double? cost = null) => new(1, cost is null ? 0 : 1, cost,
        status == "completed" ? 1 : 0, status == "pending" ? 1 : 0, status == "error" ? 1 : 0);

    internal static MediaUsage Sum(IEnumerable<MediaUsage> records)
    {
        int count = 0, priced = 0, completed = 0, pending = 0, failed = 0;
        double? cost = null;
        foreach (var record in records)
        {
            count += record.Count; priced += record.Priced; completed += record.Completed; pending += record.Pending; failed += record.Failed;
            if (record.Cost is { } price) cost = (cost ?? 0) + price;
        }
        return new(count, priced, cost is { } total && double.IsFinite(total) ? total : null, completed, pending, failed);
    }
}

/// <summary>Reads saved reports, not the gallery or generation job lifecycle.</summary>
public sealed class MediaUsageLibrary(LocalState state, string profile, ContentClient? central)
{
    public async Task<MediaUsage> ReadAsync(ContentCollection collection, CancellationToken token)
    {
        if (central is not null)
            return MediaUsage.Sum(await central.ListAsync(collection, record => MediaUsage.FromDocument(collection, record.Document), token).ConfigureAwait(false));
        switch (collection)
        {
            case ContentCollection.Images: return await state.ImageLibrary(profile).ReadUsageAsync(token).ConfigureAwait(false);
            case ContentCollection.Speech: return MediaUsage.Sum((await state.SpeechLibrary(profile).ListAsync(token).ConfigureAwait(false))
                .Select(clip => MediaUsage.One(clip.GatewayCost)));
            case ContentCollection.Transcriptions: return MediaUsage.Sum((await state.TranscriptionLibrary(profile).ListAsync(token).ConfigureAwait(false))
                .Select(item => MediaUsage.One(item.Transcript.GatewayCost)));
            case ContentCollection.Videos:
                var totals = new List<MediaUsage>();
                foreach (var library in state.VideoLibraries(profile))
                {
                    token.ThrowIfCancellationRequested();
                    totals.Add(MediaUsage.Sum((await library.ListAsync(token).ConfigureAwait(false)).Select(job =>
                        MediaUsage.Video(job.Operation is not null ? "pending" : job.Error is not null ? "error" : "completed"))));
                }
                return MediaUsage.Sum(totals);
            default: throw new ArgumentOutOfRangeException(nameof(collection));
        }
    }
}

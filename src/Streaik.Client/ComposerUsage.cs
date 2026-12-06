using Streaik.Vercel.Models;
using static Streaik.Client.PortableConversations;

namespace Streaik.Client;

public readonly record struct ComposerUsage
{
    private double CostSum { get; init; }
    private int PricedEntries { get; init; }
    public double? Cost => PricedEntries > 1 && double.IsFinite(CostSum) ? CostSum : null;
    public double? TokensUsed { get; private init; }
    public string? ModelId { get; private init; }

    public static ComposerUsage From(IEnumerable<UIMessage> messages)
    {
        var usage = new ComposerUsage();
        foreach (var message in messages) usage = usage.Include(message);
        return usage;
    }

    public ComposerUsage Include(UIMessage message)
    {
        if (message.Role != Role.assistant) return this;
        var reply = ReplyUsage.From(message);
        var usage = reply.Total is { } tokens ? this with { TokensUsed = tokens, ModelId = MetadataString(message, "model") } : this;
        usage = usage.AddCost(reply.Cost);
        foreach (var part in message.Parts)
        {
            if (!LocalToolWire.IsInvocation(part)) continue;
            var tool = Element(part);
            if (String(tool, "state") != "output-available" || !tool.TryGetProperty("toolCallId", out _)) continue;
            usage = usage.AddCost(ReplyUsage.Number(Value(Value(Value(Value(tool, "output"), "_meta"), "gateway"), "cost")));
        }
        return usage;
    }

    private ComposerUsage AddCost(double? cost) => cost is { } value
        ? this with { CostSum = CostSum + value, PricedEntries = PricedEntries + 1 } : this;
}

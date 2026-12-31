using System.Globalization;
using System.Text;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Client.PortableConversations;

namespace Streaik.Client;

public abstract record ReplyGroup(int Start);
public sealed record ReplyText(int Start, string Text) : ReplyGroup(Start);
public sealed record ReplyActivity(int Start, IReadOnlyList<ActivityPage> Pages) : ReplyGroup(Start);

public sealed record ActivityPage(int Index, string Title, string? Reasoning, string? Status,
    string? Error, JsonElement Input, JsonElement Output, EditorMarkdown? Markdown = null, double? Cost = null, string? ApprovalSignature = null);

/// <summary>Display only: projecting a portable message does not modify history or make tools actionable.</summary>
public static class ChatTranscript
{
    // Windows stores tool continuations as separate requests. A request ending in
    // activity is still part of the same reply, not a new assistant header.
    public static IEnumerable<IReadOnlyList<UIMessage>> Turns(IEnumerable<UIMessage> messages)
    {
        List<UIMessage> rounds = [];
        foreach (var message in messages)
        {
            if (message.Parts.Count == 0 && HasRealtimeUsage(message)) continue;
            if (message.Role != Role.assistant || HasRealtimeUsage(message))
            {
                if (rounds.Count != 0) yield return rounds;
                rounds = [];
                yield return [message];
                continue;
            }

            rounds.Add(message);
            if (message.Parts.LastOrDefault(IsVisiblePart)?.Type == "text")
            {
                yield return rounds;
                rounds = [];
            }
        }
        if (rounds.Count != 0) yield return rounds;

        static bool IsVisiblePart(UIMessagePart part) => part.Type switch
        {
            "text" => !string.IsNullOrEmpty(String(Element(part), "text")),
            "reasoning" => !string.IsNullOrWhiteSpace(String(Element(part), "text")),
            _ => part.Type == "dynamic-tool" || part.Type.StartsWith("tool-", StringComparison.Ordinal)
        };
    }

    public static IReadOnlyList<ReplyGroup> Group(UIMessage message, bool showDecisions, bool foldTrailingActivity) =>
        Group([message], showDecisions, foldTrailingActivity);

    public static IReadOnlyList<ReplyGroup> Group(IEnumerable<UIMessage> rounds, bool showDecisions, bool foldTrailingActivity)
    {
        var groups = new List<ReplyGroup>();
        List<ActivityPage>? pages = null;
        var text = new StringBuilder();
        var textStart = 0;

        // Index before filtering so a selected page survives decision toggles and new rounds.
        foreach (var (index, part) in rounds.SelectMany(round => round.Parts).Index())
        {
            var value = Element(part);
            var body = String(value, "text");
            if (part.Type == "text" && !string.IsNullOrEmpty(body))
            {
                if (text.Length == 0) textStart = index;
                pages = null;
                text.Append(body);
                continue;
            }

            ActivityPage? page = null;
            if (part.Type == "reasoning" && !string.IsNullOrWhiteSpace(body))
                page = new(index, "Reasoning", body, null, null, default, default);
            else if ((part.Type == "dynamic-tool" || part.Type.StartsWith("tool-", StringComparison.Ordinal))
                && String(value, "toolCallId") is { Length: > 0 })
            {
                var decision = ChatDecisions.ActivityLabel(value);
                if (decision is not null && !showDecisions) continue;
                var toolName = part.Type == "dynamic-tool" ? String(value, "toolName") ?? "" : part.Type[5..];
                var name = FirstNonempty(String(value, "title"), toolName) ?? "Tool";
                var input = Value(value, "input");
                var output = Value(value, "output");
                var approval = Value(value, "approval");
                var approved = Value(approval, "approved").ValueKind;
                var state = String(value, "state");
                var status = (approved, state) switch
                {
                    (JsonValueKind.False, _) or (_, "output-denied") => "Declined",
                    _ when decision is not null && Value(output, "fallback").ValueKind == JsonValueKind.True => "Fallback used",
                    _ when ToolOutputView.IsErrorResult(output) || toolName == EditorTools.ApplyPatch && String(output, "status") == "failed" => "Tool failed",
                    (_, "input-streaming") => "Preparing tool",
                    (_, "input-available") => "Tool requested",
                    (_, "input-error" or "output-error") => "Tool failed",
                    (_, "approval-requested") => "Awaiting approval",
                    (_, "approval-responded") => "Approved",
                    (_, "output-available") => "Completed",
                    _ => null
                };
                var signature = state == "output-available" && approved == JsonValueKind.True ? String(approval, "signature") : null;
                page = new(index, decision ?? name, null, status, String(value, "errorText"), input, output,
                    EditorMarkdown.From(value, toolName, input, output), ReplyUsage.ToolCost(value), string.IsNullOrWhiteSpace(signature) ? null : signature);
            }

            if (page is null) continue; // Step boundaries and other ineligible parts don't split groups.
            FlushText();
            if (pages is null)
            {
                pages = [];
                groups.Add(new ReplyActivity(index, pages));
            }
            pages.Add(page);
        }
        FlushText();

        if (foldTrailingActivity && groups.Count >= 2 && groups[^1] is ReplyActivity trailing && groups[^2] is ReplyText finalText)
        {
            if (groups.Count >= 3 && groups[^3] is ReplyActivity preceding)
            {
                groups[^3] = preceding with { Pages = [.. preceding.Pages, .. trailing.Pages] };
                groups.RemoveAt(groups.Count - 1);
            }
            else
            {
                groups[^2] = trailing;
                groups[^1] = finalText;
            }
        }
        return groups;

        void FlushText()
        {
            if (text.Length == 0) return;
            groups.Add(new ReplyText(textStart, text.ToString()));
            text.Clear();
        }
    }

    private static string? FirstNonempty(string? first, string? second) => !string.IsNullOrWhiteSpace(first) ? first
        : !string.IsNullOrWhiteSpace(second) ? second : null;

}

public sealed record ReplyUsage(double? Input, double? Output, double? Total, double? Cost, double? TimeToFirstToken, double? TokensPerSecond)
{
    public static ReplyUsage ForRounds(IEnumerable<UIMessage> rounds) => rounds.Select(From).Aggregate((previous, current) => new(
        Add(previous.Input, current.Input), Add(previous.Output, current.Output), Add(previous.Total, current.Total),
        Add(previous.Cost, current.Cost), current.TimeToFirstToken ?? previous.TimeToFirstToken,
        current.TokensPerSecond ?? previous.TokensPerSecond));

    private static double? Add(double? left, double? right) => left + right ?? left ?? right;

    public static ReplyUsage From(UIMessage message)
    {
        JsonElement Field(string key) => message.Metadata?.GetValueOrDefault(key) switch
        {
            JsonElement json => json,
            { } value => JsonSerializer.SerializeToElement(value, ChatWire.Json),
            _ => default
        };

        var usage = Field("usage");
        var input = Number(Value(usage, "promptTokens"));
        var output = Number(Value(usage, "completionTokens"));
        var total = Number(Value(usage, "totalTokens")) ?? Number(Field("totalTokens"));
        if (total is null && input is { } i && output is { } o && double.IsFinite(i + o)) total = i + o;

        var gateway = Value(Field("providerMetadata"), "gateway");
        var legacy = Field("gateway");
        var metrics = gateway.ValueKind == JsonValueKind.Object ? gateway : legacy;
        var cost = Number(Value(gateway, "cost")) ?? Number(Value(legacy, "cost")) ?? Number(Field("cost"));
        return new(input, output, total, cost, Number(Value(metrics, "ttft")), Number(Value(metrics, "tps")));
    }

    internal static double? ToolCost(JsonElement part) => String(part, "state") == "output-available" && part.TryGetProperty("toolCallId", out _)
        ? Number(Value(Value(Value(Value(part, "output"), "_meta"), "gateway"), "cost")) : null;

    internal static double? Number(JsonElement value)
    {
        double amount = 0;
        return (value.ValueKind switch
        {
            JsonValueKind.Number => value.TryGetDouble(out amount),
            JsonValueKind.String => double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out amount),
            _ => false
        }) && double.IsFinite(amount) && amount >= 0 ? amount : null;
    }
}

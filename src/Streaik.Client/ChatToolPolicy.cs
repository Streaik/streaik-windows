using Streaik.Vercel.Models;

namespace Streaik.Client;

public sealed record ChatToolPolicy
{
    public int? MaxToolCalls { get; init; }
    public string[] StopTools { get; init; } = [];
    internal bool IsConfigured => MaxToolCalls is > 0 || StopTools.Length > 0;

    public bool CanRequire(IEnumerable<string> activeTools) => MaxToolCalls is > 0 || StopTools.Intersect(activeTools, StringComparer.Ordinal).Any();

    internal ChatToolPolicy ForTools(IEnumerable<LocalTool> tools)
    {
        var stop = StopTools.ToHashSet(StringComparer.Ordinal);
        return this with { StopTools = tools.Where(tool => stop.Contains(tool.SettingsKey ?? tool.Name)).Select(tool => tool.Name).ToArray() };
    }

    public ChatToolChoice EffectiveChoice(ChatToolChoice choice, IEnumerable<string> activeTools) =>
        choice == ChatToolChoice.Required && !CanRequire(activeTools) ? ChatToolChoice.Automatic : choice;

    public ChatToolPolicy Normalized() => this with
    {
        MaxToolCalls = MaxToolCalls is > 0 ? MaxToolCalls : null,
        StopTools = (StopTools ?? []).Where(name => !string.IsNullOrWhiteSpace(name)).Select(name => name.Trim())
            .Distinct(StringComparer.Ordinal).ToArray()
    };
}

internal sealed class ChatToolProgress(ChatToolPolicy policy, IEnumerable<string> history)
{
    private readonly HashSet<string> seen = new(history, StringComparer.Ordinal);
    private int completed;
    internal bool Stopped { get; private set; }

    internal bool Observe(IEnumerable<UIMessagePart> parts, ClientAsyncToolRun? asyncTools = null)
    {
        var pending = asyncTools?.PendingIds();
        foreach (var call in LocalToolWire.Invocations(parts))
        {
            if (ProviderInputForm.IsCall(call)) continue;
            if (call.State is "output-available" or "output-error" or "approval-responded" or "output-denied" && pending?.Contains(call.ToolCallId) != true)
                Complete(call.ToolCallId, LocalToolWire.Name(call));
        }
        if (asyncTools is not null)
            foreach (var (id, name) in asyncTools.DeliveredCalls()) Complete(id, name);
        return Stopped;
    }

    private void Complete(string id, string name)
    {
        if (string.IsNullOrEmpty(id) || !seen.Add(id)) return;
        completed++;
        if (policy.MaxToolCalls is { } limit && completed >= limit || policy.StopTools.Contains(name, StringComparer.Ordinal)) Stopped = true;
    }
}

using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using static Streaik.Client.AnthropicChatOptions;

namespace Streaik.Windows;

/// <summary>WinUI port of Streaik Web's Anthropic Chat form. The draft uses native JSON throughout.</summary>
internal sealed partial class AnthropicChatSettingsForm : IChatProviderForm
{
    private static readonly (string, string)[] CacheTtls = [("5m", "5 minutes"), ("1h", "1 hour")];
    private static readonly string[] BetaOptions =
    [
        McpClientBeta, "interleaved-thinking-2025-05-14", ContextManagementBeta,
        "model-context-window-exceeded-2025-08-26", "fast-mode-2026-02-01", "mid-conversation-tool-changes-2026-07-01",
        "managed-agents-2026-04-01", "task-budgets-2026-03-13", "server-side-fallback-2026-07-01", AdvisorBeta,
        "cache-diagnosis-2026-04-07", "thinking-display-updates-2026-08-18", "mid-conversation-system-clear-at-2026-08-21",
        "mid-conversation-output-config-2026-07-01", "thinking-binding-controls-2026-08-01", CompactionBeta, "inline-tools-2026-09-15", ThinkingTitlesBeta,
        ResumptionBeta, ThinkingTokenCountBeta
    ];

    private readonly ChatProviderFormContext _context;
    private readonly ChatProviderFields _fields;
    private readonly NativeField _root;
    public FrameworkElement View => _fields.Panel;
    public JsonObject Draft { get; }

    public AnthropicChatSettingsForm(ChatProviderFormContext context)
    {
        _context = context;
        Draft = (JsonObject)context.Options.DeepClone();
        _root = new(() => Draft, _ => throw new InvalidOperationException());
        _fields = new(new StackPanel { Spacing = 12 }, Change);

        _fields.Integer("Maximum output tokens", Option("max_tokens"), 1, int.MaxValue, defaultValue: DefaultMaxTokens);
        Cache(_fields, Option("cache_control"), "Cache", topLevel: true);
        Resumption(); Compaction(); Thinking(); Output(); Container();
        Tools(); ContextManagement(); SessionBudget(); Other(); Headers();
    }

    private void Change(Action edit)
    {
        if (_context.Cancellation.IsCancellationRequested) return;
        edit();
        _fields.Refresh();
        _context.Changed();
    }

    private NativeField Option(string key) => _root.At(key);
    private ChatProviderFields Card(string key, string title, bool expanded = false) => _fields.Card("Anthropic_" + key, title, expanded: expanded);
    private ChatProviderFields ToggleCard(string key, string title, Func<bool> enabled, Action<bool> set, Func<bool>? canToggle = null) =>
        _fields.Card("Anthropic_" + key, title, _fields.Toggle("Configure " + title, enabled, set, add: false, enabled: canToggle));

    private void OptionalCard(string key, string title, NativeField field, Func<JsonObject> starter,
        Action<ChatProviderFields, NativeField> build) =>
        ToggleCard(key, title, () => field.Object is not null, on => field.Write(on ? starter() : null))
            .ObjectEditor(field, starter, build);

    // Keep optional child objects sparse without dropping unrelated native fields.
    private static NativeField Child(NativeField parent, string key)
    {
        var field = parent.At(key);
        return new(field.Read, next =>
        {
            field.Write(next);
            if (next is null && parent.Object is { Count: 0 }) parent.Write(null);
        });
    }

    private static void Choice(ChatProviderFields fields, string label, NativeField field, params (string, string)[] choices) =>
        fields.Choice(label, () => field.Text, next => field.Write(next), choices);

    private static void BooleanChoice(ChatProviderFields fields, string label, NativeField field) =>
        fields.Choice(label, () => field.Flag switch { true => "true", false => "false", _ => null },
            next => field.Write(next is null ? null : JsonValue.Create(next == "true")), [("true", "Enabled"), ("false", "Disabled")]);

    private void Cache(ChatProviderFields fields, NativeField cache, string label, bool topLevel = false)
    {
        bool Active() => cache.Object is not null;
        void Set(bool enabled) => cache.Write(enabled ? new JsonObject { ["type"] = "ephemeral" } : null);
        if (topLevel) ToggleCard("cache_control", label, Active, Set).EditableRegion(Active, (body, _) => Build(body));
        else
        {
            fields.Toggle(label, Active, Set);
            fields.When(Active, Build);
        }

        void Build(ChatProviderFields body)
        {
            if (!topLevel) body.Choice(label + " type", () => cache.At("type").Text, next => cache.At("type").Write(next),
                [("ephemeral", "ephemeral")], optional: false);
            body.Choice(topLevel ? "Cache duration" : label + " duration", () => cache.At("ttl").Text, ttl =>
            {
                if (cache.At("type").Text is null) cache.At("type").Write("ephemeral");
                cache.At("ttl").Write(ttl);
            }, CacheTtls);
        }
    }

    private bool HasContextEdits() => Option("context_management").At("edits").Array is { Count: > 0 };
    private bool HasCompaction() => Option("compaction").At("type").Text == "summarize";

    private void Resumption()
    {
        var option = Option("resumption");
        bool Enabled() => option.At("type").Text == "enabled";
        var dutch = L.Language.Split('-')[0] == "nl";
        var fields = ToggleCard("resumption", dutch ? "Hervatten" : "Resumption", Enabled,
            on => option.Write(on ? new JsonObject { ["type"] = "enabled" } : null));
        fields.EditableRegion(Enabled, (body, _) => body.Integer(dutch ? "Maximaal aantal hervattingen" : "Maximum resumptions",
            Option(MaxResumptionsKey), 0, int.MaxValue, defaultValue: DefaultMaxResumptions));
    }

    private void Compaction()
    {
        var compaction = Option("compaction");
        var fields = ToggleCard("compaction", "Context compaction", HasCompaction, on =>
        {
            if (on) compaction.At("type").Write("summarize");
            else
            {
                compaction.Write(null);
                SetBeta(CompactionBeta, false);
            }
        }, () => !HasContextEdits());
        fields.EditableRegion(HasCompaction, (body, _) => body.Text("Compaction instructions", compaction.At("instructions"), multiline: true));
    }

    private void Thinking()
    {
        OptionalCard("thinking", "Thinking", Option("thinking"), () => new() { ["type"] = "adaptive" }, (body, thinking) =>
        {
            var type = thinking.At("type");
            var budget = thinking.At("budget_tokens");
            body.Choice("Thinking mode", () => type.Text, next =>
            {
                type.Write(next);
                if (next != "enabled") budget.Write(null);
                else if (budget.Read() is null) budget.Write(1024);
                if (next == "disabled") thinking.At("display").Write(null);
                if (next is not ("adaptive" or "enabled")) thinking.At("block_binding").Write(null);
            }, [("adaptive", "Adaptive"), ("enabled", "Enabled"), ("disabled", "Disabled"), ("between_tools", "Between tools")], optional: false);
            body.When(() => type.Text != "disabled", active => Choice(active, "Thinking display", thinking.At("display"),
                ("summarized", "Summarized"), ("omitted", "Omitted"), ("updates", "Updates"), ("titles", "Titles")));
            body.When(() => type.Text is "adaptive" or "enabled", active => Choice(active, "Thinking block prefix mismatch",
                Child(thinking.At("block_binding"), "prefix_mismatch_behavior"), ("error", "Error"), ("drop_block", "Drop block")));
            body.When(() => type.Text == "enabled", active => active.Integer("Thinking budget", budget, 1024, required: true));
        });
    }

    private void Output()
    {
        OptionalCard("output_config", L.Text("Output"), Option("output_config"), () => new() { ["effort"] = "medium" }, (body, output) =>
        {
            var budget = output.At("task_budget");
            Choice(body, "Effort", Child(output, "effort"), ("low", "Low"), ("medium", "Medium"), ("high", "High"),
                ("xhigh", "Extra high"), ("max", "Maximum"));
            body.Integer("Task budget", new(budget.At("total").Read, total =>
            {
                if (total is null) Child(output, "task_budget").Write(null);
                else { budget.At("type").Write("tokens"); budget.At("total").Write(total); }
            }), 1);
            body.JsonInput(L.Text("OutputFormat"), Child(output, "format"));
        });
    }

    private void Container()
    {
        var container = Option("container");
        bool Active() => container.Read() is not null;
        // A saved string is a native container reference. Don't rewrite it until the container is edited.
        var skills = container.At("skills");
        JsonObject[] KnownSkills(string type) => skills.Array?.OfType<JsonObject>()
            .Where(skill => Text(skill["type"]) == type).ToArray() ?? [];
        var fields = ToggleCard("container", "Container", Active, on => container.Write(on ? new JsonObject() : null));
        fields.EditableRegion(Active, (body, _) =>
        {
            body.Text("Container ID", new(() => container.Text is { } reference ? JsonValue.Create(reference) : container.At("id").Read(),
                next => WriteProperty("id", next)));
            body.List("Custom skill IDs", new(() => new JsonArray(KnownSkills("custom").Select(skill => skill["skill_id"]?.DeepClone()).ToArray()), next =>
            {
                var previous = KnownSkills("custom");
                var selected = new JsonArray((skills.Array ?? []).Where(skill => skill is not JsonObject row || Text(row["type"]) != "custom")
                    .Select(skill => skill?.DeepClone()).ToArray());
                foreach (var id in (next as JsonArray ?? []).Select(Text).OfType<string>())
                    selected.Add(previous.FirstOrDefault(skill => Text(skill["skill_id"]) == id)?.DeepClone()
                        ?? new JsonObject { ["type"] = "custom", ["skill_id"] = id });
                WriteProperty("skills", selected.Count == 0 ? null : selected);
            }));
            foreach (var (id, label) in new[] { ("pptx", "PowerPoint"), ("xlsx", "Excel"), ("docx", "Word"), ("pdf", "PDF") })
            {
                bool Match(JsonNode? raw) => raw is JsonObject skill && Text(skill["type"]) == "anthropic" && Text(skill["skill_id"]) == id;
                body.Toggle(label, () => skills.Array?.Any(Match) == true, on =>
                {
                    var selected = new JsonArray((skills.Array ?? []).Where(skill => !Match(skill)).Select(skill => skill?.DeepClone()).ToArray());
                    if (on) selected.Add(new JsonObject { ["type"] = "anthropic", ["skill_id"] = id, ["version"] = "latest" });
                    WriteProperty("skills", selected.Count == 0 ? null : selected);
                });
            }
        });

        void WriteProperty(string key, JsonNode? next)
        {
            if (container.Text is { } id) container.Write(new JsonObject { ["id"] = id });
            container.At(key).Write(next);
        }
    }

    private void SessionBudget()
    {
        var budget = Option("budget");
        var cost = budget.At("max_list_cost");
        var active = budget.Read() is not null;
        var fields = ToggleCard("budget", "Session budget", () => active, on => { active = on; if (!on) budget.Write(null); });
        fields.EditableRegion(() => active, (body, enabled) =>
        {
            var old = cost.At("amount").Text;
            var display = old is { } && BigInteger.TryParse(old, NumberStyles.None, CultureInfo.InvariantCulture, out var amount)
                ? FormattableString.Invariant($"{amount / 100}.{amount % 100:00}") : "";
            var input = body.Input("Maximum list cost (USD)", display, multiline: false);
            body.Note("Enter a positive USD amount with no more than two decimal places. No limit is sent if the amount is left blank.");
            input.TextChanged += (_, _) =>
            {
                if (!enabled || !active) return;
                var text = input.Text.Trim();
                if (text.Length == 0) { Change(() => budget.Write(null)); return; }
                var match = UsdAmount().Match(text);
                if (!match.Success) return;
                var cents = BigInteger.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) * 100
                    + BigInteger.Parse(match.Groups[2].Value.PadRight(2, '0'), CultureInfo.InvariantCulture);
                if (cents <= 0) return;
                Change(() =>
                {
                    budget.At("type").Write("limit");
                    cost.At("amount").Write(cents.ToString(CultureInfo.InvariantCulture));
                    cost.At("currency").Write("USD");
                });
            };
        });
    }

    [GeneratedRegex(@"^([0-9]+)(?:\.([0-9]{0,2}))?$")]
    private static partial Regex UsdAmount();

    private void Other()
    {
        var body = Card("other", L.Text("Other"));
        Choice(body, "Speed", Option("speed"), ("standard", "Standard"), ("fast", "Fast"));
        Choice(body, "Service tier", Option("service_tier"), ("auto", "Automatic"), ("standard_only", "Standard only"));
        Choice(body, "Inference geography", Option("inference_geo"), ("global", "Global"), ("us", "United States"));
    }

    private string[] SelectedBetas() => SplitBetas(ReadHeader(Draft, BetaHeader));

    private void WriteHeader(string name, string? value)
    {
        foreach (var key in Draft.Select(entry => entry.Key).Where(key => key.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray())
            Draft.Remove(key);
        if (!string.IsNullOrEmpty(value)) Draft[name] = value;
    }

    private void SetBeta(string beta, bool enabled)
    {
        var selected = SelectedBetas();
        if (selected.Contains(beta, StringComparer.Ordinal) == enabled) return;
        WriteHeader(BetaHeader, string.Join(',', enabled ? selected.Append(beta) : selected.Where(value => value != beta)));
    }

    private void Headers()
    {
        var fields = Card("headers", L.Text("Headers"));
        fields.Choice("Anthropic API version", () => ReadHeader(Draft, VersionHeader) ?? DefaultVersion,
            next => WriteHeader(VersionHeader, next == DefaultVersion ? null : next),
            [(DefaultVersion, $"{DefaultVersion} (default)"), ("2023-06-01", "2023-06-01")], optional: false);
        fields.Group("Beta headers", betas =>
        {
            foreach (var beta in BetaOptions.Order(StringComparer.Ordinal))
            {
                bool Required() => RequiredBetas(Draft).Contains(beta, StringComparer.Ordinal);
                betas.Toggle(beta, () => Required() || SelectedBetas().Contains(beta, StringComparer.Ordinal), on =>
                {
                    SetBeta(beta, on);
                    if (beta == CompactionBeta && on && !HasCompaction()) Option("compaction").Write(new JsonObject { ["type"] = "summarize" });
                }, enabled: () => !Required() && (beta != CompactionBeta || !HasContextEdits()));
            }
        });
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}

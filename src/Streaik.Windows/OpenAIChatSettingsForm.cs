using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Streaik.Windows;

/// <summary>WinUI counterpart of Streaik web's OpenAIChatConfigForm. No chat or agent state is owned here.</summary>
internal sealed partial class OpenAIChatSettingsForm : IChatProviderForm
{
    private static readonly string[] Efforts = ["none", "minimal", "low", "medium", "high", "xhigh", "max"];
    private static readonly string[] Summaries = ["auto", "concise", "detailed"];
    private static readonly string[] Tiers = ["auto", "default", "flex", "scale", "priority", "fast", "ultrafast"];
    private static readonly string[] Levels = ["low", "medium", "high"];

    private readonly ChatProviderFormContext _context;
    private readonly ChatProviderFields _fields;
    private readonly NativeField _root;
    public FrameworkElement View => _fields.Panel;
    public JsonObject Draft { get; }
    public void Refresh() => _fields.Refresh();

    public OpenAIChatSettingsForm(ChatProviderFormContext context)
    {
        _context = context;
        Draft = (JsonObject)context.Options.DeepClone();
        _root = new(() => Draft, _ => throw new InvalidOperationException());
        _fields = new(new StackPanel { Spacing = 12 }, Change);

        Reasoning(); WebSearch(); ImageGeneration();
        Clock(); ToolSearch(); VideoRead(); ProgrammaticCalling(); CodeInterpreter(); Shell(); ApplyPatch();
        MultiAgent(); FileSearch(); PromptCaching(); ContextManagement(); Moderation();
        ManagedAgent(); ManagedEnvironment(); Other();
    }

    private void Change(Action action)
    {
        if (_context.Cancellation.IsCancellationRequested) return;
        action();
        _fields.Refresh();
        _context.Changed();
    }

    private NativeField Option(string key) => _root.At(key);
    private NativeField Tool(string kind) => Option("tools").Typed(kind);
    private ChatProviderFields Card(string key, string title, bool expanded = false) =>
        _fields.Card("OpenAI_" + key, title, expanded: expanded);

    private ChatProviderFields ToggleCard(string key, string title, string label, Func<bool> enabled, Action<bool> set,
        bool expandable = true) => _fields.Card("OpenAI_" + key, title, _fields.Toggle(label, enabled, set, add: false), expandable);

    private void OptionalCard(string key, string title, string label, NativeField field, Func<JsonObject> defaults,
        Action<ChatProviderFields, NativeField> content, string? note = null)
    {
        var body = ToggleCard(key, title, label, () => field.Object is not null, on => field.Write(on ? defaults() : null));
        if (note is not null) body.Note(note);
        body.ObjectEditor(field, defaults, content);
    }

    private static void ChoicePair(ChatProviderFields fields, (string Label, NativeField Field, string[] Choices) left,
        (string Label, NativeField Field, string[] Choices) right) => fields.Pair(
            first => first.Choice(left.Label, left.Field, left.Choices), second => second.Choice(right.Label, right.Field, right.Choices));

    private static void Locations(ChatProviderFields fields, Func<string, NativeField> field, string labelPrefix = "")
    {
        fields.Pair(left => left.Text(labelPrefix + "Country", field("country")), right => right.Text(labelPrefix + "Region", field("region")));
        fields.Pair(left => left.Text(labelPrefix + "City", field("city")), right => right.Text(labelPrefix + "Time zone", field("timezone")));
    }

    private void Include(ChatProviderFields fields, string flag, string label)
    {
        var include = Option("include");
        fields.Toggle(label, () => include.HasMember(flag), on => include.ToggleMember(flag, on));
    }

    private void Reasoning()
    {
        OptionalCard("reasoning", L.Text("Reasoning"), "Configure reasoning", Option("reasoning"),
            () => new() { ["effort"] = "medium", ["context"] = "auto", ["mode"] = "standard", ["summary"] = "auto" }, (fields, reasoning) =>
            {
                fields.Pair(left => left.Choice("Reasoning effort", () => IsPersistent ? "persistent" : reasoning.At("effort").Text, next =>
                {
                    var experimental = reasoning.At("experimental");
                    reasoning.At("effort").Write(next == "persistent" ? null : next);
                    experimental.At("persistent").Write(next == "persistent" ? new JsonObject { ["deadline"] = "24h" } : null);
                    if (experimental.Object is { Count: 0 }) experimental.Write(null);
                    if (next == "persistent" && Tool("clock").Object is null) Tool("clock").Write(new JsonObject());
                }, [.. Efforts.Select(value => (value, value)), ("persistent", "Persistent")]),
                right => right.Choice("Reasoning summary", reasoning.At("summary"), Summaries));
                ChoicePair(fields, ("Reasoning context", reasoning.At("context"), ["auto", "current_turn", "all_turns"]),
                    ("Reasoning mode", reasoning.At("mode"), ["standard", "pro"]));
                var encrypted = Option("includeEncryptedReasoning");
                fields.Toggle("Include encrypted reasoning", () => encrypted.Flag != false, on => encrypted.Write(on ? null : JsonValue.Create(false)));
            });
    }

    private bool IsPersistent => Option("reasoning").At("experimental").At("persistent").Object is not null;

    private void Clock()
    {
        var clock = Tool("clock");
        _fields.Card("OpenAI_clock", "Clock", _fields.Toggle("Clock", () => IsPersistent || clock.Object is not null,
            on => clock.Write(on ? new JsonObject() : null), add: false, enabled: () => !IsPersistent), expandable: false);
    }

    private void ContextManagement()
    {
        var fields = Card("context_management", "Context management");
        var rules = Option("context_management");
        var revision = 0;
        fields.Region(() => revision, (rows, _) =>
        {
            if (rules.Array is not { } entries) return;
            for (var i = 0; i < entries.Count; i++)
            {
                var index = i;
                var rule = new NativeField(() => entries[index], next => entries[index] = next);
                rows.Group($"Context rule {index + 1}", row =>
                {
                    var type = rule.At("type");
                    row.Choice("Context rule type", () => type.Text, next => { if (next is not null) type.Write(next); },
                        [("compaction", "compaction")], optional: false);
                    row.When(() => type.Text == "compaction", active => active.Integer("Compaction threshold", rule.At("compact_threshold"), 1000, required: true));
                    var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                    row.Panel.Children.Add(actions);
                    row.Button("Move up", () => Move(index, index - 1), actions).IsEnabled = index > 0;
                    row.Button("Move down", () => Move(index, index + 1), actions).IsEnabled = index + 1 < entries.Count;
                    var remove = row.Button(L.Text("Removee9639"), () => Change(() =>
                    {
                        entries.RemoveAt(index);
                        if (entries.Count == 0) rules.Write(null);
                        revision++;
                    }), actions);
                    AutomationProperties.SetName(remove, L.Text("RemoveContextRule", (index + 1)));
                });
            }

            void Move(int from, int to) => Change(() =>
            {
                var entry = entries[from];
                entries.RemoveAt(from);
                entries.Insert(to, entry);
                revision++;
            });
        });
        fields.Button("Add compaction rule", () => Change(() =>
        {
            var rows = rules.Array ?? new();
            rows.Add(new JsonObject { ["type"] = "compaction", ["compact_threshold"] = 1000 });
            if (rules.Array is null) rules.Write(rows);
            revision++;
        }));
    }

    private void PromptCaching()
    {
        OptionalCard("prompt_cache_options", "Prompt caching", "Configure prompt caching", Option("prompt_cache_options"),
            () => new() { ["mode"] = "implicit", ["ttl"] = "30m" }, (fields, cache) =>
                ChoicePair(fields, ("Cache mode", cache.At("mode"), ["implicit", "explicit"]), ("Cache lifetime", cache.At("ttl"), ["30m", "12h"])));
    }

    private void Moderation()
    {
        OptionalCard("moderation", L.Text("Moderation"), "Enable moderation", Option("moderation"),
            () => JsonNode.Parse("""{"model":"omni-moderation-latest","policy":{"input":{"mode":"score"},"output":{"mode":"score"}}}""")!.AsObject(), (fields, moderation) =>
            {
                fields.Text("Moderation model", moderation.At("model"));
                fields.Pair(left => Direction(left, moderation.At("policy").At("input"), "Input moderation"),
                    right => Direction(right, moderation.At("policy").At("output"), "Output moderation"));
            });

        static void Direction(ChatProviderFields fields, NativeField branch, string label)
        {
            var mode = branch.At("mode");
            fields.Choice(label, () => mode.Text, next => { if (next is null) branch.Write(null); else mode.Write(next); },
                [("score", "score"), ("block", "block")]);
        }
    }

    private void MultiAgent()
    {
        const int defaultLimit = 3;
        var multi = Option("multi_agent");
        var enabled = multi.At("enabled");
        var limit = multi.At("max_concurrent_subagents");
        var fields = ToggleCard("multi_agent", "Multi-agent", "Enable multi-agent responses", () => enabled.Flag == true, on =>
        {
            if (!on) multi.Write(null);
            else
            {
                enabled.Write(true);
                if (limit.Read() is null) limit.Write(defaultLimit);
            }
        });
        fields.EditableRegion(() => enabled.Flag == true, (body, on) =>
            body.Integer("Maximum concurrent subagents", limit, 1, defaultValue: on ? null : defaultLimit));
    }

    private void Other()
    {
        var fields = Card("other", L.Text("Other"));
        var text = Option("text");
        var verbosity = text.At("verbosity");
        ChoicePair(fields, ("Service tier", Option("service_tier"), Tiers), ("Text verbosity", new(() => verbosity.Read(), next =>
        {
            verbosity.Write(next);
            if (text.Object is { Count: 0 }) text.Write(null);
        }), Levels));
        var parallel = Option("parallel_tool_calls");
        fields.Choice("Parallel tool calls", () => parallel.Flag is { } enabled ? enabled ? "true" : "false" : null,
            next => parallel.Write(next is null ? null : JsonValue.Create(next == "true")), [("true", "Enabled"), ("false", "Disabled")]);
    }
}

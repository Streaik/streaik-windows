using System.Text.Json.Nodes;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using static Streaik.Client.AnthropicChatOptions;

namespace Streaik.Windows;

internal sealed partial class AnthropicChatSettingsForm
{
    private const string ClearToolUses = "clear_tool_uses_20250919";
    private const string ClearThinking = "clear_thinking_20251015";
    private const string CompactContext = "compact_20260112";
    private static readonly (string, string)[] EditTypes =
        [(ClearToolUses, "Clear tool uses"), (ClearThinking, "Clear thinking"), (CompactContext, "Compact context")];

    private static JsonObject Count(string type, int value) => new() { ["type"] = type, ["value"] = value };

    private static JsonObject NewEdit(string type = ClearToolUses) => type == ClearThinking
        ? new() { ["type"] = type, ["keep"] = Count("thinking_turns", 1) }
        : new() { ["type"] = type, ["trigger"] = Count("input_tokens", type == CompactContext ? 150000 : 10000) };

    private void ContextManagement()
    {
        var fields = Card("context_management", L.Text("ContextManagement"));
        var context = Option("context_management");
        var edits = context.At("edits");
        var revision = 0;
        fields.Region(() => revision, (rows, _) =>
        {
            if (edits.Array is not { } entries) return;
            for (var i = 0; i < entries.Count; i++)
            {
                var index = i;
                var entry = new NativeField(() => entries[index], next => entries[index] = next);
                rows.Group($"Context edit {index + 1}", row =>
                {
                    row.Choice("Edit type", () => entry.At("type").Text, next => entry.Write(NewEdit(next ?? ClearToolUses)), EditTypes, optional: false);
                    row.Region(() => entry.At("type").Text, (active, type) => EditFields(active, entry, type));
                    var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                    row.Panel.Children.Add(actions);
                    var up = row.Button("Move up", () => Move(index, index - 1), actions);
                    up.IsEnabled = index > 0;
                    AutomationProperties.SetName(up, L.Text("MoveContextEditUp", (index + 1)));
                    var down = row.Button("Move down", () => Move(index, index + 1), actions);
                    down.IsEnabled = index + 1 < entries.Count;
                    AutomationProperties.SetName(down, L.Text("MoveContextEditDown", (index + 1)));
                    var remove = row.Button("Remove edit", () => Change(() =>
                    {
                        entries.RemoveAt(index);
                        if (entries.Count == 0) context.Write(null);
                        revision++;
                    }), actions);
                    AutomationProperties.SetName(remove, L.Text("RemoveContextEdit", (index + 1)));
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
        fields.Button("Add context edit", () => Change(() =>
        {
            var rows = edits.Array ?? new();
            rows.Add(NewEdit());
            if (edits.Array is null) edits.Write(rows);
            Option("compaction").Write(null);
            SetBeta(CompactionBeta, false);
            revision++;
        }));
    }

    private static void EditFields(ChatProviderFields fields, NativeField entry, string? type)
    {
        switch (type)
        {
            case ClearToolUses:
                CountField(fields, entry.At("trigger"), "Trigger", 10000, 1, ("input_tokens", "Input tokens"), ("tool_uses", "Tool uses"));
                CountField(fields, entry.At("keep"), "Keep", 3, 0, ("tool_uses", "Tool uses"));
                CountField(fields, entry.At("clear_at_least"), "Clear at least", 5000, 0, ("input_tokens", "Input tokens"));
                var clear = entry.At("clear_tool_inputs");
                string? ClearMode() => clear.Array is not null ? "list" : clear.Flag.HasValue ? "boolean" : null;
                fields.Choice("Clear tool inputs", ClearMode, next => clear.Write(next switch
                {
                    "list" => new JsonArray(), "boolean" => JsonValue.Create(true), _ => null
                }), [("boolean", "Boolean"), ("list", "Tool list")]);
                fields.Region(ClearMode, (active, mode) =>
                {
                    if (mode == "list") active.List("Tool inputs to clear", clear, keepEmpty: true);
                    if (mode == "boolean") BooleanChoice(active, "Clear tool inputs value", clear);
                });
                fields.List("Excluded tools", entry.At("exclude_tools"));
                break;
            case ClearThinking:
                var keep = entry.At("keep");
                var keepType = keep.At("type");
                var value = keep.At("value");
                fields.Choice("Keep", () => keep.Text == "all" ? "all_literal" : keepType.Text == "all" ? "all_object" : keepType.Text,
                    next => keep.Write(next switch
                    {
                        "thinking_turns" => new JsonObject { ["type"] = "thinking_turns", ["value"] = value.Read()?.DeepClone() ?? JsonValue.Create(1) },
                        "all_object" => new JsonObject { ["type"] = "all" },
                        "all_literal" => JsonValue.Create("all"),
                        _ => null
                    }), [("thinking_turns", "Thinking turns"), ("all_object", "All (object)"), ("all_literal", "All (literal)")]);
                fields.When(() => keepType.Text == "thinking_turns", active => active.Integer("Keep count", CountValue(keep), 0));
                break;
            case CompactContext:
                CountField(fields, entry.At("trigger"), "Trigger", 150000, 1, ("input_tokens", "Input tokens"));
                BooleanChoice(fields, "Pause after compaction", entry.At("pause_after_compaction"));
                fields.Text("Compaction instructions", entry.At("instructions"), multiline: true);
                break;
        }
    }

    private static NativeField CountValue(NativeField field) => new(field.At("value").Read,
        next => { if (next is null) field.Write(null); else field.At("value").Write(next); });

    private static void CountField(ChatProviderFields fields, NativeField field, string label, int starter, int min,
        params (string, string)[] types)
    {
        var type = field.At("type");
        var value = field.At("value");
        fields.Pair(left => left.Choice(label, () => type.Text, next =>
        {
            if (next is null) { field.Write(null); return; }
            type.Write(next);
            if (value.Read() is null) value.Write(starter);
        }, types), right => right.When(() => type.Text is not null,
            active => active.Integer(label + " count", CountValue(field), min)));
    }
}

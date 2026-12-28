using System.Text.Json.Nodes;

namespace Streaik.Windows;

internal sealed partial class AnthropicChatSettingsForm
{
    private static readonly (string Id, string Title, string[] Versions)[] ToolOptions =
    [
        ("web_search", "WebSearch", ["web_search_20260318", "web_search_20260209", "web_search_20250305"]),
        ("web_fetch", "WebFetch", ["web_fetch_20260318", "web_fetch_20260309", "web_fetch_20260209", "web_fetch_20250910"]),
        ("code_execution", "CodeExecution", ["code_execution_20260521", "code_execution_20260120", "code_execution_20250825"]),
        ("text_editor", "TextEditor", ["text_editor_20250728", "text_editor_20250429", "text_editor_20250124"]),
        ("memory", "Memory", ["memory_20250818"]),
        ("advisor", "Advisor", ["advisor_20260301"]),
        ("tool_search_tool_bm25", "ToolSearchBm25", ["tool_search_tool_bm25_20251119"]),
        ("tool_search_tool_regex", "ToolSearchRegex", ["tool_search_tool_regex_20251119"])
    ];

    private static readonly string[] AdvisorModels = ["claude-sonnet-5-5", "claude-opus-5-5", "claude-fable-5-1", "claude-opus-5",
        "claude-opus-4-8", "claude-opus-4-7", "claude-opus-4-6", "claude-sonnet-4-6"];

    internal static string? ToolTitleKey(string type) => ToolOptions
        .FirstOrDefault(tool => tool.Id == type || Array.IndexOf(tool.Versions, type) >= 0).Title;

    private static readonly string[] AllowedCallers = ["direct", .. ToolOptions.Single(tool => tool.Id == "code_execution").Versions];

    private void Tools()
    {
        foreach (var (id, title, versions) in ToolOptions) BuildTool(id, L.Text(title), versions);
    }

    private NativeField Tool(string id)
    {
        var tools = Option("tools");
        int Index(JsonArray? rows)
        {
            if (rows is not null)
                foreach (var (index, row) in rows.Index())
                    if (row is JsonObject tool && Text(tool["type"])?.StartsWith(id + "_", StringComparison.Ordinal) == true)
                        return index;
            return -1;
        }

        return new(() => tools.Array is { } rows && Index(rows) is >= 0 and var index ? rows[index] : null, next =>
        {
            var rows = tools.Array ?? new();
            var index = Index(rows);
            if (next is not null && index < 0) rows.Add(next);
            else if (next is not null) rows[index] = next;
            else if (index >= 0) rows.RemoveAt(index);
            if (rows.Count == 0) tools.Write(null);
            else if (tools.Array is null) tools.Write(rows);
        });
    }

    private static string ToolName(string id, string version) => id != "text_editor" ? id
        : version == "text_editor_20250124" ? "str_replace_editor" : "str_replace_based_edit_tool";

    private void BuildTool(string id, string title, string[] versions)
    {
        var web = id is "web_search" or "web_fetch";
        OptionalCard(id, title, Tool(id), Starter, (body, tool) =>
        {
            var version = tool.At("type");
            if (id == "advisor")
            {
                var model = tool.At("model");
                body.Choice(L.Text("Model"), () => model.Text, next => model.Write(next ?? AdvisorModels[0]),
                    Labeled(AdvisorModels), optional: false);
                body.Integer("Maximum uses", tool.At("max_uses"), 1);
                body.Integer(L.Text("MaximumTokens"), tool.At("max_tokens"), 1024);
                Cache(body, tool.At("caching"), "Cache");
                return;
            }

            body.Choice(L.Text("Version"), () => version.Text, next =>
            {
                next ??= versions[0];
                version.Write(next);
                tool.At("name").Write(ToolName(id, next));
                if (id == "text_editor" && next != "text_editor_20250728") tool.At("max_characters").Write(null);
                if (web && next != versions[0]) tool.At("response_inclusion").Write(null);
                if (id == "web_fetch" && !FetchCacheSupported(next)) tool.At("use_cache").Write(null);
            }, Labeled(versions), optional: false);
            body.ToolMethod(tool.At("allowed_callers"), AllowedCallers);
            body.Pair(left => OptionalFlag(left, L.Text("ToolSearchColumn"), tool.At("defer_loading")),
                right => OptionalFlag(right, L.Text("Strict"), tool.At("strict")));
            Cache(body, tool.At("cache_control"), "Cache");
            if (id is "memory" or "text_editor") body.JsonInput("Input examples", tool.At("input_examples"), array: true);
            if (id == "text_editor") body.When(() => version.Text == "text_editor_20250728",
                newest => newest.Integer("Maximum characters", tool.At("max_characters"), 1));
            if (web) WebTool(body, id, versions[0], tool);
        });

        JsonObject Starter()
        {
            var starter = new JsonObject { ["name"] = ToolName(id, versions[0]), ["type"] = versions[0] };
            if (id == "advisor") starter["model"] = AdvisorModels[0];
            else starter["allowed_callers"] = new JsonArray("direct");
            if (web) starter["max_uses"] = 5;
            if (id == "web_fetch") starter["citations"] = new JsonObject { ["enabled"] = true };
            return starter;
        }
    }

    private static void OptionalFlag(ChatProviderFields fields, string label, NativeField flag) =>
        fields.Toggle(label, () => flag.Flag == true, on => flag.Write(on ? JsonValue.Create(true) : null));

    private static (string, string)[] Labeled(IEnumerable<string> values) => values.Select(value => (value, value)).ToArray();
    private static bool FetchCacheSupported(string? type) => type is "web_fetch_20260318" or "web_fetch_20260309";

    private static void WebTool(ChatProviderFields fields, string id, string latest, NativeField tool)
    {
        var fetch = id == "web_fetch";
        var version = tool.At("type");
        fields.Integer("Maximum uses", tool.At("max_uses"), 1);
        if (fetch) fields.Integer("Maximum content tokens", tool.At("max_content_tokens"), 1);
        fields.When(() => version.Text == latest, newest => newest.Choice("Response inclusion", tool.At("response_inclusion"), "excluded"));

        var allowed = tool.At("allowed_domains");
        var blocked = tool.At("blocked_domains");
        fields.Pair(left => left.List("Allowed domains", Domain(allowed, blocked), sync: true),
            right => right.List("Blocked domains", Domain(blocked, allowed), sync: true));
        static NativeField Domain(NativeField field, NativeField other) => new(field.Read, next =>
        {
            field.Write(next);
            if (next is not null) other.Write(null);
        });

        if (fetch)
        {
            BooleanChoice(fields, "Citations", Child(tool.At("citations"), "enabled"));
            fields.When(() => FetchCacheSupported(version.Text), active => BooleanChoice(active, "Use cache", tool.At("use_cache")));
        }
        else
        {
            var location = tool.At("user_location");
            var type = location.At("type");
            fields.Toggle("User location", () => location.Object is not null,
                on => location.Write(on ? new JsonObject { ["type"] = "approximate" } : null));
            fields.When(() => location.Object is not null, active =>
            {
                active.Choice("Location type", () => type.Text, next => type.Write(next ?? "approximate"),
                    [("approximate", "approximate")], optional: false);
                active.Pair(left => left.Text("Country", location.At("country")), right => right.Text("Region", location.At("region")));
                active.Pair(left => left.Text("City", location.At("city")), right => right.Text("Timezone", location.At("timezone")));
            });
        }
    }
}

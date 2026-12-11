using System.Text.Json.Nodes;

namespace Streaik.Windows;

internal sealed partial class OpenAIChatSettingsForm
{
    private void ManagedAgent()
    {
        OptionalCard("agent", "Agent", "Use agent", Option("agent"), () => new(), (fields, agent) =>
        {
            fields.Text("Model", agent.At("model"));
            fields.Text("Instructions", agent.At("instructions"), multiline: true);
            var reasoning = agent.At("reasoning");
            var text = agent.At("text");
            ChoicePair(fields, ("Reasoning effort", reasoning.At("effort"), Efforts), ("Reasoning summary", reasoning.At("summary"), Summaries));
            ChoicePair(fields, ("Service tier", agent.At("service_tier"), Tiers), ("Verbosity", text.At("verbosity"), Levels));
            var format = text.At("format");
            fields.Choice("Response format", () => format.At("type").Text, type => format.Write(type switch
            {
                "json_schema" => new JsonObject { ["type"] = type, ["schema"] = format.At("schema").Read()?.DeepClone() ?? new JsonObject() },
                not null => new JsonObject { ["type"] = type },
                _ => null
            }), [("text", "text"), ("json_schema", "json_schema")]);
            fields.When(() => format.At("type").Text == "json_schema", active => active.JsonObjectInput("JSON schema", format.At("schema")));

            var multi = agent.At("multi_agent");
            var enabled = multi.At("enabled");
            fields.Toggle("Subagents", () => enabled.Flag == true, on => { if (on) enabled.Write(true); else multi.Write(null); });
            fields.When(() => enabled.Flag == true, active => active.Integer("Max subagents", multi.At("max_concurrent_subagents"), 1));
            var tools = agent.At("tools");
            var computer = tools.Typed("computer_use");
            var search = tools.Typed("web_search");
            var programmatic = tools.Typed("programmatic_tool_calling");
            var toolSearch = tools.Typed("tool_search");
            fields.Pair(left => ToolToggle(left, "Computer use", computer), right => ToolToggle(right, "Web search", search));
            fields.Pair(left => ToolToggle(left, "Programmatic tool calling", programmatic), right => ToolToggle(right, "Tool search", toolSearch));
            fields.When(() => computer.Object is not null, active =>
            {
                var screenshots = computer.At("include_screenshots");
                active.Toggle("Include screenshots", () => screenshots.Flag == true, on => screenshots.Write(on));
            });
            fields.When(() => programmatic.Object is not null, active =>
            {
                var execution = programmatic.At("enabled");
                active.Toggle("Enable execution", () => execution.Flag != false, on => execution.Write(on));
            });
            fields.When(() => search.Object is not null, active =>
            {
                ChoicePair(active, ("Search mode", search.At("mode"), ["disabled", "cached", "live"]),
                    ("Search context size", search.At("context_size"), Levels));
                active.List("Allowed domains", search.At("allowed_domains"));
                Locations(active, search.At("location").At);
            });
        });

        static void ToolToggle(ChatProviderFields fields, string label, NativeField tool) =>
            fields.Toggle(label, () => tool.Object is not null, on => tool.Write(on ? new JsonObject() : null));
    }

    private void ManagedEnvironment()
    {
        OptionalCard("environment", "Environment", "Configure environment", Option("environment"),
            () => new() { ["type"] = "openai_hosted" }, (fields, environment) =>
            {
                var type = environment.At("type");
                fields.Choice("Type", () => type.Text, next => environment.Write(new JsonObject { ["type"] = next ?? "openai_hosted" }),
                    [("none", "None"), ("openai_hosted", "OpenAI hosted")]);
                fields.When(() => type.Text == "openai_hosted", active =>
                {
                    active.Pair(left => left.Text("Template ID", environment.At("environment_template_id")),
                        right => right.Choice("Container size", environment.At("container_size"), "small", "medium", "large"));
                    var network = environment.At("network");
                    var access = network.At("access");
                    active.Choice("Network access", () => access.Text, next =>
                    {
                        if (next == "restricted") access.Write(next);
                        else network.Write(next is null ? null : new JsonObject { ["access"] = next });
                    }, [("enabled", "enabled"), ("disabled", "disabled"), ("restricted", "restricted")]);
                    var desktop = environment.At("desktop").At("enabled");
                    active.Toggle("Desktop", () => desktop.Flag == true, on => desktop.Write(on));
                    active.When(() => access.Text == "restricted", restricted => restricted.Pair(
                        left => left.List("Allowed domains", network.At("allowed_domains")),
                        right => right.List("Blocked domains", network.At("blocked_domains"))));
                });
            });
    }
}

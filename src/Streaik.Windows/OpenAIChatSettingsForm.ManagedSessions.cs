using System.Text.Json.Nodes;

namespace Streaik.Windows;

internal sealed partial class OpenAIChatSettingsForm
{
    private void ManagedAgent()
    {
        var agent = Option("agent");
        OptionalCard("agent", "Managed agent session", "Configure managed agent", agent, () => new(), fields =>
        {
            fields.Text("Session agent model", agent.At("model"));
            fields.Text("Session agent instructions", agent.At("instructions"), multiline: true);
            var reasoning = agent.At("reasoning");
            var text = agent.At("text");
            ChoicePair(fields, ("Session reasoning effort", reasoning.At("effort"), Efforts), ("Session reasoning summary", reasoning.At("summary"), Summaries));
            ChoicePair(fields, ("Session service tier", agent.At("service_tier"), Tiers), ("Session text verbosity", text.At("verbosity"), Levels));
            var format = text.At("format");
            fields.Choice("Session response format", () => format.At("type").Text, type => format.Write(type switch
            {
                "json_schema" => new JsonObject { ["type"] = type, ["schema"] = format.At("schema").Read()?.DeepClone() ?? new JsonObject() },
                not null => new JsonObject { ["type"] = type },
                _ => null
            }), [("text", "text"), ("json_schema", "json_schema")]);
            fields.When(() => format.At("type").Text == "json_schema", active => active.JsonObjectInput("Session response JSON schema", format.At("schema")));

            var multi = agent.At("multi_agent");
            var enabled = multi.At("enabled");
            fields.Toggle("Enable session subagents", () => enabled.Flag == true, on => { if (on) enabled.Write(true); else multi.Write(null); });
            fields.When(() => enabled.Flag == true, active => active.Integer("Session maximum subagents", multi.At("max_concurrent_subagents"), 1));
            var tools = agent.At("tools");
            var computer = tools.Typed("computer_use");
            var search = tools.Typed("web_search");
            var programmatic = tools.Typed("programmatic_tool_calling");
            var toolSearch = tools.Typed("tool_search");
            fields.Pair(left => ToolToggle(left, "Session computer use", computer), right => ToolToggle(right, "Session web search", search));
            fields.Pair(left => ToolToggle(left, "Session programmatic tool calling", programmatic), right => ToolToggle(right, "Session tool search", toolSearch));
            fields.When(() => computer.Object is not null, active =>
            {
                var screenshots = computer.At("include_screenshots");
                active.Toggle("Include session screenshots", () => screenshots.Flag == true, on => screenshots.Write(on));
            });
            fields.When(() => programmatic.Object is not null, active =>
            {
                var execution = programmatic.At("enabled");
                active.Toggle("Enable session programmatic execution", () => execution.Flag != false, on => execution.Write(on));
            });
            fields.When(() => search.Object is not null, active =>
            {
                ChoicePair(active, ("Session web search mode", search.At("mode"), ["disabled", "cached", "live"]),
                    ("Session search context size", search.At("context_size"), Levels));
                active.List("Session allowed web domains", search.At("allowed_domains"));
                Locations(active, search.At("location").At, "Session ");
            });
        }, "Saved for the managed session API. Ordinary Chat does not send these settings.");

        static void ToolToggle(ChatProviderFields fields, string label, NativeField tool) =>
            fields.Toggle(label, () => tool.Object is not null, on => tool.Write(on ? new JsonObject() : null));
    }

    private void ManagedEnvironment()
    {
        var environment = Option("environment");
        var type = environment.At("type");
        OptionalCard("environment", "Managed environment session", "Configure managed environment", environment,
            () => new() { ["type"] = "openai_hosted" }, fields =>
            {
                fields.Choice("Session environment type", () => type.Text, next => environment.Write(new JsonObject { ["type"] = next ?? "openai_hosted" }),
                    [("none", "None"), ("openai_hosted", "OpenAI hosted")]);
                fields.When(() => type.Text == "openai_hosted", active =>
                {
                    active.Pair(left => left.Text("Environment template ID", environment.At("environment_template_id")),
                        right => right.Choice("Environment container size", environment.At("container_size"), "small", "medium", "large"));
                    var network = environment.At("network");
                    var access = network.At("access");
                    active.Choice("Environment network access", () => access.Text, next =>
                    {
                        if (next == "restricted") access.Write(next);
                        else network.Write(next is null ? null : new JsonObject { ["access"] = next });
                    }, [("enabled", "enabled"), ("disabled", "disabled"), ("restricted", "restricted")]);
                    var desktop = environment.At("desktop").At("enabled");
                    active.Toggle("Enable environment desktop", () => desktop.Flag == true, on => desktop.Write(on));
                    active.When(() => access.Text == "restricted", restricted => restricted.Pair(
                        left => left.List("Environment allowed domains", network.At("allowed_domains")),
                        right => right.List("Environment blocked domains", network.At("blocked_domains"))));
                });
            }, "Saved for the managed session API. Ordinary Chat does not send these settings.");
    }
}

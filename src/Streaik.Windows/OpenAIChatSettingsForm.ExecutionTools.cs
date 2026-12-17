using System.Text.Json.Nodes;
using Microsoft.UI.Xaml.Automation;

namespace Streaik.Windows;

internal sealed partial class OpenAIChatSettingsForm
{
    private static JsonArray DefaultCallers() => new("direct", "programmatic");
    private bool IsProgrammatic => Tool("programmatic_tool_calling").Object is not null;

    private void ToolSearch()
    {
        OptionalCard("tool_search", L.Text("ToolSearch"), L.Text("ToolSearch"), Tool("tool_search"), () => new(), (fields, search) =>
        {
            var mode = search.At("execution");
            fields.Choice("Tool search execution", () => mode.Text ?? "hosted", next =>
            {
                if (next == "client")
                {
                    mode.Write("client");
                    search.At("description").Write("Search the available tool catalog for tools that satisfy a goal.");
                    search.At("parameters").Write(JsonNode.Parse("""
                        {"type":"object","properties":{"goal":{"type":"string","description":"The capability or task to find tools for."}},"required":["goal"],"additionalProperties":false}
                        """));
                }
                else
                {
                    mode.Write(null);
                    search.At("description").Write(null);
                    search.At("parameters").Write(null);
                }
            }, [("hosted", "Hosted"), ("client", "Client")]);
            fields.When(() => mode.Text == "client", active => active.Note("Client tool search is saved but not sent. This Windows chat route does not run client tool search."));
        });
    }

    private void VideoRead()
    {
        OptionalCard("video_read", L.Text("VideoRead"), L.Text("VideoRead"), Tool("video_read"),
            () => new JsonObject { ["execution"] = "server" }, (fields, video) =>
            {
                var mode = video.At("execution");
                fields.Choice(L.Text("VideoReadExecution"), () => mode.Text ?? "server", next => mode.Write(next ?? "server"),
                    [("server", L.Text("Server")), ("client", L.Text("Client"))]);
            });
    }

    private void ProgrammaticCalling()
    {
        var programmatic = Tool("programmatic_tool_calling");
        ToggleCard("programmatic_tool_calling", "Programmatic tool calling", "Programmatic tool calling", () => IsProgrammatic, on =>
        {
            programmatic.Write(on ? new JsonObject() : null);
            foreach (var tool in new[] { Tool("shell"), Tool("code_interpreter") })
                if (tool.Object is not null) tool.At("allowed_callers").Write(on ? DefaultCallers() : null);
        }, expandable: false);
    }

    private void AllowedCallers(ChatProviderFields fields, NativeField tool)
    {
        var callers = tool.At("allowed_callers");
        fields.When(() => IsProgrammatic, active => active.Group(L.Text("AllowedCallers"), group => group.Pair(
            left => left.Toggle("Direct calls", () => callers.HasMember("direct"), on => callers.ToggleMember("direct", on)),
            right => right.Toggle("Programmatic calls", () => callers.HasMember("programmatic"), on => callers.ToggleMember("programmatic", on)))));
    }

    private void CodeInterpreter()
    {
        OptionalCard("code_interpreter", "Code interpreter", "Code interpreter", Tool("code_interpreter"),
            () => ExecutionDefaults("container", "auto"), (fields, code) =>
        {
            AllowedCallers(fields, code);
            var container = code.At("container");
            fields.Choice("Code interpreter container", () => container.Text is not null ? "reference" : "auto",
                next => container.Write(next == "reference" ? JsonValue.Create("") : new JsonObject { ["type"] = "auto" }),
                [("auto", "Automatic"), ("reference", "Existing container")]);
            fields.Region(() => container.Text is not null, (active, reference) =>
            {
                if (reference)
                {
                    active.Text("Code interpreter container ID", new(container.Read, next => container.Write(next ?? JsonValue.Create(""))));
                    active.Note("Use an existing container only on gateways that allow native container IDs. Shared-key gateways require signed references.");
                }
                else ContainerOptions(active, container);
            });
            Include(fields, "code_interpreter_call.outputs", "Include Code Interpreter outputs");
        });
    }

    private void Shell()
    {
        var option = Tool("shell");
        OptionalCard("shell", "Shell", "Shell", option, () => ExecutionDefaults("environment", "container_auto"), (fields, shell) =>
        {
            AllowedCallers(fields, shell);
            var environment = shell.At("environment");
            var type = environment.At("type");
            fields.Choice("Shell environment", () => type.Text, next =>
            {
                var value = new JsonObject { ["type"] = next ?? "container_auto" };
                if (next != "local" && environment.At("skills").Read() is { } skills) value["skills"] = skills.DeepClone();
                environment.Write(value);
            }, [("container_auto", "Automatic container"), ("container_reference", "Existing container"), ("local", "Local")]);
            fields.Region(() => type.Text, (active, kind) =>
            {
                if (kind == "local") active.Note("Local Shell is saved but not sent. Default Chat does not run commands on your device.");
                else if (kind == "container_reference")
                {
                    active.Text("Shell container ID", environment.At("container_id"));
                    active.Note("Existing Shell containers are saved but not sent. This route does not provide signed Shell container references.");
                }
                else
                {
                    ContainerOptions(active, environment);
                    if (_context.Skills is not null)
                    {
                        if (option.Object is not null) ShellSkills(active, environment.At("skills"), environment.Object);
                        else active.Choice(L.Text("ShellSkills"), () => null, _ => { }, [], defaultLabel: "Select a skill");
                    }
                }
            });
        });
    }

    private JsonObject ExecutionDefaults(string key, string type)
    {
        var defaults = new JsonObject { [key] = new JsonObject { ["type"] = type } };
        if (IsProgrammatic) defaults["allowed_callers"] = DefaultCallers();
        return defaults;
    }

    private void ApplyPatch()
    {
        var patch = Tool("apply_patch");
        ToggleCard("apply_patch", "Apply Patch", "Apply Patch", () => patch.Object is not null,
            on => patch.Write(on ? new JsonObject() : null), expandable: false);
    }

    private void ContainerOptions(ChatProviderFields fields, NativeField container)
    {
        var network = container.At("network_policy");
        var type = network.At("type");
        fields.Pair(left => left.Choice("Container memory limit", container.At("memory_limit"), "1g", "4g", "16g", "64g"),
            right => right.Choice("Container network policy", () => type.Text, next =>
            {
                if (next == "allowlist") type.Write(next);
                else network.Write(next is null ? null : new JsonObject { ["type"] = next });
            }, [("disabled", "disabled"), ("allowlist", "allowlist")]));
        fields.When(() => type.Text == "allowlist", active =>
        {
            active.List("Allowed container domains", network.At("allowed_domains"));
            if (!_context.AllowTransientSecrets) return;
            active.Note("Domain secret values are sent to OpenAI for the configured domains and are never saved to disk.");
            var secrets = network.At("domain_secrets");
            var revision = 0;
            active.Region(() => revision, (rows, _) =>
            {
                if (secrets.Array is not { } entries) return;
                for (var i = 0; i < entries.Count; i++)
                {
                    var index = i;
                    var secret = new NativeField(() => entries[index], value => entries[index] = value);
                    rows.Group($"Domain secret {index + 1}", row =>
                    {
                        row.Pair(left => left.Text("Secret domain", secret.At("domain")), right => right.Text("Secret name", secret.At("name")));
                        row.Password("Secret value", secret.At("value"));
                        var remove = row.Button("Remove secret", () => Change(() =>
                        {
                            entries.RemoveAt(index);
                            if (entries.Count == 0) secrets.Write(null);
                            revision++;
                        }));
                        AutomationProperties.SetName(remove, L.Text("RemoveDomainSecret", (index + 1)));
                    });
                }
            });
            active.Button("Add domain secret", () => Change(() =>
            {
                var rows = secrets.Array ?? new();
                rows.Add(new JsonObject());
                if (secrets.Array is null) secrets.Write(rows);
                revision++;
            }));
        });
    }
}

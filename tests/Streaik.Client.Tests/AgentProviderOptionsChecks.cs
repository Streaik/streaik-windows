using System.Text.Json.Nodes;
using Streaik.Client;

internal static class AgentProviderOptionsChecks
{
    public static void Run()
    {
        var first = Read("""
            {"reasoning":{"effort":"low","summary":"auto"},"text":{"verbosity":"low"},"service_tier":"fast",
             "tools":[{"type":"web_search","user_location":{"country":"NL","city":"Utrecht"}}, {"type":"file_search"}],
             "include":["search.sources"]}
            """);
        var edited = Read("""
            {"reasoning":{"effort":"high","summary":"auto"},"service_tier":"fast",
             "tools":[{"type":"web_search","user_location":{"country":"ES","city":"Utrecht"}}],
             "include":["search.sources","reasoning.encrypted_content"]}
            """);
        var second = Read("""
            {"reasoning":{"effort":"medium","summary":"detailed","unknown":true},"text":{"verbosity":"high","format":"fixture"},
             "service_tier":"flex","custom":null,"tools":[{"type":"shell"}, {"type":"file_search","vector_store_ids":["own-store"]},
             {"type":"web_search","user_location":{"country":"GB","city":"London"}}],"include":["other.output"]}
            """);
        var snapshot = second.DeepClone();
        var merged = AgentProviderOptions.ApplyChanges(second, first, edited);
        var expected = Read("""
            {"reasoning":{"effort":"high","summary":"detailed","unknown":true},"text":{"format":"fixture"},
             "service_tier":"flex","custom":null,"tools":[{"type":"shell"},
             {"type":"web_search","user_location":{"country":"ES","city":"London"}}],"include":["other.output","reasoning.encrypted_content"]}
            """);
        Check(JsonNode.DeepEquals(merged, expected) && JsonNode.DeepEquals(second, snapshot),
            "A bulk edit should change only the edited choices, including tool and flag-list changes, without mutating the inputs.");

        var empty = AgentProviderOptions.ApplyChanges(null, first, edited);
        Check(JsonNode.DeepEquals(empty, Read("""
            {"reasoning":{"effort":"high"},"tools":[{"type":"web_search","user_location":{"country":"ES"}}],
             "include":["reasoning.encrypted_content"]}
            """)), "Applying bulk edits to an empty model must not copy the first model's other values.");

        var previous = Read("""{"tools":[{"type":"web_search_20260318","name":"web_search","max_uses":5}]}""");
        var versionChange = Read("""{"tools":[{"type":"web_search_20260209","name":"web_search","max_uses":5}]}""");
        var existing = Read("""{"tools":[{"type":"web_search_20250305","name":"web_search","max_uses":8},{"type":"custom"}]}""");
        var updated = AgentProviderOptions.ApplyChanges(existing, previous, versionChange);
        Check(JsonNode.DeepEquals(updated, Read("""{"tools":[{"type":"web_search_20260209","name":"web_search","max_uses":8},{"type":"custom"}]}""")),
            "Changing an Anthropic tool version must update the existing tool, not add a second one.");
        Check(JsonNode.DeepEquals(AgentProviderOptions.ApplyChanges(updated, versionChange, new()), Read("""{"tools":[{"type":"custom"}]}""")),
            "Disabling a shared tool must preserve other tools.");

        var overrideOptions = AgentProviderOptions.ApplyChanges(merged, edited, edited);
        overrideOptions["reasoning"]!["effort"] = "minimal";
        Check(AgentFields.Text(merged["reasoning"]!["effort"]) == "high" && AgentFields.Text(edited["reasoning"]!["effort"]) == "high",
            "Model drafts must remain independent after a bulk edit.");
    }

    private static JsonObject Read(string json) => JsonNode.Parse(json)!.AsObject();
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}

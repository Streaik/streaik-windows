using System.Text.Json.Nodes;

namespace Streaik.Client;

public static class AgentProviderOptions
{
    /// <summary>Apply the edits from a provider form without copying its untouched model-specific values.</summary>
    public static JsonObject ApplyChanges(JsonObject? options, JsonObject before, JsonObject after)
    {
        var result = (JsonObject?)options?.DeepClone() ?? new();
        ApplyObject(result, before, after);
        return result;
    }

    private static void ApplyObject(JsonObject target, JsonObject before, JsonObject after)
    {
        foreach (var key in before.Select(pair => pair.Key).Union(after.Select(pair => pair.Key), StringComparer.Ordinal))
        {
            var hadValue = before.TryGetPropertyValue(key, out var old);
            var hasValue = after.TryGetPropertyValue(key, out var next);
            if (hadValue == hasValue && JsonNode.DeepEquals(old, next)) continue;
            if (key == "tools" && IsListEdit(old, next))
                SetList(target, key, MergeTools(target[key] as JsonArray, old as JsonArray, next as JsonArray), hasValue);
            else if (key is "include" or "allowed_callers" or "content_types" && IsListEdit(old, next))
                SetList(target, key, MergeMembers(target[key] as JsonArray, old as JsonArray, next as JsonArray), hasValue);
            else if (next is JsonObject child && old is null or JsonObject)
            {
                var branch = target[key] as JsonObject ?? new();
                ApplyObject(branch, old as JsonObject ?? new(), child);
                if (branch.Parent is null) target[key] = branch;
            }
            else if (hasValue) target[key] = next?.DeepClone();
            else if (key == "text" && old is JsonObject previous && target[key] is JsonObject text)
            {
                // The verbosity control prunes an empty text object; preserve other text options on this model.
                ApplyObject(text, previous, new());
                if (text.Count == 0) target.Remove(key);
            }
            else target.Remove(key);
        }
    }

    private static bool IsListEdit(JsonNode? before, JsonNode? after) =>
        before is null or JsonArray && after is null or JsonArray && (before is JsonArray || after is JsonArray);

    private static void SetList(JsonObject target, string key, JsonArray list, bool hasValue)
    {
        if (list.Count == 0 && !hasValue) target.Remove(key);
        else if (list.Parent is null) target[key] = list;
    }

    private static JsonArray MergeTools(JsonArray? target, JsonArray? before, JsonArray? after)
    {
        var list = target ?? new();
        var old = Tools(before);
        var next = Tools(after);
        foreach (var key in old.Keys.Union(next.Keys, StringComparer.Ordinal))
        {
            var previous = old.GetValueOrDefault(key);
            var edited = next.GetValueOrDefault(key);
            if (JsonNode.DeepEquals(previous, edited)) continue;
            var current = list.OfType<JsonObject>().FirstOrDefault(tool => ToolKey(tool) == key);
            if (edited is null)
            {
                if (current is not null) list.Remove(current);
                continue;
            }
            var entry = current ?? new();
            ApplyObject(entry, previous ?? new(), edited);
            if (current is not null) continue;
            // A tool created by a nested setting still needs its identity fields.
            entry.TryAdd("type", edited["type"]?.DeepClone());
            if (edited.TryGetPropertyValue("name", out var name)) entry.TryAdd("name", name?.DeepClone());
            list.Add(entry);
        }
        return list;
    }

    private static Dictionary<string, JsonObject> Tools(JsonArray? items) => (items?.OfType<JsonObject>() ?? [])
        .Select(tool => (Key: ToolKey(tool), Tool: tool)).Where(item => item.Key.Length > 0)
        .GroupBy(item => item.Key, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First().Tool, StringComparer.Ordinal);

    private static string ToolKey(JsonObject tool)
    {
        var type = AgentFields.Text(tool["type"]);
        // Anthropic uses a date suffix for versions of the same tool.
        return type.Length > 9 && type[^9] == '_' && type.AsSpan(type.Length - 8).IndexOfAnyExceptInRange('0', '9') < 0
            ? type[..^9] : type;
    }

    private static JsonArray MergeMembers(JsonArray? target, JsonArray? before, JsonArray? after)
    {
        var list = target ?? new();
        var old = Members(before);
        var next = Members(after);
        var removed = old.Except(next, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        for (var index = list.Count - 1; index >= 0; index--)
            if (removed.Contains(AgentFields.Text(list[index]))) list.RemoveAt(index);
        var current = Members(list).ToHashSet(StringComparer.Ordinal);
        foreach (var added in next.Except(old, StringComparer.Ordinal))
            if (current.Add(added)) list.Add(added);
        return list;

        static IEnumerable<string> Members(JsonArray? values) => (values ?? []).Select(AgentFields.Text).Where(value => value.Length > 0);
    }
}

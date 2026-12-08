using System.Text.Json;
using System.Text.RegularExpressions;

namespace Streaik.Client;

public delegate Task<IReadOnlyList<string>?> SkillDiscoveryRanker(string goal, IReadOnlyList<CentralSkill> skills, CancellationToken token);

public sealed partial class ChatSkillTurn
{
    public const string Discover = "discover_skills";
    public const string ActivateDiscovered = "activate_discovered_skill";
    public const string ReadDiscovered = "read_discovered_skill_resource";

    private IReadOnlyList<LocalTool> DiscoverTools(LocalSkill[] library, SkillDiscoveryRanker? rank)
    {
        var local = library.ToDictionary(skill => $"local:{skill.Id}", skill => skill.Current.Draft, StringComparer.Ordinal);
        var active = new Dictionary<string, SkillDraft>(StringComparer.Ordinal);
        (Dictionary<string, CentralSkill> Items, bool Incomplete)? catalog = null;
        var attempts = 0;

        async Task<(Dictionary<string, CentralSkill> Items, bool Incomplete)> CatalogAsync(CancellationToken ct)
        {
            if (catalog is { } cached) return cached;
            var items = local.Take(512).ToDictionary(pair => pair.Key,
                pair => new CentralSkill(pair.Key, pair.Value.Name, pair.Value.Description, null, null), StringComparer.Ordinal);
            var incomplete = local.Count > 512;
            if (_gateway is not null)
            {
                string? cursor = null;
                var seen = new HashSet<string>(StringComparer.Ordinal);
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    deadline.CancelAfter(TimeSpan.FromSeconds(15));
                    for (var page = 0; page < 12; page++)
                    {
                        var result = await _gateway.ListSkillsAsync(cursor, deadline.Token);
                        foreach (var skill in result.Skills)
                        {
                            if (!OpenAIShellSkills.TryCentralId(skill.Id, out _, out _)) continue;
                            if (items.Count >= 512) return (catalog = (items, true)).Value;
                            items.TryAdd(skill.Id, skill);
                        }
                        cursor = result.NextCursor;
                        if (cursor is null || !seen.Add(cursor)) break;
                    }
                    incomplete |= cursor is not null;
                }
                catch (Exception error) when (!ct.IsCancellationRequested && error is ClientFailure or IOException or HttpRequestException or JsonException or OperationCanceledException)
                { incomplete = true; }
            }
            ct.ThrowIfCancellationRequested();
            return (catalog = (items, incomplete)).Value;
        }

        async ValueTask<object> Search(JsonElement input, CancellationToken ct)
        {
            var fields = new HashSet<string>(StringComparer.Ordinal);
            if (input.EnumerateObject().Any(field => field.Name is not ("query" or "limit") || !fields.Add(field.Name)))
                throw new ClientFailure("Unknown or duplicate skill discovery argument.");
            var query = "";
            if (input.TryGetProperty("query", out var search))
            {
                if (search.ValueKind != JsonValueKind.String || search.GetString() is not { Length: <= 512 } text)
                    throw new ClientFailure("Invalid skill discovery query.");
                query = text.Trim();
            }
            var limit = 10;
            if (input.TryGetProperty("limit", out var value) && (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out limit) || limit is < 1 or > 20))
                throw new ClientFailure("Skill discovery limit must be between 1 and 20.");
            var (items, incomplete) = await CatalogAsync(ct);
            var candidates = items.Values.Select(skill => skill with { Name = Bound(skill.Name, 160), Description = Bound(skill.Description, 512) }).ToArray();
            IEnumerable<CentralSkill> matches = candidates;
            if (query.Length != 0 && candidates.Length != 0)
            {
                if (rank is not null && await rank(query, candidates, ct) is { } selected)
                {
                    var byId = candidates.ToDictionary(item => item.Id, StringComparer.Ordinal);
                    matches = selected.Distinct(StringComparer.Ordinal).Where(byId.ContainsKey).Select(id => byId[id]);
                }
                else
                {
                    var words = Regex.Matches(query, @"[\p{L}\p{N}]+").Select(word => word.Value).Distinct(StringComparer.OrdinalIgnoreCase).Take(16).ToArray();
                    if (words.Length != 0)
                        matches = candidates.Select(skill => (Skill: skill, Score: words.Sum(word =>
                                (skill.Name.Contains(word, StringComparison.OrdinalIgnoreCase) ? 3 : 0) +
                                (skill.Id.Contains(word, StringComparison.OrdinalIgnoreCase) ? 2 : 0) +
                                (skill.Description.Contains(word, StringComparison.OrdinalIgnoreCase) ? 1 : 0))))
                            .Where(item => item.Score > 0).OrderByDescending(item => item.Score).Select(item => item.Skill);
                }
            }
            return new { skills = matches.Take(limit).Select(skill => new
                { skill_id = skill.Id, name = skill.Name, description = skill.Description, default_version = skill.DefaultVersion }), incomplete };
        }

        async ValueTask<object> Load(bool activate, JsonElement input, CancellationToken ct)
        {
            var id = PortableConversations.String(input, "skill_id");
            if (string.IsNullOrEmpty(id)) return Error("Pass an exact skill_id from discover_skills.");
            if (!active.TryGetValue(id, out var skill))
            {
                if (!activate) return Error("Activate this discovered skill before reading its resources.");
                var (items, _) = await CatalogAsync(ct);
                if (!items.TryGetValue(id, out var entry)) return Error("Pass an exact skill_id from the authorized catalog.");
                if (attempts >= 16) return Error("The catalog skill activation limit for this turn was reached.");
                attempts++;
                try { skill = local.TryGetValue(id, out var draft) ? draft : await _gateway!.ReadSkillManifestAsync(id, entry.DefaultVersion, ct); }
                catch (Exception error) when (!ct.IsCancellationRequested && error is ClientFailure or IOException or HttpRequestException or JsonException or OperationCanceledException)
                { return Error("The catalog skill archive could not be opened."); }
                ct.ThrowIfCancellationRequested();
                active.Add(id, skill);
            }
            return FormatSkill(activate, id, skill, input, ReadDiscovered);
        }

        return [new(Discover, "Find an authorized skill in the caller's catalog. Omit the query to browse. Use activate_discovered_skill with an exact returned ID.",
                Schema("""{"type":"object","properties":{"query":{"type":"string","maxLength":512},"limit":{"type":"integer","minimum":1,"maximum":20}},"additionalProperties":false}"""),
                (input, _, ct) => Search(input, ct)) { ReplayCurrentTurnOnly = true, ValidateOwnInput = true },
            new(ActivateDiscovered, "Load the instructions and file listing for a catalog skill using an exact ID from discover_skills.",
                Schema("""{"type":"object","properties":{"skill_id":{"type":"string"}},"required":["skill_id"],"additionalProperties":false}"""),
                (input, _, ct) => Load(true, input, ct)) { ReturnsToolContent = true, ReplayCurrentTurnOnly = true },
            new(ReadDiscovered, "Read a bundled file by relative path after activate_discovered_skill. Files are not executed.",
                Schema("""{"type":"object","properties":{"skill_id":{"type":"string"},"path":{"type":"string"}},"required":["skill_id","path"],"additionalProperties":false}"""),
                (input, _, ct) => Load(false, input, ct)) { ReturnsToolContent = true, ReplayCurrentTurnOnly = true }];
    }

    private static string Bound(string text, int max) => text.Length > max ? text[..max] : text;
    private static JsonElement Schema(string json) => JsonSerializer.Deserialize<JsonElement>(json);
}

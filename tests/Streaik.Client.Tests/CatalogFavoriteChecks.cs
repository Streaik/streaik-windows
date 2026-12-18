using System.Text.Json.Nodes;
using Streaik.Client;

internal static class CatalogFavoriteChecks
{
    public static void Run()
    {
        var language = new CatalogItem("openai/shared", "Language", null, [], "language");
        var speech = language with { Name = "Voice", Type = "speech" };
        var languageKey = CatalogFavorites.ModelKey(language);
        Check(languageKey != CatalogFavorites.ModelKey(speech) && languageKey != CatalogFavorites.ModelKey(language with { Type = null }),
            "Favorites distinguish catalog types sharing the same model ID.");
        Check(ModelSelection.Pick([language, speech], [language.Id], multiple: true).SequenceEqual([language]),
            "A typed favorite does not change the route's existing single choice per model ID.");

        var skillId = Guid.NewGuid();
        var localSkill = CatalogFavorites.SkillKey(skillId);
        var centralSkill = CatalogFavorites.SkillKey(skillId.ToString(), "gateway-one");
        Check(localSkill != centralSkill && centralSkill != CatalogFavorites.SkillKey(skillId.ToString(), "gateway-two"),
            "Local and central skill favorites cannot collide, including across gateways.");
        var directory = Directory.CreateTempSubdirectory("streaik-favorites-");
        try
        {
            var state = new LocalState(directory.FullName);
            var favorites = state.ReadCatalogFavorites("account");
            Check(favorites.Models.Count == 0 && favorites.Agents.Count == 0 && favorites.Skills.Count == 0, "New profiles start with no favorites.");
            favorites.Models.Add(languageKey);
            favorites.Agents.UnionWith(["local:agent", "remote:agent", "sample:agent"]);
            state.SaveCatalogFavorites("account", favorites);
            var path = Directory.GetFiles(directory.FullName, "*.json", SearchOption.AllDirectories).Single();
            var legacy = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            Check(legacy.Remove("skillKeys"), "Saved favorites include the skill keys field.");
            File.WriteAllText(path, legacy.ToJsonString());
            favorites = state.ReadCatalogFavorites("account");
            Check(favorites.Models.SetEquals([languageKey]) && favorites.Agents.Count == 3 && favorites.Skills.Count == 0,
                "Existing profiles without skill favorites keep their model and agent favorites.");
            favorites.Skills.UnionWith([localSkill, centralSkill]);
            state.SaveCatalogFavorites("account", favorites);
            var anonymous = new CatalogFavorites(agents: ["sample:agent", "sample:agent", " "], skills: [centralSkill]);
            state.SaveCatalogFavorites(null, anonymous);

            var reopened = new LocalState(directory.FullName);
            var saved = reopened.ReadCatalogFavorites("account");
            Check(saved.Models.SetEquals([languageKey]) && saved.Agents.SetEquals(favorites.Agents) && saved.Skills.SetEquals([localSkill, centralSkill]),
                "Model, agent and skill favorites persist independently.");
            Check(reopened.ReadCatalogFavorites(null).Agents.SetEquals(["sample:agent"])
                && reopened.ReadCatalogFavorites(null).Skills.SetEquals([centralSkill])
                && reopened.ReadCatalogFavorites("anonymous").Agents.Count == 0 && reopened.ReadCatalogFavorites("anonymous").Skills.Count == 0,
                "Signed-out storage is isolated from named profiles.");
            saved.Models.Remove(languageKey);
            saved.Agents.Remove("remote:agent");
            saved.Skills.Remove(centralSkill);
            reopened.SaveCatalogFavorites("account", saved);
            Check(reopened.ReadCatalogFavorites("account").Models.Count == 0
                && reopened.ReadCatalogFavorites("account").Agents.SetEquals(["local:agent", "sample:agent"])
                && reopened.ReadCatalogFavorites("account").Skills.SetEquals([localSkill]), "Unfavorites survive a reload.");
        }
        finally { directory.Delete(recursive: true); }

        var filters = new ModelProviderFilters();
        var other = language with { Id = "anthropic/other", Name = "Other" };
        var choices = new[] { language, other, speech, language };
        HashSet<string> modelKeys = [languageKey];
        CatalogPickerGroup[] Models(string term, params string[] selected) => CatalogPickerGroups.Models(
            filters.VisibleChoices(ModelProviderType.Language, choices, selected), term, "Models", "Favorites", modelKeys);
        var groups = Models("");
        Check(groups[0].Label == "Favorites" && groups[0].Items.Single().Type == "language"
            && groups.SelectMany(group => group.Items).Count() == 3 && groups[^1].Items.Single().Type == "speech",
            "A favorite appears only in the first group, without favoriting another type or duplicating the row.");
        Check(Models("Voice").SelectMany(group => group.Items).Single().Type == "speech", "Search hides nonmatching favorites.");
        filters.SetEnabled(ModelProviderType.Language, "openai", false);
        Check(Models("").SelectMany(group => group.Items).Single().Id == other.Id
            && Models("", language.Id)[0].Label == "Favorites" && modelKeys.Contains(languageKey),
            "Favorites obey provider filters, keep existing selections visible, and are not deleted by filtering.");

        var local = new CatalogItem("local:agent", "Atlas", null, [], null) { Tags = ["Scope", "Research", " Research "] };
        var hosted = new CatalogItem("remote:agent", "Beacon", null, [], null) { OwnedBy = " Team ", Tags = ["Scope"] };
        var central = new CatalogItem("remote:central", "Central helper", null, [], null);
        var sample = new CatalogItem("sample:agent", "Sample helper", null, [], null);
        HashSet<string> agentKeys = [];
        CatalogPickerGroup[] Agents(string term) => CatalogPickerGroups.Agents([hosted, central, sample, local], term, "Favorites", "Central", "Local",
            agent => agent.Id.StartsWith("remote:", StringComparison.Ordinal), agentKeys);
        var normal = Agents("");
        Check(normal.Select(group => group.Label).SequenceEqual(["Research", "Scope", "Team", "Central", "Local"])
            && normal[0].Items.Single().Id == local.Id && normal[1].Items.Single().Id == local.Id && normal[2].Items.Single().Id == hosted.Id,
            "Owners take precedence over tags, distinct tag rows share an agent ID, and source groups are the fallback.");
        Check(Agents("scope").Single().Items.Single().Id == local.Id, "Agent search can match the tag group.");
        agentKeys.UnionWith([local.Id, hosted.Id, "remote:missing"]);
        var starred = Agents("");
        Check(starred.Select(group => group.Label).SequenceEqual(["Favorites", "Central", "Local"])
            && starred[0].Items.Select(agent => agent.Id).SequenceEqual([local.Id, hosted.Id]) && agentKeys.Count == 3,
            "Favorites take priority over metadata tags, appear once in name order, and ignore unavailable keys without deleting them.");
    }

    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException(message);
    }
}

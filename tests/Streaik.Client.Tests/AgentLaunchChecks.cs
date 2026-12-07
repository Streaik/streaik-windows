using Streaik.Client;

internal static class AgentLaunchChecks
{
    internal static void Run()
    {
        var noCatalog = Array.Empty<CatalogItem>().ToLookup(model => model.Id, StringComparer.Ordinal);
        using var stream = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "app-agents.json"));
        var bundled = AppAgentCatalog.Read(stream).Defaults.ToDictionary(entry => entry.Id, entry => entry.Definition);
        Expect("image", "image", AgentDestination.Images);
        Expect("video", "video", AgentDestination.Videos);
        Expect("speech", "speech", AgentDestination.Speech);
        Expect("transcription", "transcription", AgentDestination.Transcriptions);
        Expect("chat", "language", AgentDestination.Chat);

        var selector = bundled["select-model"];
        var decision = Model(selector.Model!.Id, "decision");
        var language = decision with { Type = "language" };
        Check(AgentLaunchTarget.Resolve(selector, new[] { decision }.ToLookup(model => model.Id)).Length == 0,
            "A decision-only ID should not launch chat or a media workflow.");
        var variants = new[] { decision, language };
        Check(AgentLaunchTarget.Resolve(selector, variants.ToLookup(model => model.Id)) is [{ Destination: AgentDestination.Chat }],
            "A language variant should show Chat even when the same ID is configured for decisions.");
        Check(AgentChatRoute.GatewayModel(selector, variants, null, useCatalogTypes: true) == language
            && AgentChatRoute.DirectModel(selector, variants, null, useCatalogTypes: true) == language,
            "Local chat should select the language variant, not send to the decision model.");
        Check(AgentChatRoute.GatewayModel(selector, [decision], null, useCatalogTypes: true) is null,
            "A decision-only model cannot be used as a local chat fallback.");
        var preferredAnswer = Model("example/preferred-answer", "language");
        var withAnswer = selector with { Models = [selector.Model!, new(preferredAnswer.Id)] };
        Check(AgentChatRoute.GatewayModels(withAnswer, [.. variants, preferredAnswer], null, useCatalogTypes: true).SequenceEqual([preferredAnswer])
            && AgentChatRoute.GatewayRouter(withAnswer, variants) == decision.Id,
            "Prefer configured answer models without changing the configured decision router.");

        var definition = new AppAgentDefinition("Mixed", "", "")
        {
            Models = [new("example/painter-b"), new("example/movie"), new("example/painter-a"),
                new("example/painter-b"), new("example/voice"), new("example/router"), new("example/language")]
        };
        var catalog = new[] { Model("example/painter-a", "image"), Model("example/painter-b", "decision"),
            Model("example/painter-b", "image"), Model("example/voice", "text-to-speech"),
            Model("example/router", "decision"), Model("example/language", null), Model("example/movie", "video"), Model("other/movie", "image") };
        var lookup = catalog.ToLookup(model => model.Id, StringComparer.Ordinal);
        var targets = AgentLaunchTarget.Resolve(definition, lookup);
        Check(targets.Select(target => target.Destination).SequenceEqual(
            [AgentDestination.Images, AgentDestination.Videos, AgentDestination.Speech, AgentDestination.Chat]),
            "Mixed agents should have one destination per primary model type in configured order.");
        var images = catalog.Where(model => model.Type == "image");
        Check(targets[0].PickModels(images, multiple: true).SequenceEqual(["example/painter-b", "example/painter-a"]),
            "Multi-selection should deduplicate and preserve the agent's model order, not the catalog's.");
        Check(targets[0].PickModels(images, multiple: false).SequenceEqual(["example/painter-b"]),
            "Single selection should take the first compatible model in configured order.");
        Check(targets[0].PickModels(images.Where(model => model.Id != "example/painter-b"), multiple: false)
            .SequenceEqual(["example/painter-a"]), "Missing models should not prevent the next configured match.");
        Check(targets[1].PickModels([Model("other/movie", "video")], multiple: true).Length == 0,
            "Media launch should never substitute an unrelated model or match only the native ID.");

        var withoutModel = definition with { Models = null };
        Check(AgentLaunchTarget.Resolve(withoutModel, lookup).Length == 0,
            "An agent without a configured model has no catalog-backed card action.");
        Check(AgentLaunchTarget.Resolve(withoutModel with { Model = new("other/movie", "speech") }, lookup)
            is [{ Destination: AgentDestination.Images }], "Use the actual catalog type for card actions, not an annotation.");
        Check(AgentLaunchTarget.Resolve(withoutModel with { Model = new("other/painter-a", "image") }, lookup).Length == 0,
            "An unknown primary model must not borrow another provider's type or activate an action from an annotation alone.");

        void Expect(string id, string type, AgentDestination destination)
        {
            var definition = bundled[id];
            var models = definition.ConfiguredModels.ToArray();
            Check(models.All(model => model.Type is null), $"Bundled {id} must not duplicate catalog type metadata.");
            var catalog = models.Select(model => Model(model.Id, type)).ToLookup(model => model.Id);
            Check(AgentLaunchTarget.Resolve(definition, catalog) is [var target] && target.Destination == destination,
                $"Bundled {id} must resolve by model ID once discovered.");
            Check(AgentLaunchTarget.Resolve(definition, noCatalog).Length == 0,
                $"Bundled {id} must remain disabled without a matching model in the catalog.");
        }
    }

    private static CatalogItem Model(string id, string? type) => new(id, id, null, [], type);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Agent launch: " + message);
    }
}

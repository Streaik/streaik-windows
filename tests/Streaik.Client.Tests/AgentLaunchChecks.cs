using Streaik.Client;

internal static class AgentLaunchChecks
{
    internal static void Run()
    {
        var noCatalog = Array.Empty<CatalogItem>().ToLookup(model => model.Id, StringComparer.Ordinal);
        using var stream = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "app-agents.json"));
        var bundled = AppAgentCatalog.Read(stream).Defaults.ToDictionary(entry => entry.Id, entry => entry.Definition);
        Expect("image", AgentDestination.Images);
        Expect("video", AgentDestination.Videos);
        Expect("speech", AgentDestination.Speech);
        Expect("transcription", AgentDestination.Transcriptions);
        Expect("chat", AgentDestination.Chat);
        Check(AgentLaunchTarget.Resolve(bundled["select-model"], noCatalog).Length == 0,
            "A decision-only agent should not launch chat or a media workflow.");

        var definition = new AppAgentDefinition("Mixed", "", "")
        {
            Models = [new("example/painter-b"), new("example/movie", "video"), new("example/painter-a"),
                new("example/painter-b"), new("example/voice"), new("example/router"), new("example/language")]
        };
        var catalog = new[] { Model("example/painter-a", "image"), Model("example/painter-b", "decision"),
            Model("example/painter-b", "image"), Model("example/voice", "text-to-speech"),
            Model("example/router", "decision"), Model("example/language", null), Model("other/movie", "image") };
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
        Check(AgentLaunchTarget.Resolve(withoutModel, lookup) is [{ Destination: AgentDestination.Chat, ModelIds.Length: 0 }],
            "A local agent without a model can still use the normal agent chat fallback.");
        Check(AgentLaunchTarget.Resolve(withoutModel with { Model = new("other/movie", "speech") }, lookup)
            is [{ Destination: AgentDestination.Speech }], "An explicit type should take precedence over discovery.");
        Check(AgentLaunchTarget.Resolve(withoutModel with { Model = new("other/painter-a") }, lookup)
            is [{ Destination: AgentDestination.Chat }], "An unknown primary model must not borrow another provider's type.");

        void Expect(string id, AgentDestination destination) => Check(AgentLaunchTarget.Resolve(bundled[id], noCatalog) is [var target]
            && target.Destination == destination, $"Bundled {id} must resolve even before model discovery.");
    }

    private static CatalogItem Model(string id, string? type) => new(id, id, null, [], type);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Agent launch: " + message);
    }
}

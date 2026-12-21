using Streaik.Client;
using Streaik.Vercel.Models;

internal static class ModelPickerChecks
{
    public static void Run()
    {
        var first = new CatalogItem("openai/first", "First", null, [], "language");
        var second = new CatalogItem("anthropic/second", "Second", null, [], "language");
        var third = new CatalogItem("openai/third", "Third", null, [], "language");
        var router = new CatalogItem("openai/router", "Router", null, [], "decision");
        var catalog = new[] { third, second, first, router };
        var agent = new AppAgentDefinition("Chat", "", "Instructions")
        {
            Models = [new("missing/unavailable"), new(router.Id, "decision"), new(first.Id), new(second.Id), new(first.Id)]
        };
        var defaults = ModelSelection.ForChat(catalog, agent, null, multiple: true).Select(item => item.Id).ToArray();
        Check(defaults.SequenceEqual([first.Id, second.Id]), "Select compatible Chat agent defaults in configuration order, skipping routers and duplicates.");
        Check(ModelSelection.ForChat(catalog, agent, null, multiple: false).SequenceEqual([first]), "Single-select routes should still show the first compatible default.");
        Check(ModelSelection.ForChat(catalog, null, null, multiple: true).SequenceEqual([third]), "An unconfigured Chat agent should keep the Windows fallback.");

        var added = ModelSelection.ApplyChange(defaults, [], [third.Id], multiple: true);
        Check(added.SequenceEqual([first.Id, second.Id, third.Id]), "The first addition should keep every checked default, including rows outside the current search.");
        var removed = ModelSelection.ApplyChange(defaults, [first.Id], [], multiple: true);
        Check(removed.SequenceEqual([second.Id]), "Deselecting a default should keep the other checked defaults.");
        Check(ModelSelection.ApplyChange(defaults, [], [third.Id], multiple: false).SequenceEqual([third.Id]), "A single-select edit must replace the prior choice.");
        Check(ModelSelection.ForChat(catalog, agent, [], multiple: true).Length == 0
            && ModelSelection.ForChat(catalog, agent, ["gone/model"], multiple: true).Length == 0,
            "Cleared and unavailable explicit choices must not reset to the Chat agent defaults.");

        var conversation = new Conversation { Messages = [PortableConversations.TextMessage(Role.user, "Hello")] };
        conversation.SetChatSelection(new(ChatTarget.Gateway, ChatProtocol.ApiChat), null, second.Id, defaults);
        var saved = PortableConversations.Parse(PortableConversations.Write(conversation));
        Check(saved.Model == second.Id && saved.ModelCandidates is { } candidates
            && ModelSelection.ForChat(catalog, agent, candidates, multiple: true).SequenceEqual([first, second]),
            "Reopening a chat must restore the ordered set of candidates, not just the model that replied.");

        ProviderFilters(first, second, third);
        ProviderAwareSummary();
        VoiceModels(first, second, third);
    }

    private static void VoiceModels(CatalogItem first, CatalogItem second, CatalogItem third)
    {
        var voice = first with { Tags = ["voice", "realtime"] };
        var similarlyTagged = second with { Tags = ["voiceover"] };
        var sameId = third with { Id = first.Id, Type = "speech" };
        var catalog = new[] { voice, similarlyTagged, third };
        Check(ModelSelection.VisibleModels(catalog, true).SequenceEqual(catalog)
            && ModelSelection.VisibleModels(catalog, false).SequenceEqual([similarlyTagged, third]), "Hide only the exact voice tag from picker rows.");
        Check(ModelSelection.WithoutHiddenVoiceChoices(catalog, [voice.Id], false) is { Length: 0 }
            && ModelSelection.WithoutHiddenVoiceChoices(catalog, [voice.Id, third.Id], false)?.SequenceEqual([third.Id]) == true,
            "Replace hidden selections without losing available choices.");
        Check(ModelSelection.WithoutHiddenVoiceChoices(catalog, [], false) is null
            && ModelSelection.WithoutHiddenVoiceChoices(catalog, ["missing/model"], false) is null
            && ModelSelection.WithoutHiddenVoiceChoices([voice, sameId], [first.Id], false) is null,
            "Leave explicit clears, unavailable choices and duplicate IDs with visible entries alone.");

        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var state = new LocalState(directory.FullName);
            File.WriteAllText(Path.Combine(directory.FullName, "settings.json"), "{}");
            Check(state.ReadPreferences() is { ShowVoiceModels: true, SpeechPreviewText: null }, "Existing settings get the default voice toggle and localized text.");
            state.Save(new() { ShowVoiceModels = false, SpeechPreviewText = "Speak this.\nThen this." });
            Check(state.ReadPreferences() is { ShowVoiceModels: false, SpeechPreviewText: "Speak this.\nThen this." }, "Custom preview and visibility must round-trip.");
        }
        finally { directory.Delete(recursive: true); }
    }

    private static void ProviderAwareSummary()
    {
        var mini = new CatalogItem("openai/gpt-mini", "openai/gpt-mini", null, [], "language");
        var nano = new CatalogItem("openai/gpt-nano", "GPT Nano", null, [], "language");
        var mirror = new CatalogItem("browseruse/gpt-mini", "BrowserUse Mini", null, [], "language");
        var catalog = new[] { mini, nano, mirror };
        var filters = new ModelProviderFilters();
        string Summary(params CatalogItem[] selected) => ModelPickerPresentation.SelectionSummary(selected,
            filters.VisibleChoices(ModelProviderType.Language, catalog, selected.Select(model => model.Id)));

        Check(Summary(mini, nano) == "openai/gpt-mini, GPT Nano", "Only a model with a visible matching ID needs its provider prefix.");
        filters.SetEnabled(ModelProviderType.Realtime, "browseruse", false);
        Check(Summary(mini, nano) == "openai/gpt-mini, GPT Nano", "Toggles for another type must not affect the caption.");
        filters.SetEnabled(ModelProviderType.Language, "browseruse", false);
        Check(Summary(mini, nano) == "gpt-mini, GPT Nano", "Hidden models must not force a prefix.");
        Check(Summary(mini, nano, mirror) == "openai/gpt-mini, GPT Nano, browseruse/gpt-mini",
            "An already-selected model stays visible and must still disambiguate matching IDs.");
        Check(Summary(mini, nano) == "gpt-mini, GPT Nano", "Removing the disabled provider's matching selection should remove the prefix.");
        filters.SetEnabled(ModelProviderType.Language, "browseruse", true);
        Check(Summary(mini, nano) == "openai/gpt-mini, GPT Nano", "Re-enabling a matching provider must restore the prefix.");

        var nested = new CatalogItem("fireworks/openai/gpt-mini", "fireworks/openai/gpt-mini", null, [], "language");
        Check(ModelPickerPresentation.SelectionSummary([nested, nano], [nested, nano, mini]) == "fireworks/openai/gpt-mini, GPT Nano"
            && ModelPickerPresentation.SelectionSummary([nested, nano], [nested, nested, nano]) == "openai/gpt-mini, GPT Nano",
            "A nested ID may shorten only if it won't match another visible full ID; repeated entries for the same ID are not collisions.");
    }

    private static void ProviderFilters(CatalogItem first, CatalogItem second, CatalogItem third)
    {
        var voice = new CatalogItem("openai/voice", "Voice", null, [], "audio") { Tags = ["realtime"] };
        var realtime = new CatalogItem("google/realtime", "Realtime", null, [], "realtime");
        var image = new CatalogItem("openai/image", "Image", null, [], "image");
        var video = new CatalogItem("google/video", "Video", null, [], "video");
        var audio = new CatalogItem("openai/audio", "Audio", null, [], "audio");
        Check(ModelProviderFilters.ProviderIds(new[] { first, second, third, voice, realtime, image, video, audio }
            .Where(ModelProviderFilters.IsRealtime)).SequenceEqual(["openai", "google"]), "Realtime providers should come from realtime catalog capabilities, not all audio or text models.");
        Check(ModelProviderFilters.ProviderIds([first, second, third]).SequenceEqual(["openai", "anthropic"]),
            "Offer each provider once per type, using the routing ID rather than the model label.");

        var directory = Directory.CreateTempSubdirectory("streaik-provider-filters-");
        try
        {
            var state = new LocalState(directory.FullName);
            var filters = state.ReadModelProviderFilters("first-profile");
            Check(filters.IsEnabled(ModelProviderType.Language, "openai"), "New profiles should default to enabled.");
            filters.SetEnabled(ModelProviderType.Language, "OpenAI", false);
            filters.SetEnabled(ModelProviderType.Video, "google", false);
            state.SaveModelProviderFilters("first-profile", filters);
            var reopened = state.ReadModelProviderFilters("first-profile");
            Check(reopened.VisibleChoices(ModelProviderType.Language, [first, second, third], [first.Id]).SequenceEqual([first, second]),
                "An off provider's selected row remains visible, but its unselected models are hidden.");
            Check(reopened.VisibleChoices(ModelProviderType.Language, [first, second, third], []).SequenceEqual([second]),
                "Removing the provider's selected model should hide it again.");
            Check(reopened.VisibleChoices(ModelProviderType.Video, [video], []).Length == 0
                && reopened.VisibleChoices(ModelProviderType.Image, [image], []).SequenceEqual([image])
                && reopened.VisibleChoices(ModelProviderType.Realtime, [voice, realtime], []).SequenceEqual([voice, realtime]),
                "Changing provider visibility in one category must not leak to another.");
            Check(state.ReadModelProviderFilters("second-profile").IsEnabled(ModelProviderType.Language, "openai"),
                "Provider toggles must not leak across profiles.");
            reopened.SetEnabled(ModelProviderType.Language, "openai", true);
            state.SaveModelProviderFilters("first-profile", reopened);
            Check(state.ReadModelProviderFilters("first-profile").IsEnabled(ModelProviderType.Language, "openai"),
                "Re-enabling a provider must persist as well.");
        }
        finally { directory.Delete(recursive: true); }
    }

    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException(message);
    }
}

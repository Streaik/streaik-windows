using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Streaik.Client;

internal static class LocalizationChecks
{
    internal static void Run()
    {
        Require(UiLanguage.Resolve(null, "nl-BE") == "nl", "Dutch Windows variants must resolve to Dutch.");
        Require(UiLanguage.Resolve(null, "es-MX") == "es", "Spanish Windows variants must resolve to Spanish.");
        Require(UiLanguage.Resolve(null, "fr-FR") == "en", "An unsupported Windows language must fall back to English.");
        Require(UiLanguage.Resolve("es", "en-GB") == "es", "A supported override must take priority over Windows.");
        Require(UiLanguage.Resolve("bad locale!", "nl-NL") == "nl", "A corrupt override must be ignored.");

        var folder = Directory.CreateTempSubdirectory("streaik-language-");
        try
        {
            File.WriteAllText(Path.Combine(folder.FullName, "settings.json"), """{"theme":"Dark"}""");
            var state = new LocalState(folder.FullName);
            var preferences = state.ReadPreferences();
            Require(preferences.Language is null, "Existing settings must default to the Windows language.");
            preferences.Language = "nl";
            state.Save(preferences);
            preferences = new LocalState(folder.FullName).ReadPreferences();
            Require(preferences.Language == "nl" && preferences.Theme == "Dark", "The language must persist alongside existing settings.");
            preferences.Language = null;
            state.Save(preferences);
            Require(state.ReadPreferences().Language is null, "Reset must clear the override.");
        }
        finally { folder.Delete(true); }

        var english = Catalog("en-US");
        var dutch = Catalog("nl");
        var spanish = Catalog("es");
        Require(english["Language"] == "Language" && dutch["Language"] == "Taal" && spanish["Language"] == "Idioma",
            "The Settings → General language field must match Web.");
        Require(english.TryGetValue("NoToolsEnabled", out var emptyTools) && emptyTools == "No tools enabled.",
            "Chat tool configuration must have a localized empty state.");
        Require(english["Agent"] == "Agent" && dutch["Agent"] == "Agent" && spanish["Agent"] == "Agente"
            && english["Voice"] == "Voice" && dutch["Voice"] == "Stem" && spanish["Voice"] == "Voz",
            "Catalog tag labels must match Web in every supported language.");
        Require(english["SpeechModelType"] == "Speech" && dutch["SpeechModelType"] == "Spraak" && spanish["SpeechModelType"] == "Síntesis de voz",
            "The speech type and Voice tag tabs must have distinct labels in every locale.");
        Require(english["Search6d7a3"] == "Search..." && dutch["Search6d7a3"] == "Zoeken..." && spanish["Search6d7a3"] == "Buscar...",
            "The shared search placeholder must use the localized generic label and three dots.");
        Require(new[] { english, dutch, spanish }.All(catalog => catalog["Plugins"] == "Plugins"),
            "The Plugins page and navigation must use the official name in every supported language.");
        Require(dutch["WebSearch"] == "Web doorzoeken" && dutch["WebFetch"] == "Web lezen" && dutch["ToolsByCode"] == "Tools via code" &&
            dutch["TextEditor"] == "Teksteditor" && dutch["Strict"] == "Strikt", "Provider settings labels must match Web in Dutch.");
        foreach (var translation in new[] { dutch, spanish })
        {
            Require(english.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(translation.Keys), "Resource keys diverged.");
            foreach (var (key, source) in english)
            {
                var target = translation[key];
                Require(!string.IsNullOrWhiteSpace(target), $"Translation {key} is empty.");
                Require(Parameters(source).SequenceEqual(Parameters(target)), $"Translation {key} has incompatible placeholders.");
                if (source.Contains('{')) Require(CompositeFormat.Parse(source).MinimumArgumentCount == CompositeFormat.Parse(target).MinimumArgumentCount,
                    $"Translation {key} is not a compatible composite format.");
            }
        }
    }

    private static IOrderedEnumerable<string> Parameters(string text) => Regex.Matches(text, @"(?<!\{)\{(\d+)(?=[:},])")
        .Select(match => match.Groups[1].Value).Distinct().Order(StringComparer.Ordinal);

    private static Dictionary<string, string> Catalog(string locale) => XDocument.Load(Path.Combine(AppContext.BaseDirectory, "localization", locale, "Ui.resw"))
        .Root!.Elements("data").ToDictionary(entry => entry.Attribute("name")!.Value, entry => entry.Element("value")!.Value, StringComparer.OrdinalIgnoreCase);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

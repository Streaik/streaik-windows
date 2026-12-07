using System.Text;
using System.Text.Json;
using Streaik.Client;

internal static class AgentImportChecks
{
    public static async Task RunAsync(CancellationToken token)
    {
        const string raw = """
            {"id":"bundled","name":"Résumé","description":"An imported agent","instructions":"Be concise",
             "models":[{"id":"fixture/chat","options":{"temperature":0}}],"tags":["demo"],"future":{"enabled":true}}
            """;
        var (first, bytes) = await ReadAsync("\uFEFF" + raw);
        var (second, _) = await ReadAsync(raw.Replace("Be concise", "Be helpful", StringComparison.Ordinal));
        Check(first.Name == "Résumé" && bytes == Encoding.UTF8.GetByteCount(raw) + 3, "UTF-8 agent import lost text or the byte count.");
        foreach (var invalid in new[]
        {
            "", "null", "{", "{}", "[" + raw + "]", "{\"agent\":" + raw + "}",
            raw.Replace("Be concise", " ", StringComparison.Ordinal),
            raw.Replace("fixture/chat", " ", StringComparison.Ordinal),
            raw.Replace("\"description\":\"An imported agent\",", "", StringComparison.Ordinal)
        }) await RejectAsync<JsonException>(() => ReadAsync(invalid), "Invalid or wrapped JSON was accepted as a raw agent.");
        await RejectAsync<InvalidDataException>(() => ReadAsync(raw, bytes - 4), "An import exceeded the remaining batch byte budget.");
        await RejectAsync<OperationCanceledException>(async () =>
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(raw));
            await AppAgentImport.ReadAsync(stream, AppAgentImport.BatchByteLimit, new CancellationToken(true));
        }, "A canceled import read the file.");

        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var profile = "profile";
            var state = new LocalState(directory.FullName);
            var bundled = new AppAgentEntry("bundled", new("Bundled", "Bundled agent", "Bundled instructions"));
            var catalog = new AppAgentCatalog([bundled], []);
            var original = state.ChangeAgentLibrary(profile, library => library.Save(catalog, bundled, bundled.Definition with { Instructions = "Override" })
                .Save(catalog, null, new("Existing", "Existing agent", "Existing instructions")));
            await RejectAsync<ClientFailure>(() => Task.FromResult(state.ChangeAgentLibrary(profile,
                library => library.Import([first, second with { Description = "" }]))), "An invalid batch was committed.");
            Check(state.ReadAgentLibrary(profile).Local.Keys.SequenceEqual(original.Local.Keys), "An invalid batch partially changed the library.");

            var added = state.ChangeAgentLibrary(profile, library => library.Import([first, second]));
            var reopened = new LocalState(directory.FullName).ReadAgentLibrary(profile).Apply(catalog);
            var imported = reopened.Defaults.Where(entry => entry.IsLocal && !original.Local.ContainsKey(entry.Id)).ToArray();
            Check(added.Local.Count == 3 && imported.Length == 2 && imported.All(entry => Guid.TryParseExact(entry.Id, "N", out _))
                && imported[0].Id != imported[1].Id && added.Overrides["bundled"].Instructions == "Override", "Import replaced an existing agent or used an incoming ID.");
            var importedFirst = imported.Single(entry => entry.Definition.Instructions == "Be concise");
            using (var json = JsonDocument.Parse(raw))
                Check(JsonElement.DeepEquals(importedFirst.Definition.ToJson(), json.RootElement), "Raw agent metadata or model options did not survive persistence.");

            await RejectAsync<ClientFailure>(() => Task.FromResult(added.DeleteLocal(reopened.Defaults.Single(entry => entry.IsOverride))),
                "A bundled override could be deleted as a local agent.");
            state.ChangeAgentLibrary("other", _ => added);
            state.ChangeAgentLibrary(profile, library => library.DeleteLocal(importedFirst));
            var remaining = state.ReadAgentLibrary(profile);
            Check(!remaining.Local.ContainsKey(importedFirst.Id) && remaining.Local.Count == 2 && remaining.Overrides.ContainsKey(bundled.Id)
                && state.ReadAgentLibrary("other").Local.ContainsKey(importedFirst.Id), "Deletion removed more than the selected local agent from its profile.");
            await RejectAsync<ClientFailure>(() => Task.FromResult(remaining.DeleteLocal(importedFirst)), "A stale local agent was deleted again.");
        }
        finally { directory.Delete(recursive: true); }

        async Task<(AppAgentDefinition, int)> ReadAsync(string json, long budget = AppAgentImport.BatchByteLimit)
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
            return await AppAgentImport.ReadAsync(stream, budget, token);
        }
    }

    private static async Task RejectAsync<T>(Func<Task> run, string message) where T : Exception
    {
        try { await run(); }
        catch (T) { return; }
        throw new InvalidOperationException(message);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

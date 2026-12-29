using System.Text.Json;
using System.Text.RegularExpressions;
using Streaik.Vercel.Models;

namespace Streaik.Client;

public sealed record LocalToolContext(IReadOnlyList<CatalogItem> Catalog, LocalState State, string Profile, string ActiveConversation,
    ConversationLibrary? History = null)
{
    public bool AllowHistoryDeletion { get; init; }
    public Func<string, bool>? IsConversationRunning { get; init; }
    public Func<byte[], string, JsonElement, int, CancellationToken, Task<JsonElement>>? ReadVideo { get; init; }
    public Func<string, JsonElement, CancellationToken, Task<JsonElement>>? RunWindowsTool { get; init; }
    internal bool MemoryImages { get; init; }
}

public sealed record LocalPlugin(string Id, string Label, string Description, IReadOnlyList<LocalTool> Tools)
{
    public string? LabelResource { get; init; }
}

public sealed record LocalTool(string Name, string Description, JsonElement Schema,
    Func<JsonElement, LocalToolContext, CancellationToken, ValueTask<object>> Run)
{
    internal bool ReturnsToolContent { get; init; }
    internal bool ValidateOwnInput { get; init; }
    internal bool RequiresReview { get; init; }
    public bool RequiresGatewayApproval { get; internal init; }
    internal bool Editor { get; init; }
    internal string? NativeEditorType { get; init; }
    internal bool NativeMemory { get; init; }
    internal bool NativeTool => NativeEditorType is not null || NativeMemory;
    public string? Source { get; init; }
    public string? DisplayName { get; init; }
    public string? SettingsKey { get; init; }
    public JsonElement? OutputSchema { get; init; }
    public JsonElement? Annotations { get; init; }
    public string? Namespace { get; init; }
    internal Func<JsonElement, bool>? ReplayScope { get; init; }
    internal bool ReplayCurrentTurnOnly { get; init; }
}

public static class LocalPlugins
{
    // A 262,144-character script can expand sixfold in JSON. A 20 MiB PNG needs ~27 MiB as base64.
    internal const int ArgumentLimit = 2 * 1024 * 1024;
    internal const int ResultLimit = 32 * 1024 * 1024;

    public static LocalTool CurrentDateTime { get; } = Tool("get_current_date_time", "Get the current date and time in UTC and on the client device.", [], (_, _) =>
    {
        var now = DateTimeOffset.UtcNow;
        return new { utcNow = now.UtcDateTime, localNow = now.ToLocalTime() };
    });

    private sealed record Field(string Name, string Type, string Description, bool Required = false, int MinLength = 1);
    private static Field Text(string name, string description, bool required = false, int min = 1) => new(name, "string", description, required, min);
    private static Field Limit(bool required = false) => new("limit", "integer", "Maximum number of results.", required);
    private static readonly Field Query = Text("query", "Words or word prefixes to search for.", true);
    private static readonly Field Provider = Text("provider", "Provider key or display name.", true);
    private static readonly Field Type = Text("type", "Optional model type, such as language, image, or speech.");
    private static readonly Field ConversationId = Text("conversationId", "Local conversation ID.", true);
    private static readonly Field[] ProviderFilters = [Text("country", "Exact ISO country code, e.g. NL."),
        Text("inferenceRegion", "Exact inference region, e.g. Europe."), Limit()];

    public static IReadOnlyList<LocalPlugin> All { get; } = [
        new("local-artificial-intelligence", "Artificial Intelligence", "Look up providers and models in your Gateway catalog.", [
            Tool("local_ai_providers_list", "List providers in the Gateway model catalog.", ProviderFilters, (a, c) => ProviderResults(a, c, false)),
            Tool("local_ai_provider_countries_list", "List provider country codes and their provider counts.", [], (_, c) => Countries(c)),
            Tool("local_ai_providers_search", "Search providers in the Gateway model catalog.", [Query, .. ProviderFilters], (a, c) => ProviderResults(a, c, true)),
            Tool("local_ai_models_search", "Search models and capabilities in the Gateway catalog.",
                [Query with { MinLength = 0 }, Provider with { Required = false }, Type, Limit(true)], (a, c) => Models(a, c, true)),
            Tool("local_ai_models_list_by_provider", "List Gateway models by provider, optionally filtered by type.", [Provider, Type, Limit()], (a, c) => Models(a, c, false))
        ]),
        new("local-conversations", "Chat History", "Allow the selected model to read conversation history and delete conversations other than the active one.", [
            Tool("local_conversations_list_all", "List conversation summaries for the current profile.", [], (_, c, ct) => ListHistory(c, ct)),
            Tool("local_conversations_search_text", "Search conversations. All query words must occur in the same text part.",
                [Query, Limit()], SearchHistory),
            Tool("local_conversations_get_conversation", "Get the text of a conversation by ID.", [ConversationId], GetHistory),
            Tool("local_conversations_delete_conversation", "Delete a conversation other than the active conversation by ID.", [ConversationId], DeleteHistory)
        ]) { LabelResource = "ChatHistory" },
        new("local-charts", "Charts", "Teach the model how to include native bar and line charts in Windows replies.", [
            Tool("local_chart_instructions", "Get the format and an example for displaying a native bar or line chart in your reply. Call when a chart would help.",
                [], (_, _) => NativeChartInstructions)
        ]),
        EditorTools.Canvas,
        MemoryTools.Plugin,
        .. WindowsLocalPlugins.All
    ];

    public static IReadOnlyList<LocalTool> Enabled(IEnumerable<string>? ids) => All
        .Where(plugin => ids?.Contains(plugin.Id, StringComparer.Ordinal) == true).SelectMany(plugin => plugin.Tools).ToArray();

    public static IReadOnlyList<LocalTool> ForRoute(IReadOnlyList<LocalTool> tools, ChatTarget target, ChatProtocol protocol)
        => target == ChatTarget.Gateway && protocol == ChatProtocol.ApiChat ? tools
            : tools.Where(tool => !tool.RequiresGatewayApproval).ToArray();

    internal static async ValueTask<(JsonElement? Output, string? Error)> ExecuteAsync(LocalTool tool, JsonElement input, LocalToolContext context,
        CancellationToken ct, Action<EditorMarkdown>? capture = null)
    {
        ct.ThrowIfCancellationRequested();
        if (tool.Editor) return await EditorTools.ExecuteAsync(tool, input, context, ct, capture);
        if (input.ValueKind != JsonValueKind.Object || input.GetRawText().Length > ArgumentLimit)
            return (null, "Expected a bounded JSON object for tool arguments.");
        if (tool.ReturnsToolContent || tool.ValidateOwnInput)
        {
            try
            {
                var result = await tool.Run(input, context, ct);
                ct.ThrowIfCancellationRequested();
                var output = tool.ReturnsToolContent ? result is JsonElement value ? value : JsonSerializer.SerializeToElement(result, PortableConversations.Json)
                    : JsonSerializer.SerializeToElement(new { content = Array.Empty<object>(), structuredContent = result }, PortableConversations.Json);
                return output.GetRawText().Length <= ResultLimit ? (output, null) : (null, "Tool result is too large.");
            }
            catch (ClientFailure error) { return (null, error.Message); }
        }
        var properties = tool.Schema.GetProperty("properties");
        foreach (var required in tool.Schema.GetProperty("required").EnumerateArray())
            if (!input.TryGetProperty(required.GetString()!, out _)) return (null, $"Missing argument: {required.GetString()}.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in input.EnumerateObject())
        {
            if (!seen.Add(field.Name) || !properties.TryGetProperty(field.Name, out var property)) return (null, "Unknown or duplicate tool argument.");
            var valid = property.GetProperty("type").GetString() == "string"
                ? field.Value.ValueKind == JsonValueKind.String && field.Value.GetString() is { Length: <= 4096 } s
                    && s.Trim().Length >= property.GetProperty("minLength").GetInt32()
                : field.Value.ValueKind == JsonValueKind.Number && field.Value.TryGetInt32(out var value) && value > 0;
            if (!valid) return (null, $"Invalid argument: {field.Name}.");
        }
        try
        {
            var result = await tool.Run(input, context, ct);
            ct.ThrowIfCancellationRequested();
            var output = JsonSerializer.SerializeToElement(new { content = Array.Empty<object>(), structuredContent = result }, PortableConversations.Json);
            return output.GetRawText().Length <= ResultLimit ? (output, null) : (null, "Result is too large. Try a narrower search.");
        }
        catch (ClientFailure error) { return (null, error.Message); }
        catch (ContentStorageFailure error) { return (null, error.Message); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return (null, "Windows could not access the local store."); }
    }

    private static LocalTool Tool(string name, string description, Field[] fields, Func<JsonElement, LocalToolContext, object> run) =>
        Tool(name, description, fields, (args, context, _) => ValueTask.FromResult(run(args, context)));

    private static LocalTool Tool(string name, string description, Field[] fields, Func<JsonElement, LocalToolContext, CancellationToken, ValueTask<object>> run) =>
        new(name, description, JsonSerializer.SerializeToElement(new { type = "object", additionalProperties = false,
            properties = fields.ToDictionary(f => f.Name, f => f.Type == "string"
                ? (object)new { type = f.Type, description = f.Description, minLength = f.MinLength, maxLength = 4096 }
                : new { type = f.Type, description = f.Description, minimum = 1 }),
            required = fields.Where(f => f.Required).Select(f => f.Name) }), run);

    private static string Arg(JsonElement args, string key) => PortableConversations.String(args, key)?.Trim() ?? "";
    private static int Max(JsonElement args, int fallback = 50, int ceiling = 500) => args.TryGetProperty("limit", out var n)
        ? Math.Clamp(n.GetInt32(), 1, ceiling) : fallback;
    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static bool Contains(string? text, string term) => text?.Contains(term, StringComparison.OrdinalIgnoreCase) == true;
    private static string[] Words(string text) => Regex.Matches(text, @"[\p{L}\p{N}]+").Select(match => match.Value).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    private static bool Match(string[] query, string text)
    {
        if (query.Length == 0) return true;
        var terms = Words(text);
        return query.All(q => terms.Any(term => term.StartsWith(q, StringComparison.OrdinalIgnoreCase)));
    }

    private static IEnumerable<ProviderProfile> Providers(LocalToolContext context) => context.Catalog.SelectMany(ProviderIds)
        .Distinct(StringComparer.OrdinalIgnoreCase).Select(id => ProviderDirectory.Find(id) ?? new(id, id, null, null, null, null, null));

    private static IEnumerable<string> ProviderIds(CatalogItem item) => item.Providers.Length != 0 ? item.Providers
        : item.Id.IndexOf('/') is > 0 and var slash ? [item.Id[..slash]] : [];

    private static object ProviderResults(JsonElement args, LocalToolContext context, bool search)
    {
        var country = Arg(args, "country"); var region = Arg(args, "inferenceRegion"); var query = Words(Arg(args, "query"));
        var matches = Providers(context).Where(p => (country.Length == 0 || Same(country, p.Country))
            && (region.Length == 0 || p.Regions?.Any(r => Same(r, region)) == true)
            && (!search || Match(query, $"{p.Id} {p.Name} {p.Description} {p.Category} {p.Country} {string.Join(' ', p.Regions ?? [])}")))
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Id, StringComparer.Ordinal).ToArray();
        var items = matches.Take(Max(args)).Select(p => new { key = p.Id, p.Name, p.Description, providerCountry = p.Country,
            inferenceRegions = p.Regions, urls = p.HomepageOrigin is { } site ? new { website = site } : null }).ToArray();
        return new { total = matches.Length, count = items.Length, items };
    }

    private static object Countries(LocalToolContext context)
    {
        var items = Providers(context).Where(p => !string.IsNullOrWhiteSpace(p.Country)).GroupBy(p => p.Country!.Trim().ToUpperInvariant())
            .OrderBy(group => group.Key, StringComparer.Ordinal).Select(group => new { code = group.Key, providerCount = group.Count() }).ToArray();
        return new { total = items.Length, count = items.Length, items };
    }

    private static object Models(JsonElement args, LocalToolContext context, bool search)
    {
        var provider = Arg(args, "provider"); var type = Arg(args, "type"); var query = Words(Arg(args, "query"));
        var providers = Providers(context).ToArray();
        var exact = providers.Where(p => Same(p.Id, provider) || Same(p.Name, provider)).ToArray();
        var keys = (exact.Length != 0 ? exact : providers.Where(p => Contains(p.Id, provider) || Contains(p.Name, provider)))
            .Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var matches = context.Catalog.Where(m => (provider.Length == 0 || ProviderIds(m).Any(keys.Contains))
            && (type.Length == 0 || Contains(m.Type, type)) && (!search || Match(query, $"{m.Id} {m.Name} {m.Description} {m.Type} {string.Join(' ', m.Tags)}")))
            .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ThenBy(m => m.Id, StringComparer.Ordinal).ToArray();
        var data = matches.Take(Max(args)).ToArray();
        return search ? new { data } : new { total = matches.Length, count = data.Length, data };
    }

    private static IEnumerable<UIMessage> Visible(Conversation conversation) => conversation.Messages.Where(m => m.Role is Role.user or Role.assistant);
    private static IEnumerable<string> TextParts(UIMessage message) => message.Parts.Where(part => part.Type == "text")
        .Select(PortableConversations.Element).Where(part => PortableConversations.String(
            PortableConversations.Value(PortableConversations.Value(part, "providerMetadata"), "streaik"), "attachmentName") is null)
        .Select(part => PortableConversations.String(part, "text")).OfType<string>().Where(text => !string.IsNullOrWhiteSpace(text));

    private static ConversationLibrary History(LocalToolContext c) => c.History ?? new(c.State, c.Profile);

    private static async ValueTask<object> ListHistory(LocalToolContext c, CancellationToken ct) => new { conversations = (await History(c).ListAsync(ct)).Select(record => new
    { record.Id, metadata = new { name = record.Title }, messageCount = Visible(record).Count(), activityAt = record.Updated }) };

    private static async ValueTask<object> SearchHistory(JsonElement args, LocalToolContext c, CancellationToken ct)
    {
        var query = Words(Arg(args, "query"));
        if (query.Length == 0) throw new ClientFailure("Enter at least one search word.");
        var matches = (await History(c).ListAsync(ct)).SelectMany(record => Visible(record).SelectMany(message => TextParts(message)
            .Where(text => Match(query, text)).Select(text => new { conversationId = record.Id, title = record.Title,
                messageId = message.Id, message.Role, text = Excerpt(text, query), activityAt = record.Updated })));
        return new { results = matches.Take(Max(args, 20, 50)).ToArray() };
    }

    private static string Excerpt(string text, string[] query)
    {
        var index = text.IndexOf(query[0], StringComparison.OrdinalIgnoreCase);
        var start = Math.Max(0, index - 80);
        return (start > 0 ? "…" : "") + text.Substring(start, Math.Min(400, text.Length - start)) + (text.Length - start > 400 ? "…" : "");
    }

    private static async Task<Conversation> FindHistory(JsonElement args, ConversationLibrary history, CancellationToken ct) => await history.FindAsync(Arg(args, "conversationId"), ct)
        ?? throw new ClientFailure("Conversation not found.");

    private static async ValueTask<object> GetHistory(JsonElement args, LocalToolContext c, CancellationToken ct)
    {
        var record = await FindHistory(args, History(c), ct);
        return new { record.Id, metadata = new { name = record.Title, updatedAt = record.Updated }, messages = Visible(record)
            .Select(message => new { message.Id, message.Role, parts = TextParts(message).Select(text => new { type = "text", text }).ToArray() })
            .Where(message => message.parts.Length != 0) };
    }

    private static async ValueTask<object> DeleteHistory(JsonElement args, LocalToolContext c, CancellationToken ct)
    {
        if (!c.AllowHistoryDeletion) throw new ClientFailure("Chat history deletion is not available on this route.");
        var history = History(c);
        var record = await FindHistory(args, history, ct);
        if (record.Id == c.ActiveConversation || c.IsConversationRunning?.Invoke(record.Id) == true)
            throw new ClientFailure("The active conversation cannot be deleted by a tool.");
        ct.ThrowIfCancellationRequested();
        await history.DeleteAsync(record, ct);
        return new { deletedId = record.Id, status = "deleted" };
    }

    public const string NativeChartInstructions = """
        Put strict JSON inside a closed `winui-chart` Markdown fence, on its own lines. Use native WinUI chart property names exactly as shown. No XAML, JavaScript, remote references, or Chart.js. Use BarSeries or LineSeries. XAxis and YAxis are zero-based indexes into Axes; X uses CategoryAxis with unique string labels, Y uses LinearAxis with finite numeric values. XValues and YValues must have the same length. Series sharing a category axis must use the same labels in the same order. Use at most 8 series and 1024 points per series (4096 total). Only BarSeries may specify Orientation (Vertical or Horizontal).

        ```winui-chart
        {"Type":"Chart","ShowLegend":true,"LegendTitle":"Quarterly revenue","Axes":[{"Type":"CategoryAxis","Label":"Quarter"},{"Type":"LinearAxis","Label":"Revenue"}],"Series":[{"Type":"BarSeries","Title":"Revenue","XAxis":0,"YAxis":1,"XValues":{"ItemsSource":["Q1","Q2","Q3"]},"YValues":{"ItemsSource":[14,19,22]}}]}
        ```
        """;
}

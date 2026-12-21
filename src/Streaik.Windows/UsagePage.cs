using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using Icon = FluentIcons.Common.Icon;
using static Streaik.Windows.UsageVisuals;
using static Streaik.Client.UsageFormatting;

namespace Streaik.Windows;

internal sealed class UsagePage : Grid
{
    private static readonly (string Key, string Label, Icon Icon, (string Key, string Label, Icon Icon)[] Sections)[] Groups =
    [
        ("overview", "UsageOverview", Icon.Apps, [("summary", "UsageSummary", Icon.Info), ("conversations", "UsageConversations", Icon.Chat), ("activity", "UsageActivity", Icon.Pulse),
            ("parts", "UsageParts", Icon.Document), ("attachments", "UsageAttachments", Icon.Attach), ("rich", "UsageRichParts", Icon.Code)]),
        ("models", "ChatArtificialIntelligence", Icon.BrainCircuit, [("models", "Models", Icon.Box), ("agents", "Agents", Icon.Bot),
            ("providers", "Providers", Icon.PlugConnected), ("matrix", "UsageMatrix", Icon.Connector)]),
        ("tokens", "UsageConsumption", Icon.NumberSymbol, [("tokens", "UsageTokens", Icon.TextWordCount), ("cost", "UsageCost", Icon.Money),
            ("models", "Models", Icon.Box), ("outliers", "UsageOutliers", Icon.Star)]),
        ("performance", "UsagePerformance", Icon.TopSpeed, [("summary", "UsageSummary", Icon.Info), ("ttft", "UsageTtft", Icon.Timer), ("tps", "UsageThroughput", Icon.ArrowRight)]),
        ("tools", "Tools", Icon.Toolbox, [("tools", "Tools", Icon.Wrench), ("states", "UsageStates", Icon.RadioButton), ("results", "UsageResults", Icon.Checkmark)]),
        ("media", "UsageMedia", Icon.Image, [])
    ];
    private static readonly (ContentCollection Kind, string Label)[] Media =
    [(ContentCollection.Images, "Images"), (ContentCollection.Speech, "Speech"), (ContentCollection.Transcriptions, "Transcriptions"), (ContentCollection.Videos, "Videos")];

    private readonly StackPanel _view = new() { Name = "UsageContent", Spacing = 12, Margin = new Thickness(12, 4, 12, 20) };
    private readonly Dictionary<string, string> _selected = Groups.Where(g => g.Sections.Length > 0).ToDictionary(g => g.Key, g => g.Sections[0].Key);
    private readonly NavigationView _sections;
    private readonly ScrollViewer _scroll;
    private readonly CancellationToken _token;
    private readonly Func<CancellationToken, Task<UsageAnalytics>>? _read;
    private readonly Func<ContentCollection, CancellationToken, Task<MediaUsage>>? _readMedia;
    private UsageAnalytics? _data;
    private ModelCosts.Summary? _modelCosts;
    private MediaUsage?[]? _media;
    private string _group = "overview";
    private bool _updating, _loading, _mediaLoading, _failed;

    internal UsagePage(TextBlock heading, NavigationView groups, NavigationView sections, CancellationToken token,
        Func<CancellationToken, Task<UsageAnalytics>>? read, Func<ContentCollection, CancellationToken, Task<MediaUsage>>? readMedia)
    {
        Name = "UsagePage";
        _sections = sections; _token = token; _read = read; _readMedia = readMedia;
        groups.Name = "UsageGroups"; sections.Name = "UsageSections";
        sections.OpenPaneLength = 145;
        sections.IsPaneOpen = true;
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        RowDefinitions.Add(new());
        heading.Margin = new Thickness(12, 12, 12, 0);
        Children.Add(heading); SetRow(groups, 1); Children.Add(groups);
        _scroll = new ScrollViewer { Content = _view, HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalContentAlignment = HorizontalAlignment.Stretch };
        sections.Content = _scroll;
        SetRow(sections, 2); Children.Add(sections);
        foreach (var group in Groups) groups.MenuItems.Add(Tab(group.Key, group.Label, group.Icon));
        groups.SelectedItem = groups.MenuItems[0];
        groups.SelectionChanged += (_, _) =>
        {
            if (groups.SelectedItem is not NavigationViewItem { Tag: string key } || _group == key) return;
            _group = key; BuildSections(); ShowSelection();
        };
        sections.SelectionChanged += (_, _) =>
        {
            if (_updating || sections.SelectedItem is not NavigationViewItem { Tag: string key }) return;
            _selected[_group] = key; ShowSelection();
        };
        BuildSections();
        Loaded += (_, _) => ShowSelection();
    }

    private static NavigationViewItem Tab(string key, string label, Icon icon) => new NavigationViewItem { Tag = key, Icon = MainWindow.FluentIconOf(icon) }
        .Localize(ContentControl.ContentProperty, label).Localize(AutomationProperties.NameProperty, label);

    private void BuildSections()
    {
        _updating = true;
        _sections.MenuItems.Clear();
        var sections = Groups.First(item => item.Key == _group).Sections;
        _sections.IsPaneVisible = sections.Length > 0;
        foreach (var (key, label, icon) in sections)
        {
            var tab = Tab(key, label, icon);
            _sections.MenuItems.Add(tab);
            if (key == _selected[_group]) _sections.SelectedItem = tab;
        }
        _updating = false;
    }

    private void ShowSelection()
    {
        if (_token.IsCancellationRequested) return;
        _view.Children.Clear();
        _scroll.ChangeView(null, 0, null, true);
        if (_read is null) { _view.Children.Add(Label(L.Text("UsageNoData"))); return; }
        if (_group == "media")
        {
            if (_media is not null) RenderMedia(_media);
            else { Progress(); if (!_mediaLoading) _ = LoadMediaAsync(); }
        }
        else if (_data is { } data) Render(data, _group + ":" + _selected[_group]);
        else if (_failed) Retry("UsageLoadFailed", () => { _failed = false; ShowSelection(); });
        else { Progress(); if (!_loading) _ = LoadAsync(); }
    }

    private void Progress()
    {
        var ring = new ProgressRing { IsActive = true, Width = 28, Height = 28, HorizontalAlignment = HorizontalAlignment.Center };
        ring.Localize(AutomationProperties.NameProperty, "UsageLoading");
        _view.Children.Add(ring);
    }

    private void Retry(string reason, Action retry)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(Label(L.Text(reason)));
        var button = new Button().Localize(ContentControl.ContentProperty, "Retry");
        button.Click += (_, _) => retry(); row.Children.Add(button); _view.Children.Add(row);
    }

    private async Task LoadAsync()
    {
        _loading = true;
        try { _data = await _read!(_token); }
        catch (OperationCanceledException) when (_token.IsCancellationRequested) { return; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or HttpRequestException or OperationCanceledException)
        { _failed = true; }
        finally { _loading = false; }
        if (_group != "media") ShowSelection();
    }

    private async Task LoadMediaAsync()
    {
        _mediaLoading = true;
        try
        {
            var results = new MediaUsage?[Media.Length];
            for (int i = 0; i < Media.Length; i++)
            {
                _token.ThrowIfCancellationRequested();
                try { results[i] = await _readMedia!(Media[i].Kind, _token); }
                catch (Exception error) when (!_token.IsCancellationRequested && error is (IOException or UnauthorizedAccessException or System.Text.Json.JsonException or HttpRequestException or OperationCanceledException)) { }
            }
            _media = results;
        }
        catch (OperationCanceledException) when (_token.IsCancellationRequested) { return; }
        finally { _mediaLoading = false; }
        if (_group == "media") ShowSelection();
    }

    private void Add(params UIElement[] elements) { foreach (var element in elements) _view.Children.Add(element); }

    private void RenderMedia(MediaUsage?[] media)
    {
        if (media.Any(item => item is null)) Retry("UsageMediaLoadFailed", () => { _media = null; ShowSelection(); });
        Add(Table(null, ["UsageMedia", "UsageCount", "UsageReportedCost", "UsageCoverage"], media.Select((item, i) => new[]
        {
            L.Text(Media[i].Label), item is null ? "—" : Number(item.Count), ReportedCost(item?.Cost),
            item is { Cost: not null } && item.Priced < item.Count ? $"{Number(item.Priced)} / {Number(item.Count)}" : "—"
        }).ToArray()));
        var saved = Media.Select((entry, i) => (entry, Item: media[i])).Where(row => row.Item is not null).ToArray();
        var video = media[^1];
        Add(Layout(340, Bars("UsageSavedMedia", saved.Select(row => L.Text(row.entry.Label)), saved.Select(row => (double)row.Item!.Count)),
            Bars("UsageVideoStatus", new[] { "UsageCompleted", "UsagePending", "UsageFailed" }.Select(key => L.Text(key)),
                video is { Count: > 0 } ? new double[] { video.Completed, video.Pending, video.Failed } : Array.Empty<double>())));
    }

    private void Render(UsageAnalytics a, string key)
    {
        switch (key)
        {
            case "overview:summary":
                Add(Layout(130, Kpi("UsageAgentic", AgenticScore(a.AgenticScore)), Kpi("UsageConversations", Number(a.Conversations)), Kpi("UsageMessages", Number(a.Messages)),
                    Kpi("Models", Number(a.ModelStats.Count)), Kpi("Agents", Number(a.AgentStats.Count)),
                    Kpi("UsageTotalTokens", a.MessagesWithUsage > 0 ? Compact(a.TotalTokens) : "—"), Kpi("UsageEstimatedCost", ReportedCost(a.MessagesWithCost > 0 ? a.TotalCost : null))),
                    Layout(340, Counts("UsageRoleMix", a.RoleCounts), Trend("UsageMessagesOverTime", a.DailyMessages))); break;
            case "overview:conversations":
                double[] buckets = new double[5];
                foreach (var c in a.ConversationFacts) buckets[c.MessageCount <= 2 ? 0 : c.MessageCount <= 5 ? 1 : c.MessageCount <= 10 ? 2 : c.MessageCount <= 20 ? 3 : 4]++;
                Add(Layout(340, Bars("UsageConversationSizes", new[] { "0–2", "3–5", "6–10", "11–20", "21+" }, a.Conversations > 0 ? buckets : Array.Empty<double>()),
                    Ranking(a, "UsageTopConversations", c => c.MessageCount))); break;
            case "overview:activity": Add(Layout(340, Counts("UsageHour", a.HourCounts, ordered: true), Trend("UsageDailyTokens", a.DailyTokens))); break;
            case "overview:parts": Add(Layout(130, Kpi("UsageParts", Number(a.Parts)), Kpi("UsageCharacters", Compact(a.TextChars))),
                Layout(340, Counts("UsagePartTypes", a.ContentTypeCounts), Counts("UsageSources", a.SourceTypeCounts))); break;
            case "overview:attachments": Add(Counts("UsageAttachmentTypes", a.AttachmentTypeCounts)); break;
            case "overview:rich": Add(Layout(130, Kpi("UsageReasoning", Number(a.MessagesWithReasoning)), Kpi("UsageDataParts", Number(a.MessagesWithDataParts)),
                Kpi("UsageSources", Number(a.MessagesWithSources)), Kpi("UsageStructuredOutput", Number(a.MessagesWithStructuredOutput)))); break;
            case "models:models": Entity(a.ModelStats, false); break;
            case "models:agents": Entity(a.AgentStats, true); break;
            case "models:providers":
                var providers = a.ProviderStats.Values.OrderByDescending(p => p.Count).ThenBy(p => p.Label).Take(15).ToArray();
                Add(Layout(340, Bars("UsageTopProviders", providers.Select(p => p.Label), providers.Select(p => (double)p.Count)),
                    Bars("UsageModelsPerProvider", providers.Select(p => p.Label), providers.Select(p => (double)p.Models.Count)))); break;
            case "models:matrix":
                var topProviders = a.ProviderStats.Values.OrderByDescending(p => p.Count).ThenBy(p => p.Label).Take(8).ToArray();
                var counts = a.MessageFacts.Where(f => f.EntityKind == "model").GroupBy(f => (f.ModelKey, f.ProviderKey)).ToDictionary(g => g.Key, g => g.Count());
                Add(Plot("UsageProviderMatrix", topProviders.Select(p => p.Label).ToArray(), UsageAnalytics.TopEntities(a.ModelStats, 8)
                    .Select(m => new Series(m.Label, topProviders.Select(p => (double)counts.GetValueOrDefault((m.Key, p.Key))).ToArray())).ToArray())); break;
            case "tokens:tokens":
                string Token(double v) => a.MessagesWithUsage > 0 ? Compact(v) : "—";
                Add(Layout(130, Kpi("UsageInputTokens", Token(a.InputTokens)), Kpi("UsageOutputTokens", Token(a.OutputTokens)), Kpi("UsageTotalTokens", Token(a.TotalTokens))),
                    Layout(340, Bars("UsageTokenBreakdown", new[] { L.Text("UsageInputTokens"), L.Text("UsageOutputTokens") }, a.MessagesWithUsage > 0 ? new[] { a.InputTokens, a.OutputTokens } : Array.Empty<double>()),
                        Trend("UsageDailyTokens", a.DailyTokens))); break;
            case "tokens:cost": Add(Kpi("UsageEstimatedCost", ReportedCost(a.MessagesWithCost > 0 ? a.TotalCost : null)),
                Layout(340, Trend("UsageDailyCost", a.DailyCost, cost: true), Ranking(a, "UsageTopCosts", c => c.Cost, cost: true))); break;
            case "tokens:models": RenderModelCosts(_modelCosts ??= ModelCosts.Build(a.MessageFacts)); break;
            case "tokens:outliers":
                FrameworkElement Outliers(string title, Func<UsageMessageFact, double> metric) => Table(title, ["UsageConversation", "UsageTokens", "UsageCost", "UsageModelAgent"],
                    a.MessageFacts.Where(f => metric(f) > 0).OrderByDescending(metric).Take(12).Select(f => new[] { f.ConversationName, Compact(f.Tokens), ReportedCost(f.ReportedCost), f.EntityLabel ?? "—" }).ToArray());
                Add(Layout(430, Outliers("UsageLargestTokens", f => f.Tokens), Outliers("UsageLargestCost", f => f.Cost))); break;
            case "performance:summary":
                var measured = a.MessageFacts.Where(f => f.Ttft is not null || f.Tps is not null).ToArray();
                var ttft = UsageAnalytics.Summarize(measured.Select(f => f.Ttft)); var tps = UsageAnalytics.Summarize(measured.Select(f => f.Tps));
                Add(Layout(130, Kpi("UsageAverageTtft", Metric(ttft?.Mean, "s")), Kpi("UsageP95Ttft", Metric(ttft?.P95, "s")), Kpi("UsageAverageThroughput", Metric(tps?.Mean, "tok/s")),
                    Kpi("UsageMeasuredResponses", Number(measured.Length))), Layout(340, MetricTrend(measured, true), MetricTrend(measured, false))); break;
            case "performance:ttft": case "performance:tps": Performance(a, key.EndsWith("ttft", StringComparison.Ordinal)); break;
            case "tools:tools":
                var tools = Tools(a);
                Add(Kpi("UsageMessagesWithTools", Number(a.MessagesWithTools)), Bars("UsageTopTools", tools.Select(t => t.Label), tools.Select(t => (double)t.Count))); break;
            case "tools:states":
                var states = Tools(a);
                Add(Layout(340, Counts("UsageToolStates", a.ToolStateCounts), Plot("UsageToolOutcomes", states.Select(t => t.Label).ToArray(),
                    [new(L.Text("UsageSuccess"), states.Select(t => (double)t.Success).ToArray()), new(L.Text("UsageErrors"), states.Select(t => (double)t.Error).ToArray()),
                        new(L.Text("UsagePending"), states.Select(t => (double)t.Pending).ToArray())]))); break;
            case "tools:results": Add(Counts("UsageToolResultTypes", a.ToolResultTypeCounts)); break;
        }
    }

    private void RenderModelCosts(ModelCosts.Summary summary)
    {
        var (total, rows) = summary;
        static string Coverage(ModelCosts.Metrics metrics) => metrics.Coverage is { } fraction
            ? $"{Percent(fraction)} ({Number(metrics.Reported)} / {Number(metrics.Requests)})" : "—";
        var (labels, series) = ModelCosts.Timeline(rows.Where(row => row.ByDay.Count > 0).Take(6).ToArray());
        Add(Layout(145, Kpi("UsageTotalModelCost", ReportedCost(total.Cost)), Kpi("UsageCostPerRequest", ReportedCost(total.Average)),
                Kpi("UsageCostPerMillionTokens", ReportedCost(total.PerMillion)), Kpi("UsageRequests", Number(total.Requests)),
                Kpi("UsageCostCoverage", Coverage(total))),
            Layout(340, CostRanking("UsageTopModelsByCost", rows.Where(row => row.Metrics.Cost is not null)
                .Take(8).Select(row => (row.Model, row.Metrics.Cost!.Value)).ToArray()),
                Plot("UsageCumulativeModelCost", labels, series.Select(s => new Series(s.Name, s.Values)).ToArray(), line: true, cost: true, showLegend: true)),
            Table("UsageModelCostComparison", ["Model", "UsageCostTotal", "UsageCostPerRequest", "UsageCostPerMillionTokens", "UsageRequests", "UsageCostCoverage", "UsageSpendShare"],
                rows.Select(row => new[] { row.Model, ReportedCost(row.Metrics.Cost), ReportedCost(row.Metrics.Average), ReportedCost(row.Metrics.PerMillion),
                    Number(row.Metrics.Requests), Percent(row.Metrics.Coverage), Percent(row.Share) }).ToArray(), wide: true));
    }

    private void Entity(IReadOnlyDictionary<string, UsageEntityStat> stats, bool agent)
    {
        var all = UsageAnalytics.TopEntities(stats, stats.Count).ToArray(); var top = all.Take(12).ToArray();
        Add(Layout(340, Bars(agent ? "UsageTopAgents" : "UsageTopModels", top.Select(s => s.Label), top.Select(s => (double)s.Count)),
                Bars(agent ? "UsageAgentTokens" : "UsageModelTokens", top.Select(s => s.Label), top.Select(s => s.Tokens))),
            Table(null, [agent ? "UsageAgent" : "Model", "UsageMessages", "UsageTokens", "UsageCost"],
                all.Select(s => new[] { s.Label, Number(s.Count), Compact(s.Tokens), ReportedCost(s.MessagesWithCost > 0 ? s.Cost : null) }).ToArray()));
    }

    private void Performance(UsageAnalytics data, bool firstToken)
    {
        var rows = data.MessageFacts.Where(f => f.EntityKind is not null && f.EntityKey is not null && f.EntityLabel is not null)
            .GroupBy(f => (f.EntityKind, f.EntityKey)).Select(g => (Kind: g.Key.EntityKind, Label: g.First().EntityLabel!, Summary: UsageAnalytics.Summarize(g.Select(f => firstToken ? f.Ttft : f.Tps))))
            .Where(g => g.Summary is not null).OrderByDescending(g => g.Summary!.Count).ThenBy(g => g.Label).ToArray();
        var unit = firstToken ? "s" : "tok/s";
        Add(Layout(340, new[] { "model", "agent" }.Select(kind =>
        {
            var top = rows.Where(r => r.Kind == kind).Take(12).ToArray();
            return Bars(kind == "agent" ? "Agents" : "Models", top.Select(r => r.Label), top.Select(r => r.Summary!.Mean), L.Text("UsageAverage") + " (" + unit + ")");
        }).ToArray()), Table(null, ["Name", "UsageResponses", "UsageAverage", "UsageMedian", "UsageP95"],
            rows.Select(r => new[] { r.Label, Number(r.Summary!.Count), Metric(r.Summary.Mean, unit), Metric(r.Summary.Median, unit), Metric(r.Summary.P95, unit) }).ToArray()));
    }

    private static UsageToolStat[] Tools(UsageAnalytics a) => a.ToolStats.Values.OrderByDescending(p => p.Count).ThenBy(p => p.Label).Take(15).ToArray();

    private static FrameworkElement Ranking(UsageAnalytics data, string title, Func<UsageConversationFact, double> metric, bool cost = false)
    {
        var top = data.ConversationFacts.Where(c => metric(c) > 0).OrderByDescending(metric).Take(12).ToArray();
        return Bars(title, top.Select(c => c.Name), top.Select(metric), cost: cost);
    }
}

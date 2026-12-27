using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Streaik.Client;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private static Border MediaCardFooter(UIElement actions) => new()
    {
        BorderThickness = new(0, 1, 0, 0), Padding = new(0, 4, 0, 0),
        BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"], Child = actions
    };

    private enum AudioDetails { Speech, Transcription }

    private Task ShowMediaDetailsAsync(string title, string model, DateTimeOffset? timestamp, double? cost, JsonElement result,
        (string Label, FrameworkElement Panel)[] tabs, double height, Action<ContentDialog>? configure = null,
        JsonElement fallbackProviders = default, AudioDetails? audio = null)
    {
        var response = MediaField(result, "response");
        if ((audio is null || string.IsNullOrWhiteSpace(model)) && MediaField(response, "modelId") is { ValueKind: JsonValueKind.String } id
            && !string.IsNullOrWhiteSpace(id.GetString())) model = id.GetString()!;
        if (MediaField(response, "timestamp") is { ValueKind: JsonValueKind.String } at && at.TryGetDateTimeOffset(out var stamp)) timestamp = stamp;
        var providers = MediaField(result, "providerMetadata");
        if (providers.ValueKind != JsonValueKind.Object) providers = fallbackProviders;
        if (cost is null && MediaField(MediaField(providers, "gateway"), "cost") is { ValueKind: JsonValueKind.Number } price && price.TryGetDouble(out var amount)) cost = amount;

        var metadata = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        metadata.Children.Add(audio is not null ? AudioModelBadge(model) : MetricBadge(Icon.Box, L.Text("Model"), model));
        if (timestamp is { } time) metadata.Children.Add(MetricBadge(Icon.Clock, L.Text("Created"),
            audio is not null ? RelativeMessageTime(time, DateTimeOffset.UtcNow) : time.ToLocalTime().ToString("g"), time.ToLocalTime().ToString("F")));
        if (cost is { } value && double.IsFinite(value) && value >= 0) metadata.Children.Add(CostBadge(value, tool: audio != AudioDetails.Transcription));
        var badges = new ScrollViewer { Content = metadata, HorizontalScrollMode = ScrollMode.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var sections = new List<(string Label, FrameworkElement Panel)>(tabs);
        var (primaryLabel, primaryPanel) = sections[0];
        sections[0] = (primaryLabel, new StackPanel { Spacing = 8, Children = { badges, primaryPanel } });
        var headers = MediaField(response, "headers");
        if (headers.ValueKind == JsonValueKind.Object && headers.EnumerateObject().Any(field => field.Value.ValueKind == JsonValueKind.String && MediaResponseHeaders.IsSafe(field.Name)))
            sections.Add(("Headers", LazyMediaPanel(() => HeadersPanel(headers))));
        AddBody("MediaRequest", MediaField(MediaField(result, "request"), "body"));
        AddBody("MediaResponse", MediaField(response, "body"));
        if (providers.ValueKind == JsonValueKind.Object)
            foreach (var provider in providers.EnumerateObject())
            {
                if (provider.Value.ValueKind == JsonValueKind.Null || audio is not null && provider.Name == "gateway") continue;
                var name = provider.Name == "gateway" ? L.Text("Gateway") : ModelPickerPresentation.ProviderLabel(provider.Name);
                sections.Add((name, LazyMediaPanel(() => JsonViewer.ForValue(provider.Value, name))));
            }
        return ShowSettingsDialogAsync(title, TopSections(title, sections.ToArray()), 720, height, configure);

        void AddBody(string label, JsonElement body)
        {
            if (body.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return;
            var name = L.Text(label);
            sections.Add((name, LazyMediaPanel(() => JsonViewer.ForValue(body, name))));
        }
    }

    private Border AudioModelBadge(string model)
    {
        var label = L.Text("Model");
        if (!_preferences.ShowProviderLogo || ChatDecisions.QualifiedProvider(model) is not { } providerId
            || ProviderDirectory.Find(providerId) is not { } provider || provider.FaviconUri() is null)
            return MetricBadge(Icon.Box, label, model, model);

        var fallback = FluentIconOf(Icon.Box);
        fallback.FontSize = 14;
        var mark = new Grid { Children = { fallback } };
        var badge = MetricBadge(mark, label, model, model, out var caption);
        mark.Children.Add(new ProviderLogo(provider, loaded =>
        {
            fallback.Visibility = loaded ? Visibility.Collapsed : Visibility.Visible;
            caption.Text = ReplyIdentity.DisplayModelId(ChatTarget.Gateway, model, providerId, loaded) ?? model;
        }, 14, 0));
        return badge;
    }

    private static ContentControl LazyMediaPanel(Func<FrameworkElement> build)
    {
        var host = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        host.Loaded += (_, _) => host.Content ??= build();
        return host;
    }

    private static FrameworkElement HeadersPanel(JsonElement headers)
    {
        var fields = headers.EnumerateObject().Where(field => field.Value.ValueKind == JsonValueKind.String && MediaResponseHeaders.IsSafe(field.Name)).ToArray();
        var search = new TextBox().Localize(TextBox.PlaceholderTextProperty, "Search");
        AutomationProperties.SetName(search, $"{L.Text("Search")} Headers");
        var content = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        search.TextChanged += (_, _) => Filter();
        Filter();
        return new StackPanel { Spacing = 6, Children = { search, content } };

        void Filter()
        {
            var query = search.Text.Trim();
            var matches = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var field in fields)
                if ($"{field.Name}: {field.Value.GetString()}".Contains(query, StringComparison.OrdinalIgnoreCase)) matches[field.Name] = field.Value.GetString()!;
            content.Content = new JsonViewer(JsonSerializer.SerializeToElement(matches), "Headers");
        }
    }

    private static JsonElement MediaField(JsonElement result, string name) =>
        result.ValueKind == JsonValueKind.Object && result.TryGetProperty(name, out var value) ? value : default;
}

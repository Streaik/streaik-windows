using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace Streaik.Windows;

internal sealed class JassieBeatSpeechForm
{
    private readonly JsonObject _options;
    private readonly List<string> _tags;
    private readonly TextBox _entry = new TextBox().Localize(TextBox.HeaderProperty, "Tags");
    private readonly StackPanel _chips = new() { Orientation = Orientation.Horizontal, Spacing = 4 };
    private readonly NumberBox _duration = new NumberBox { Minimum = 1, Maximum = 240, SmallChange = 1,
        MinWidth = 0, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact }.Localize(NumberBox.HeaderProperty, "DurationSeconds");

    public FrameworkElement View { get; }

    public JassieBeatSpeechForm(JsonObject? options)
    {
        _options = options is null ? new() : (JsonObject)options.DeepClone();
        _tags = _options["tags"] is JsonValue tags && tags.TryGetValue<string>(out var text) ? Parse(text).ToList() : [];
        _duration.Value = _options["duration"] is JsonValue value && value.TryGetValue<double>(out var seconds)
            && seconds is >= 1 and <= 240 ? seconds : 60;
        var add = new Button { IsEnabled = false, VerticalAlignment = VerticalAlignment.Bottom }.Localize(ContentControl.ContentProperty, "Add");
        add.Click += (_, _) => Add();
        _entry.KeyDown += (_, args) => { if (args.Key == VirtualKey.Enter) { args.Handled = true; Add(); } };
        _entry.TextChanged += (_, _) => add.IsEnabled = Parse(_entry.Text).Length > 0;
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        Grid.SetColumn(add, 1);
        row.Children.Add(_entry);
        row.Children.Add(add);
        var tagsColumn = new StackPanel { Spacing = 4, Children = { row,
            new ScrollViewer { HorizontalScrollMode = ScrollMode.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollMode = ScrollMode.Disabled, Content = _chips } } };
        var view = new Grid { ColumnSpacing = 12 };
        view.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        view.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        Grid.SetColumn(_duration, 1);
        view.Children.Add(tagsColumn);
        view.Children.Add(_duration);
        View = view;
        Draw();
    }

    public JsonObject Read()
    {
        Add();
        if (_tags.Count == 0) _options.Remove("tags");
        else _options["tags"] = string.Join(", ", _tags);
        _options["duration"] = _duration.Value is >= 1 and <= 240 ? _duration.Value : 60;
        return _options;
    }

    private static string[] Parse(string text) => text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private void Add()
    {
        _tags.AddRange(Parse(_entry.Text));
        _entry.Text = "";
        Draw();
    }

    private void Draw()
    {
        _chips.Children.Clear();
        for (var i = 0; i < _tags.Count; i++)
        {
            var index = i;
            var remove = new Button { Content = $"{_tags[i]} ×" };
            AutomationProperties.SetName(remove, L.Text("Remove", _tags[i]));
            remove.Click += (_, _) => { _tags.RemoveAt(index); Draw(); };
            _chips.Children.Add(remove);
        }
    }
}

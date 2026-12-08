using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private StackPanel BuildTranscriptionSplitPreferences(List<Action> refreshActions)
    {
        var panel = SettingsPanel(L.Ref("Transcriptions"));
        var enabled = LabelSwitch(L.Ref("SplitLargeAudioFiles"), _transcriptionSettings.Split.Enabled);
        var issue = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = true }
            .Localize(InfoBar.MessageProperty, "SaveLocalSettingsFailed");
        var overlapValue = Caption("");
        var sizeValue = Caption("");
        panel.Children.Add(enabled);
        var overlap = AddSlider("TranscriptionChunkOverlap", overlapValue, TranscriptionSplitPreferences.MinOverlap, TranscriptionSplitPreferences.MaxOverlap);
        var size = AddSlider("TranscriptionMaxChunkSize", sizeValue, TranscriptionSplitPreferences.MinChunkSizeMb, TranscriptionSplitPreferences.MaxChunkSizeMb);
        panel.Children.Add(issue);

        var refreshing = false;
        bool Editable() => CanChangeConnection && _edition.Profile is not null;
        refreshActions.Add(Refresh);
        enabled.Toggled += (_, _) => Save(_transcriptionSettings.Split with { Enabled = enabled.IsOn });
        overlap.ValueChanged += (_, _) => Save(_transcriptionSettings.Split with { OverlapSeconds = (int)overlap.Value });
        size.ValueChanged += (_, _) => Save(_transcriptionSettings.Split with { ChunkSizeMb = (int)size.Value });
        Refresh();
        return panel;

        Slider AddSlider(string label, TextBlock value, int min, int max)
        {
            var group = new StackPanel { Spacing = 2 };
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.Children.Add(BodyText(L.Ref(label)));
            Grid.SetColumn(value, 1);
            row.Children.Add(value);
            var slider = new Slider { Minimum = min, Maximum = max, SmallChange = 1, LargeChange = 10, StepFrequency = 1 }
                .Localize(AutomationProperties.NameProperty, label);
            group.Children.Add(row);
            group.Children.Add(slider);
            panel.Children.Add(group);
            return slider;
        }

        void Refresh()
        {
            refreshing = true;
            var split = _transcriptionSettings.Split;
            enabled.IsEnabled = Editable();
            enabled.IsOn = split.Enabled;
            overlap.IsEnabled = size.IsEnabled = enabled.IsEnabled && split.Enabled;
            overlap.Value = split.OverlapSeconds;
            size.Value = split.ChunkSizeMb;
            overlapValue.Text = $"{split.OverlapSeconds} s";
            sizeValue.Text = $"{split.ChunkSizeMb} MB";
            refreshing = false;
        }

        void Save(TranscriptionSplitPreferences split)
        {
            if (refreshing || !Editable() || split == _transcriptionSettings.Split || _edition.Profile is not { } profile) return;
            var settings = _transcriptionSettings with { Split = split };
            try
            {
                _state.SaveTranscriptionSettings(profile, settings);
                _transcriptionSettings = settings;
                issue.IsOpen = false;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { issue.IsOpen = true; }
            Refresh();
        }
    }
}

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private DispatcherQueueTimer _messageTimeTimer = null!;
    private readonly Dictionary<TextBlock, DateTimeOffset> _messageTimes = [];

    private void InitializeMessageTimeRefresh()
    {
        _messageTimeTimer = _chat.DispatcherQueue.CreateTimer();
        _messageTimeTimer.Interval = TimeSpan.FromSeconds(15);
        _messageTimeTimer.Tick += (_, _) => RefreshMessageTimes();
        _chat.Loaded += (_, _) =>
        {
            if (_closed) return;
            RefreshMessageTimes();
            _messageTimeTimer.Start();
        };
        _chat.Unloaded += (_, _) => _messageTimeTimer.Stop();
    }

    private static TextBlock TimestampLabel() => new()
    {
        Style = (Style)Application.Current.Resources["ChatTimestampStyle"],
        Visibility = Visibility.Collapsed
    };

    private void SetMessageTime(TextBlock label, DateTimeOffset? timestamp)
    {
        if (timestamp is not { } time)
        {
            _messageTimes.Remove(label);
            label.Visibility = Visibility.Collapsed;
            return;
        }
        _messageTimes[label] = time;
        var exact = time.ToLocalTime().ToString("F");
        ToolTipService.SetToolTip(label, exact);
        AutomationProperties.SetHelpText(label, exact);
        label.Text = RelativeMessageTime(time, DateTimeOffset.UtcNow);
        label.Visibility = Visibility.Visible;
    }

    private void RefreshMessageTimes()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (label, timestamp) in _messageTimes)
        {
            var text = RelativeMessageTime(timestamp, now);
            if (label.Text != text) label.Text = text;
        }
    }

    private static string RelativeMessageTime(DateTimeOffset timestamp, DateTimeOffset now)
    {
        if (ChatMessageTime.Age(timestamp, now) is not { } age) return L.Text("JustNow");
        return L.Text($"MessageAge{age.Unit}{(age.Count == 1 ? "One" : "Other")}", age.Count);
    }
}

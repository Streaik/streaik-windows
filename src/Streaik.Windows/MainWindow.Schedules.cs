using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using Streaik.Vercel.Models;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private DispatcherTimer? _scheduleTimer;
    private readonly Dictionary<string, DateTimeOffset> _scheduleRetry = new();
    private ConversationSchedule? _scheduleDraft;
    private Border _scheduleSummary = null!;
    private TextBlock _scheduleText = null!;
    private Button _cancelSchedule = null!;
    private bool CanScheduleDraft => _conversationLibrary is not null && _conversation.Messages.Count == 0
        && _realtimeChat is null && RealtimeChatChoice() is null;
    private ConversationSchedule? DraftSchedule => _scheduleDraft is not null && CanScheduleDraft ? _scheduleDraft : null;

    private Border BuildScheduleCard()
    {
        var start = DraftSchedule?.Start ?? DateTime.Now.AddMinutes(5);
        var enabled = new ToggleSwitch { OnContent = "", OffContent = "", MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Right,
            IsOn = DraftSchedule is not null };
        AutomationProperties.SetName(enabled, L.Text("ChatSchedule"));
        var title = HostedChatToolTitle(L.Text("ChatSchedule"));
        title.VerticalAlignment = VerticalAlignment.Center;
        var heading = new Grid { ColumnSpacing = 8, Children = { title, enabled } };
        heading.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        heading.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        Grid.SetColumn(enabled, 1);
        var repeat = new ComboBox { Header = L.Text("ScheduleRepeat"), ItemsSource = Enum.GetNames<ScheduleFrequency>()
            .Select(name => L.Text("Schedule" + name)).ToArray(), SelectedIndex = (int)(DraftSchedule?.Frequency ?? ScheduleFrequency.Once) };
        var date = new CalendarDatePicker { Header = L.Text("ScheduleStart"), Date = new DateTimeOffset(start.Date) };
        var time = new TimePicker { Time = new TimeSpan(start.Hour, start.Minute, 0) };
        AutomationProperties.SetName(time, L.Text("ScheduleStart"));
        var fields = new StackPanel { Spacing = 8, Visibility = enabled.IsOn ? Visibility.Visible : Visibility.Collapsed,
            Children = { new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { repeat, date } }, time } };
        enabled.Toggled += (_, _) => Changed();
        repeat.SelectionChanged += (_, _) => Changed();
        date.DateChanged += (_, _) => Changed();
        time.TimeChanged += (_, _) => Changed();
        return HostedChatToolCard(new StackPanel { Spacing = 8, Children = { heading, fields } });

        void Changed()
        {
            fields.Visibility = enabled.IsOn ? Visibility.Visible : Visibility.Collapsed;
            _scheduleDraft = enabled.IsOn ? new((ScheduleFrequency)repeat.SelectedIndex,
                (date.Date?.Date ?? DateTime.MinValue).Add(time.Time), TimeZoneInfo.Local) : null;
            RefreshChatControls();
        }
    }

    private void BuildScheduleSummary()
    {
        _scheduleText = Caption("");
        _scheduleText.VerticalAlignment = VerticalAlignment.Center;
        _scheduleText.TextWrapping = TextWrapping.Wrap;
        _scheduleText.MaxWidth = 210;
        _cancelSchedule = IconButton(L.Ref("ScheduleCancel"), Icon.Dismiss, async (_, _) => await CancelScheduleAsync());
        _cancelSchedule.Padding = new Thickness(2);
        _cancelSchedule.MinWidth = _cancelSchedule.MinHeight = 24;
        _scheduleSummary = new Border { Name = "ScheduleSummary", Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Center,
            Style = (Style)Application.Current.Resources["ChatBadgeStyle"], Child = new StackPanel { Orientation = Orientation.Horizontal,
                Spacing = 4, Children = { MetaIcon(Icon.Timer), _scheduleText, _cancelSchedule } } };
        _composerUsage.Children.Add(_scheduleSummary);
    }

    private static bool Future(ConversationSchedule draft) => draft.Occurrence(null, DateTimeOffset.MinValue) > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private void RefreshScheduleSummary()
    {
        var draft = DraftSchedule;
        var schedule = draft ?? ConversationSchedule.Parse(_conversation.Schedule);
        _scheduleSummary.Visibility = schedule is null ? Visibility.Collapsed : Visibility.Visible;
        if (schedule is null) return;
        _cancelSchedule.IsEnabled = _turn is null && !_changingHistory;
        if (draft is not null && !Future(draft))
        {
            _scheduleText.Text = L.Text("ScheduleInvalid");
            _send.IsEnabled = false;
            return;
        }
        var at = schedule.Occurrence(_conversation.ScheduleLast, DateTimeOffset.UtcNow);
        ToolTipService.SetToolTip(_scheduleText, schedule.Zone.Id);
        _scheduleText.Text = at is null ? L.Text("ScheduleInvalid") : $"{L.Text("Schedule" + schedule.Frequency)} · " +
            $"{TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(at.Value), schedule.Zone):g}";
    }

    private async Task CancelScheduleAsync()
    {
        if (_changingHistory || _turn is not null || _conversationLibrary is not { } library) return;
        if (DraftSchedule is not null) { _scheduleDraft = null; RefreshChatControls(); return; }
        _changingHistory = true;
        try { await library.UpdateScheduleAsync(_conversation, null, _lifetime.Token); }
        catch (Exception error) { if (!_closed) SetStatus(Problem(error)); }
        finally { _changingHistory = false; if (!_closed) { RefreshChatControls(); RefreshHistory(); } }
    }

    private async Task ScheduleDraftAsync(ConversationSchedule draft, ConversationLibrary library, AgentChatRoute route,
        Func<CancellationToken, Task<List<UIMessagePart>>> prepare)
    {
        if (!Future(draft)) { RefreshChatControls(); return; }
        var original = _conversation;
        var models = ModelChoices().Select(item => item.Id).ToArray();
        var agents = _agentMode ? AgentChoices().Select(item => item.Id).ToArray() : [];
        var agent = agents.FirstOrDefault();
        var model = models.FirstOrDefault() ?? agent;
        if (model is null) return;
        _changingHistory = true;
        _prompt.IsReadOnly = true;
        _send.IsEnabled = false;
        try
        {
            var parts = await prepare(_lifetime.Token);
            if (_closed || original != _conversation || library != _conversationLibrary) return;
            if (!Future(draft)) { SetStatus(L.Text("ScheduleInvalid")); return; }
            var chat = new Conversation { Id = original.Id, Updated = DateTimeOffset.UtcNow, Schedule = draft.ToString(),
                ScheduleRoute = new(route.Target == ChatTarget.Direct ? "direct" : route.Target == ChatTarget.Agents ? "agents" : "gateway",
                    route.Protocol.Path(), agent) };
            chat.SetChatSelection(route, agent, model, models, agents);
            chat.Messages.Add(PortableConversations.Message(Role.user, parts, timestamp: chat.Updated));
            await library.SaveAsync(chat, _lifetime.Token);
            if (_closed || library != _conversationLibrary) return;
            if (original == _conversation) ResetConversation();
            RefreshHistory();
        }
        catch (Exception error) { if (!_closed) SetStatus(Problem(error)); }
        finally { _changingHistory = false; if (!_closed) { _prompt.IsReadOnly = false; RefreshChatControls(); } }
    }

    private sealed record ScheduledTurn(Conversation Chat, long At, AgentChatRoute Route, CatalogItem[] Models,
        CatalogItem[] Agents, UIMessage Opening);

    // The dispatcher owns both these checks and ConversationRuns. Use loaded
    // history only; waking the app does not download the library on every tick.
    private void CheckSchedules()
    {
        _scheduleTimer?.Stop();
        if (_closed || _conversationLibrary is null || _storedHistory is null) return;
        var now = DateTimeOffset.UtcNow;
        var delay = 60000L;
        var any = false;
        foreach (var entry in _storedHistory)
        {
            var chat = entry.Id == _conversation.Id ? _conversation : entry;
            if (ConversationSchedule.Parse(chat.Schedule) is not { } rule || rule.Occurrence(chat.ScheduleLast, now) is not { } at) continue;
            any = true;
            var remaining = at - now.ToUnixTimeMilliseconds();
            if (remaining > 0) { delay = Math.Min(delay, remaining); continue; }
            if (_connecting || _changingHistory || _runs.Find(chat.Id) is not null || _realtimeChat?.Conversation.Id == chat.Id
                || _scheduleRetry.GetValueOrDefault(chat.Id) > now
                || chat.Messages.FirstOrDefault(m => m.Role == Role.user) is not { } opening) continue;
            var target = chat.ScheduleRoute;
            if (target is null || AgentChatRoute.ParseTransport(target.Endpoint) is not { } protocol ||
                target.Mode is not ("gateway" or "direct" or "agents")) continue;
            var route = new AgentChatRoute(target.Mode switch { "direct" => ChatTarget.Direct, "agents" => ChatTarget.Agents, _ => ChatTarget.Gateway }, protocol);
            if (!CanChatOn(route.Target)) continue;
            var catalog = route.Target == ChatTarget.Direct ? _directModels : GatewayChatModels;
            var models = catalog.Where(m => !m.SupportsChat() && m.Id == chat.Model).Take(1).ToArray();
            var agents = ChatAgentOptions().Where(a => a.Id == target.Agent).ToArray();
            if (target.Agent is null ? models.Length == 0 || route.Target == ChatTarget.Agents : agents.Length == 0) continue;
            _ = SendAsync(scheduled: new(chat, at, route, models, agents, opening));
        }
        if (!any) return;
        if (_scheduleTimer is null)
        {
            _scheduleTimer = new DispatcherTimer();
            _scheduleTimer.Tick += (_, _) => CheckSchedules();
            Activated += (_, _) => CheckSchedules();
        }
        _scheduleTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(100, delay));
        _scheduleTimer.Start();
    }
}

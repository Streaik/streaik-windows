using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using Streaik.Vercel.Models;
using Windows.ApplicationModel.DataTransfer;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private sealed class ReplyView(ChatTarget target, string? model, string? provider)
    {
        public ChatTarget Target { get; } = target;
        public string? Model { get; set; } = model;
        public string? Provider { get; set; } = provider;
        public StackPanel Root { get; } = new() { Spacing = 6, Visibility = Visibility.Collapsed };
        public Grid Header { get; } = new() { HorizontalAlignment = HorizontalAlignment.Left };
        public TextBlock Timestamp { get; } = TimestampLabel();
        public StackPanel Body { get; } = new() { Spacing = 8 };
        public StackPanel Actions { get; } = new() { Orientation = Orientation.Horizontal, Spacing = 4, HorizontalAlignment = HorizontalAlignment.Left };
        public StackPanel Badges { get; } = new() { Orientation = Orientation.Horizontal, Spacing = 4, HorizontalAlignment = HorizontalAlignment.Left };
        public Dictionary<int, ActivityCard> Activities { get; } = [];
        public Dictionary<int, ReplyTextView> Text { get; } = [];
        public TextBlock Summary { get; } = Caption("");
        public UIMessage? Message;
        public bool Live = true;
        public bool FoldTrailing;
        public bool? ProviderLogo;
        public string? CopyText;
        public ReplyUsage? Usage;
        public Button Copy = null!;
        public Button Attachments = null!;
        public IReadOnlyList<LibraryDocument> Files = [];
        public ReplyView? PreviousRound { get; init; }
    }

    private sealed class ReplyTextView
    {
        public ContentControl Root { get; } = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, IsTabStop = false };
        private string? _lastText;
        private bool _lastFormatted;

        public void Update(string text, bool formatted)
        {
            if (text == _lastText && formatted == _lastFormatted) return;
            _lastText = text;
            _lastFormatted = formatted;
            if (!formatted && Root.Content is TextBlock existing) existing.Text = text;
            else Root.Content = (formatted ? ReplyMarkdown.Render(text) : null) ?? SelectableText(text);
        }
    }

    private ReplyView AppendReply(ChatTarget target, string? modelId, string? providerId, ReplyView? previousRound = null)
    {
        var view = new ReplyView(target, modelId, providerId) { PreviousRound = previousRound };
        UpdateReplyHeader(view);
        view.Copy = MessageCopyButton("reply", () => view.CopyText);
        view.Copy.Visibility = Visibility.Collapsed;
        view.Actions.Children.Add(view.Copy);
        view.Attachments = ReplyAttachmentButton(view);
        view.Actions.Children.Add(view.Attachments);
        view.Actions.Children.Add(view.Badges);
        view.Actions.Visibility = Visibility.Collapsed;
        view.Root.Children.Add(view.Header);
        view.Root.Children.Add(view.Body);
        view.Root.Children.Add(view.Actions);
        view.Root.SizeChanged += (_, args) =>
        {
            view.Actions.Orientation = args.NewSize.Width < 390 ? Orientation.Vertical : Orientation.Horizontal;
            view.Badges.Orientation = args.NewSize.Width < 320 ? Orientation.Vertical : Orientation.Horizontal;
        };
        _replyViews.Add(view);
        _turns.Children.Add(view.Root);
        return view;
    }

    private void UpdateReplyHeader(ReplyView view)
    {
        if (view.ProviderLogo == _preferences.ShowProviderLogo) return;
        view.ProviderLogo = _preferences.ShowProviderLogo;
        view.Header.Children.Clear();
        if (view.Header.ColumnDefinitions.Count == 0)
        {
            view.Header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            view.Header.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            view.Header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            view.Header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            Grid.SetColumn(view.Timestamp, 3);
            view.Timestamp.Margin = new(8, 0, 0, 0);
        }
        var label = BodyText(ReplyIdentity.DisplayModelId(view.Target, view.Model, view.Provider, false) ?? L.Text("Assistant"));
        label.Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"];
        label.VerticalAlignment = VerticalAlignment.Center;
        label.TextWrapping = TextWrapping.NoWrap;
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        if (view.Model is { Length: > 0 } modelId)
        {
            ToolTipService.SetToolTip(label, modelId);
            AutomationProperties.SetName(label, modelId);
            if (_preferences.ShowProviderLogo && view.Provider is { } providerId && ProviderDirectory.Find(providerId) is { } provider)
                view.Header.Children.Add(new ProviderLogo(provider, visible =>
                    label.Text = ReplyIdentity.DisplayModelId(view.Target, modelId, providerId, visible)!));
        }
        Grid.SetColumn(label, 1);
        view.Header.Children.Add(label);
        const string aiLabel = "Generated by AI";
        const string aiWarning = "AI-generated content may be incorrect";
        var badge = new Border
        {
            Name = "AiGeneratedBadge", Style = (Style)Application.Current.Resources["ChatBadgeStyle"],
            Margin = new(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = aiLabel, FontSize = 12 }
        };
        AutomationProperties.SetName(badge, aiLabel);
        AutomationProperties.SetHelpText(badge, aiWarning);
        ToolTipService.SetToolTip(badge, aiWarning);
        Grid.SetColumn(badge, 2);
        view.Header.Children.Add(badge);
        view.Header.Children.Add(view.Timestamp);
    }

    private void UpdateReply(ReplyView view, UIMessage message, bool live, bool foldTrailing)
    {
        if (view.Message?.Id != message.Id) SetMessageTime(view.Timestamp, ChatMessageTime.Read(message));
        view.Message = message;
        view.Live = live;
        view.FoldTrailing = foldTrailing;
        var groups = ChatTranscript.Group(message, _preferences.ShowDecisions, foldTrailing);
        var completeText = !live && !PortableConversations.WasInterrupted(message);
        var visuals = new List<UIElement>();
        foreach (var group in groups)
        {
            if (group is ReplyText text)
            {
                if (!view.Text.TryGetValue(text.Start, out var textView)) view.Text[text.Start] = textView = new();
                textView.Update(text.Text, completeText);
                visuals.Add(textView.Root);
            }
            else if (group is ReplyActivity activity)
            {
                if (!view.Activities.TryGetValue(activity.Start, out var card)) view.Activities[activity.Start] = card = new();
                // Folding may merge two cards. Keep the selected page if the earlier card was following live activity.
                if (card.SelectedPart is null)
                    card.SelectedPart = view.Activities.Values.Select(other => other.SelectedPart)
                        .FirstOrDefault(selected => selected is int part && activity.Pages.Any(page => page.Index == part));
                card.Update(activity.Pages, !live);
                visuals.Add(card.Root);
            }
        }

        if (!live && PartSummary(message) is { } summary)
        {
            view.Summary.Text = summary;
            visuals.Add(view.Summary);
        }
        var children = view.Body.Children;
        for (var i = children.Count - 1; i >= 0; i--)
            if (!visuals.Contains(children[i])) children.RemoveAt(i);
        for (var i = 0; i < visuals.Count; i++)
        {
            if (i < children.Count && children[i] == visuals[i]) continue;
            children.Remove(visuals[i]);
            children.Insert(i, visuals[i]);
        }

        if (!live) view.CopyText = PortableConversations.Text(message);
        view.Copy.Visibility = view.CopyText is { Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        view.Files = live || foldTrailing ? ConversationDocuments.OutputForReply(ReplyRounds(view)) : [];
        view.Attachments.Visibility = view.Files.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        var usage = ReplyUsage.From(message);
        if (usage != view.Usage)
        {
            view.Usage = usage;
            UpdateReplyBadges(view);
        }
        view.Actions.Visibility = view.Copy.Visibility == Visibility.Visible || view.Files.Count > 0 || view.Badges.Children.Count != 0
            ? Visibility.Visible : Visibility.Collapsed;
        view.Root.Visibility = visuals.Count != 0 || view.Actions.Visibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private Button MessageCopyButton(string subject, Func<string?> text)
    {
        var button = IconButton(L.Ref("Copy", subject), Icon.Copy, (sender, _) =>
        {
            if (text() is not { Length: > 0 } value) return;
            try
            {
                var data = new DataPackage();
                data.SetText(value);
                Clipboard.SetContent(data);
                ToolTipService.SetToolTip((Button)sender, L.Text("Copied0cdbd", subject));
                AutomationProperties.SetItemStatus((Button)sender, L.Text("Copied"));
            }
            catch (Exception error) when (error is System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
            { SetStatus(L.Text("WindowsCouldNotCopyThe", subject)); }
        });
        button.Width = 36;
        button.Height = 32;
        return button;
    }

    private void UpdateReplyBadges(ReplyView view)
    {
        view.Badges.Children.Clear();
        if (view.Usage is not { } usage) return;
        if (_preferences.ShowMessageTokens && (usage.Total ?? usage.Input ?? usage.Output) is { } tokens)
        {
            var label = usage.Total is not null ? "Total tokens" : usage.Input is not null ? "Input tokens" : "Output tokens";
            var details = new List<string>();
            if (usage.Total is not null && usage.Input is { } input) details.Add($"{input:N0} input");
            if (usage.Total is not null && usage.Output is { } output) details.Add($"{output:N0} output");
            if (details.Count != 0) label += $" ({string.Join(" · ", details)})";
            AddBadge(Icon.NumberSymbol, label, $"{tokens:N0}");
        }
        if (usage.Cost is { } cost) view.Badges.Children.Add(CostBadge(cost));
        if (!_preferences.ShowMetrics) return;
        if (usage.TimeToFirstToken is { } ttft) AddBadge(Icon.Timer, L.Text("TimeToFirstToken"), $"{ttft:0.##} s");
        if (usage.TokensPerSecond is { } tps) AddBadge(Icon.TopSpeed, L.Text("TokensPerSecond"), $"{tps:N0} tok/s");

        void AddBadge(Icon icon, string label, string text) => view.Badges.Children.Add(MetricBadge(icon, label, text));
    }

    private static Border CostBadge(double cost, bool tool = false) =>
        MetricBadge(Icon.Money, L.Text(tool ? "GatewayCost" : "EstimatedCostActualCostsMayVary"), $"{cost:0.00######}");

    private static Border MetricBadge(Icon icon, string label, string text, string? tooltip = null)
    {
        var graphic = FluentIconOf(icon);
        graphic.FontSize = 14;
        return MetricBadge(graphic, label, text, tooltip, out _);
    }

    private static Border MetricBadge(FrameworkElement graphic, string label, string text, string? tooltip, out TextBlock caption)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        graphic.VerticalAlignment = VerticalAlignment.Center;
        content.Children.Add(graphic);
        caption = Caption(text);
        AutomationProperties.SetName(caption, $"{label}: {text}");
        content.Children.Add(caption);
        var badge = new Border { Style = (Style)Application.Current.Resources["ChatBadgeStyle"], Child = content, VerticalAlignment = VerticalAlignment.Center };
        ToolTipService.SetToolTip(badge, tooltip ?? label);
        return badge;
    }

    private void RefreshChatPresentation()
    {
        var follow = IsFollowingTranscript();
        foreach (var view in _replyViews)
        {
            UpdateReplyHeader(view);
            view.Usage = null; // Rebuild the badges with the new visibility settings.
            if (view.Message is { } message) UpdateReply(view, message, view.Live, view.FoldTrailing);
        }
        RefreshComposerUsage();
        if (follow) FollowTranscript();
    }
}

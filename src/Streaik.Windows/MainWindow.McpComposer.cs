using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Streaik.Client;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private CancellationTokenSource? _mcpComposerRequest;

    private IEnumerable<ChatMcpServer> ComposerMcpServers()
    {
        if (_page != "chat" || _edition.Profile is null || ActiveChatRoute is not { Target: ChatTarget.Gateway or ChatTarget.Direct } route) return [];
        return SelectedChatMcp(_conversation.Id).Concat(ConnectedChatPluginMcp().Select(item => item.Entry))
            .Where(entry => entry.Discovery is not null && ChatMcpExecution(route, entry.Server, fromPlugin: entry.FromPlugin) == McpExecution.Client);
    }

    private IEnumerable<MenuFlyoutItemBase> McpComposerActions()
    {
        var servers = ComposerMcpServers().ToArray();
        yield return Action("Prompts", Icon.Compose, true);
        yield return Action("Resources", Icon.BookOpen, false);

        MenuFlyoutItem Action(string label, Icon icon, bool prompts)
        {
            var item = new MenuFlyoutItem { Icon = FluentIconOf(icon), IsEnabled = _mcpComposerRequest is null &&
                servers.Any(entry => McpComposerItems.For(entry, prompts).Any()) }.Localize(MenuFlyoutItem.TextProperty, label);
            item.Click += async (_, _) => await ShowMcpComposerPickerAsync(label, prompts);
            return item;
        }
    }

    private async Task ShowMcpComposerPickerAsync(string titleKey, bool prompts)
    {
        if (!CanShowSettings || !CanEditChatAttachments || _mcpComposerRequest is not null) return;
        var items = ComposerMcpServers().SelectMany(entry => McpComposerItems.For(entry, prompts)).ToArray();
        if (items.Length == 0) return;

        var conversation = _conversation;
        var route = ActiveChatRoute;
        var profile = _edition.Profile;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var dialogToken = lifetime.Token;
        CancellationTokenSource? suggestion = null;
        ContentDialog? dialog = null;
        McpComposerItems.Item? selected = null, accepted = null;
        var fields = new Dictionary<string, Func<string>>(StringComparer.Ordinal);
        Dictionary<string, string> arguments = new(StringComparer.Ordinal);
        var title = L.Text(titleKey);
        var search = new TextBox { PlaceholderText = L.Text("Search", title) };
        AutomationProperties.SetName(search, search.PlaceholderText);
        var results = new ListView { MaxHeight = 208, SelectionMode = ListViewSelectionMode.Single };
        AutomationProperties.SetName(results, title);
        var empty = BodyText(L.Ref("NoProvidersMatchYourSearch"));
        var inputs = new StackPanel { Spacing = 8 };
        var body = new StackPanel { Spacing = 8, Children = { search, results, empty, inputs } };

        bool SameChat() => !_closed && _page == "chat" && ReferenceEquals(conversation, _conversation) && route == ActiveChatRoute && profile == _edition.Profile;
        bool Connected(McpComposerItems.Item item) => SameChat() && ComposerMcpServers().Any(entry => ReferenceEquals(entry.Connection, item.Entry.Connection));
        bool CanApply(McpComposerItems.Item item) => Connected(item) && CanEditChatAttachments &&
            (!prompts || !_changingHistory && CanSubmitSpokenChat() && _realtimeChat is null && RealtimeChatChoice() is null &&
                ChatAttachments.CheckLimits(_chatAttachments, _preferences.ChatFileUploadsEnabled, _preferences.ChatMaxFileSizeMb) is null);

        void RefreshResults()
        {
            var query = search.Text.Trim();
            results.Items.Clear();
            foreach (var item in items.Where(item => Connected(item) && (query.Length == 0 || item.Label.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                         item.Entry.Server.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase))))
                results.Items.Add(new ListViewItem { Tag = item, Content = $"{item.Label} · {item.Entry.Server.Title}" });
            empty.Visibility = results.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        bool Valid() => selected is { } item && CanApply(item) && item.Arguments.All(arg =>
            fields.TryGetValue(arg.Name, out var read) && read() is { } text && text.Length <= McpChatConnection.ArgumentLimit &&
            (!arg.Required || !string.IsNullOrWhiteSpace(text)));
        void RefreshAction() { if (dialog is not null) dialog.IsPrimaryButtonEnabled = Valid(); }
        void ClearSuggestions()
        {
            suggestion?.Cancel();
            foreach (var field in inputs.Children.OfType<AutoSuggestBox>())
            {
                field.IsSuggestionListOpen = false;
                field.ItemsSource = null;
            }
        }

        search.TextChanged += (_, _) => RefreshResults();
        results.SelectionChanged += (_, _) =>
        {
            ClearSuggestions();
            selected = (results.SelectedItem as ListViewItem)?.Tag as McpComposerItems.Item;
            inputs.Children.Clear();
            fields.Clear();
            if (selected is { } item)
                foreach (var arg in item.Arguments)
                {
                    var label = arg.Required ? arg.Name + " *" : arg.Name;
                    if (item.Entry.Discovery?.HasCompletions == true)
                    {
                        var input = new AutoSuggestBox { Header = label, MaxSuggestionListHeight = 200, UpdateTextOnSelect = true };
                        fields[arg.Name] = () => input.Text;
                        AutomationProperties.SetName(input, label);
                        input.GotFocus += async (_, _) => await SuggestAsync(input, item, arg.Name);
                        input.TextChanged += async (_, args) =>
                        {
                            RefreshAction();
                            if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput) await SuggestAsync(input, item, arg.Name);
                        };
                        inputs.Children.Add(input);
                    }
                    else
                    {
                        var input = new TextBox { Header = label, MaxLength = McpChatConnection.ArgumentLimit };
                        fields[arg.Name] = () => input.Text;
                        AutomationProperties.SetName(input, label);
                        input.TextChanged += (_, _) => RefreshAction();
                        inputs.Children.Add(input);
                    }
                }
            RefreshAction();
        };

        async Task SuggestAsync(AutoSuggestBox input, McpComposerItems.Item item, string name)
        {
            ClearSuggestions();
            if (dialogToken.IsCancellationRequested || !ReferenceEquals(item, selected) || !Connected(item) || input.Text.Length > McpChatConnection.ArgumentLimit) return;
            using var request = suggestion = CancellationTokenSource.CreateLinkedTokenSource(dialogToken);
            try
            {
                var context = ReadArguments(name);
                var value = input.Text;
                await Task.Delay(200, request.Token);
                var values = await item.Entry.Connection.CompleteAsync(item.Prompt, item.Reference, name, value, context, request.Token);
                if (!request.IsCancellationRequested && ReferenceEquals(item, selected) && Connected(item) && input.Text == value &&
                    Shell.XamlRoot is { } root && IsInputFocused(FocusManager.GetFocusedElement(root) as DependencyObject, input))
                {
                    input.ItemsSource = values;
                    input.IsSuggestionListOpen = values.Length != 0;
                }
            }
            catch (Exception error) when (error is ClientFailure or OperationCanceledException) { }
            finally { if (ReferenceEquals(suggestion, request)) suggestion = null; }
        }

        Dictionary<string, string> ReadArguments(string? except = null) => fields.Where(field => field.Key != except)
            .Select(field => (field.Key, Value: field.Value())).Where(field => field.Value.Length is > 0 and <= McpChatConnection.ArgumentLimit)
            .ToDictionary(field => field.Key, field => field.Value, StringComparer.Ordinal);

        RefreshResults();
        ChatMcpSelectionChanged += RefreshResults;
        try
        {
            await ShowSettingsDialogAsync(title, SettingsScroll(body), 440, 350, modal =>
            {
                dialog = modal.Localize(ContentDialog.PrimaryButtonTextProperty, prompts ? "SendMessage" : "Add");
                modal.PrimaryButtonClick += (_, args) =>
                {
                    if (!Valid()) { args.Cancel = true; return; }
                    accepted = selected;
                    arguments = ReadArguments();
                };
                RefreshAction();
            });
        }
        finally
        {
            ChatMcpSelectionChanged -= RefreshResults;
            lifetime.Cancel();
        }

        if (accepted is not { } choice || !CanApply(choice)) return;
        using var operation = _mcpComposerRequest = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var token = operation.Token;
        void CancelDisconnected() { if (!Connected(choice)) operation.Cancel(); }
        ChatMcpSelectionChanged += CancelDisconnected;
        try
        {
            var settings = ChatMcpOptions;
            var config = settings.Servers.GetValueOrDefault(choice.Entry.SettingsKey) ?? new McpServerOptions();
            Func<ProviderInputForm, CancellationToken, Task<ProviderInputAnswer>>? elicit = config.FormElicitation(settings.FormElicitation)
                ? (form, ct) => Connected(choice) ? ShowProviderInputAsync(form, ct) : Task.FromResult(new ProviderInputAnswer("cancel")) : null;
            if (prompts)
            {
                var text = await choice.Entry.Connection.GetPromptAsync(choice.Reference, arguments, token, elicit);
                if (string.IsNullOrWhiteSpace(text)) throw new ClientFailure("This prompt has no supported text.");
                if (!token.IsCancellationRequested && CanApply(choice)) await SendAsync(resolvedPrompt: text);
            }
            else
            {
                var uri = choice.Uri(arguments);
                var result = await choice.Entry.Connection.ReadAsync(uri, null, null, token, elicit);
                if (token.IsCancellationRequested || !CanApply(choice)) return;
                var attachment = McpComposerItems.Attachment(choice, uri, result);
                var next = _chatAttachments.Where(item => item is not ChatMcpResourceAttachment resource ||
                    !ReferenceEquals(resource.Connection, attachment.Connection) || resource.Uri != attachment.Uri).Append(attachment).ToArray();
                ChatAttachments.ValidateDraft(next, _preferences.ChatFileUploadsEnabled, _preferences.ChatMaxFileSizeMb);
                _chatAttachments.Clear();
                _chatAttachments.AddRange(next);
                SetStatus("");
                UpdateChatAttachmentBadges();
            }
        }
        catch (OperationCanceledException) { }
        catch (ChatAttachmentLimitFailure error) { if (SameChat()) SetStatus(AttachmentLimitText(error)); }
        catch (ClientFailure error) { if (SameChat()) SetStatus(error.Message); }
        finally
        {
            ChatMcpSelectionChanged -= CancelDisconnected;
            _mcpComposerRequest = null;
        }
    }

    private static bool IsInputFocused(DependencyObject? element, DependencyObject input)
    {
        for (; element is not null; element = VisualTreeHelper.GetParent(element))
            if (ReferenceEquals(element, input)) return true;
        return false;
    }
}

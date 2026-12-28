#if STREAIK_BYOK
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private FrameworkElement BuildKeySettings(List<Action> refreshActions)
    {
        const string chooseProvider = "Choose a provider";
        var panel = new StackPanel { Spacing = 10 };
        var add = IconButton(L.Ref("AddAPIKey"), Icon.Add);
        var rows = new StackPanel { Visibility = Visibility.Collapsed };
        var editor = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed };
        var picker = new Button { HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 0 };
        var secret = new PasswordBox { PasswordRevealMode = PasswordRevealMode.Hidden, MaxLength = 8192, MinWidth = 0 };
        var settings = new StackPanel { Spacing = 8 };
        var fields = new Dictionary<string, TextBox>(StringComparer.Ordinal);
        var save = new Button {  Style = (Style)Application.Current.Resources["AccentButtonStyle"] }.Localize(ContentControl.ContentProperty, "Save");
        var cancel = new Button().Localize(ContentControl.ContentProperty, "Cancel");
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(save);
        buttons.Children.Add(cancel);
        editor.Children.Add(picker);
        editor.Children.Add(secret);
        editor.Children.Add(settings);
        editor.Children.Add(buttons);
        editor.SizeChanged += (_, args) => buttons.Orientation = args.NewSize.Width < 160 ? Orientation.Vertical : Orientation.Horizontal;
        var status = BodyText("");
        status.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        panel.Children.Add(KeySettingsRow(SettingsHeading(L.Text("ApiKeys")), add));
        panel.Children.Add(rows);
        panel.Children.Add(editor);
        panel.Children.Add(status);

        ProviderProfile[] available = [];
        var rowActions = new Dictionary<string, (Button Edit, Button Delete)>(StringComparer.OrdinalIgnoreCase);
        string? selectedId = null;
        Button? opener = null;
        var updating = false;

        var search = new TextBox().Localize(TextBox.PlaceholderTextProperty, "SearchProviders");
        search.Localize(AutomationProperties.NameProperty, "SearchProviders");
        var choices = new ListView
        {
            DisplayMemberPath = nameof(ProviderProfile.Name), SelectionMode = ListViewSelectionMode.None,
            IsItemClickEnabled = true, MaxHeight = 240
        };
        choices.Localize(AutomationProperties.NameProperty, "Providers");
        var noMatches = BodyText(L.Ref("NoProvidersMatchYourSearch"));
        var pickerPanel = new StackPanel { Spacing = 6 };
        pickerPanel.Children.Add(search);
        pickerPanel.Children.Add(choices);
        pickerPanel.Children.Add(noMatches);
        var flyout = new Flyout { Content = pickerPanel };
        picker.Flyout = flyout;
        flyout.Opening += (_, _) => pickerPanel.Width = Math.Clamp(picker.ActualWidth, 120, 300);
        flyout.Opened += (_, _) => { search.Text = ""; FilterProviders(); search.Focus(FocusState.Programmatic); };
        search.TextChanged += (_, _) => FilterProviders();
        choices.ItemClick += (_, args) =>
        {
            if (!CanChangeConnection || updating || args.ClickedItem is not ProviderProfile provider) return;
            selectedId = provider.Id;
            secret.Password = "";
            SetStatusText(status, null);
            UpdateEditor();
            flyout.Hide();
            DispatcherQueue.TryEnqueue(() => { if (secret.IsLoaded && secret.IsEnabled) secret.Focus(FocusState.Programmatic); });
        };

        add.Click += (_, _) => OpenEditor(add, null);
        cancel.Click += (_, _) =>
        {
            var target = opener?.IsLoaded == true ? opener : add;
            CloseEditor();
            SetStatusText(status, null);
            target.Focus(FocusState.Programmatic);
        };
        secret.PasswordChanged += (_, _) => UpdateActions();
        save.Click += async (_, _) =>
        {
            if (selectedId is { } id && !string.IsNullOrWhiteSpace(secret.Password))
                await UpdateKeyAsync(id, secret.Password.Trim(), _edition.OffersGateway || _edition.OffersAgents
                    ? fields.ToDictionary(pair => pair.Key, pair => pair.Value.Text.Trim()) : null);
        };
        panel.Unloaded += (_, _) => CloseEditor();
        refreshActions.Add(UpdateActions);
        RefreshProviders();
        return panel;

        static string ProviderName(string id) => ProviderDirectory.Find(id)?.Name ?? id;

        void RefreshProviders()
        {
            rows.Children.Clear();
            rowActions.Clear();
            available = [];
            try
            {
                var saved = _edition.KeyProviders.ToHashSet(StringComparer.OrdinalIgnoreCase);
                available = ProviderDirectory.All.Where(p => !saved.Contains(p.Id) && ProviderKeys.IsValidProviderId(p.Id)).ToArray();
                foreach (var (id, name) in saved.Select(id => (Id: id, Name: ProviderName(id)))
                    .OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(p => p.Id, StringComparer.Ordinal))
                {
                    var edit = IconButton(L.Ref("EditKey", name), Icon.Edit);
                    edit.Click += (_, _) => OpenEditor(edit, id);
                    var delete = IconButton(L.Ref("DeleteKey", name), Icon.Delete, async (_, _) => await UpdateKeyAsync(id, null));
                    rowActions.Add(id, (edit, delete));
                    var actions = new StackPanel { Orientation = Orientation.Horizontal };
                    actions.Children.Add(edit);
                    actions.Children.Add(delete);
                    rows.Children.Add(KeySettingsRow(BodyText(name), actions));
                }
            }
            catch (Exception error) { SetStatusText(status, Problem(error)); }
            rows.Visibility = rowActions.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            add.Visibility = available.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateActions();
        }

        void OpenEditor(Button button, string? id)
        {
            if (!CanChangeConnection || updating) return;
            opener = button;
            selectedId = id;
            secret.Password = "";
            SetStatusText(status, null);
            editor.Visibility = Visibility.Visible;
            UpdateEditor();
            (id is null ? (Control)picker : secret).Focus(FocusState.Programmatic);
        }

        void CloseEditor()
        {
            editor.Visibility = Visibility.Collapsed;
            opener = null;
            selectedId = null;
            secret.Password = "";
            fields.Clear();
            settings.Children.Clear();
            UpdateActions();
        }

        void UpdateEditor()
        {
            var adding = opener == add;
            var provider = selectedId is { } id ? ProviderName(id) : null;
            picker.Visibility = adding ? Visibility.Visible : Visibility.Collapsed;
            picker.Content = BodyText(provider ?? chooseProvider);
            AutomationProperties.SetName(picker, provider is null ? chooseProvider : L.Text("ProviderName", provider));
            var keyLabel = adding ? "API key" : $"{provider} API key";
            secret.Header = keyLabel;
            AutomationProperties.SetName(secret, keyLabel);
            save.Visibility = secret.Visibility = selectedId is null ? Visibility.Collapsed : Visibility.Visible;
            fields.Clear();
            settings.Children.Clear();
            if ((_edition.OffersGateway || _edition.OffersAgents) && selectedId is { } selected
                && ProviderDirectory.Find(selected)?.Headers is { } required)
            {
                var existing = _edition.KeySettings(selected);
                foreach (var (name, hint) in required)
                {
                    var label = System.Text.RegularExpressions.Regex.Replace(name, "([a-z0-9])([A-Z])", "$1 $2").Replace(" Id", " ID", StringComparison.Ordinal);
                    var input = new TextBox { Header = label, PlaceholderText = hint, MaxLength = 256, Text = existing?.GetValueOrDefault(name) ?? "" };
                    AutomationProperties.SetName(input, label);
                    input.TextChanged += (_, _) => UpdateActions();
                    fields.Add(name, input);
                    settings.Children.Add(input);
                }
            }
            UpdateActions();
        }

        void UpdateActions()
        {
            var enabled = !_closed && CanChangeConnection && !updating;
            add.IsEnabled = picker.IsEnabled = secret.IsEnabled = cancel.IsEnabled = enabled;
            foreach (var input in fields.Values) input.IsEnabled = enabled;
            save.IsEnabled = enabled && selectedId is not null && !string.IsNullOrWhiteSpace(secret.Password)
                && fields.Values.All(input => ProviderKeys.ValidSetting(input.Text.Trim()));
            foreach (var (id, (edit, delete)) in rowActions)
            {
                edit.IsEnabled = enabled;
                delete.IsEnabled = enabled && !StringComparer.OrdinalIgnoreCase.Equals(id, selectedId);
            }
        }

        void FilterProviders()
        {
            var term = search.Text.Trim();
            var matches = term.Length == 0 ? available : available.Where(p => p.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
                || p.Id.Contains(term, StringComparison.OrdinalIgnoreCase)).ToArray();
            choices.ItemsSource = matches;
            noMatches.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        async Task UpdateKeyAsync(string id, string? password, Dictionary<string, string>? providerSettings = null)
        {
            if (!CanChangeConnection || updating || (password is null && StringComparer.OrdinalIgnoreCase.Equals(id, selectedId))) return;
            updating = true;
            UpdateActions();
            SetStatusText(status, null);
            try
            {
                _edition.SetKey(id, password, providerSettings);
                if (password is not null) CloseEditor();
                RefreshProviders();
                await ConnectAsync();
            }
            catch (Exception error) { SetStatusText(status, Problem(error)); }
            finally
            {
                updating = false;
                UpdateActions();
            }
        }
    }

    private static Grid KeySettingsRow(TextBlock label, FrameworkElement actions)
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        label.VerticalAlignment = VerticalAlignment.Center;
        actions.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(actions, 1);
        row.Children.Add(label);
        row.Children.Add(actions);
        return row;
    }
}
#endif

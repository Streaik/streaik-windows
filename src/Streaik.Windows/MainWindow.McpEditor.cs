using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private FrameworkElement BuildMcpEditor(McpServer? server, string title, bool showTitle, Func<bool> active,
        Func<McpServer, bool> save, Action close, CancellationToken token)
    {
        var panel = new StackPanel { Spacing = 10 };
        if (showTitle) panel.Children.Add(SettingsHeading(title));
        var name = new TextBox {  Text = server?.Title ?? "", MaxLength = 160 }.Localize(TextBox.HeaderProperty, "Name");
        var url = new TextBox {  Text = server?.Remote.Endpoint ?? "", MaxLength = 2048,
            IsReadOnly = server is not null, IsSpellCheckEnabled = false }.Localize(TextBox.HeaderProperty, "ServerURL");
        var fields = new StackPanel { Spacing = 8 };
        var rows = new StackPanel { Spacing = 6 };
        var account = new CheckBox {  IsChecked = server?.UseAppAccount ?? true }.Localize(ContentControl.ContentProperty, "UseMicrosoftSignIn");
        var status = BodyText("");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        panel.Children.Add(name);
        panel.Children.Add(url);
        panel.Children.Add(account);
        panel.Children.Add(fields);
        fields.Children.Add(rows);
        var add = IconButton(L.Ref("AddHeader"), Icon.Add);
        fields.Children.Add(add);

        var submissions = new Grid { RowSpacing = 6 };
        submissions.RowDefinitions.Add(new() { Height = GridLength.Auto });
        submissions.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        var test = new Button().Localize(ContentControl.ContentProperty, "TestConnection");
        var cancel = new Button().Localize(ContentControl.ContentProperty, "Cancel");
        var commit = new Button { Content = server is null ? L.Text("Add") : title.StartsWith("Install", StringComparison.Ordinal) ? L.Text("Install") : L.Text("Save"),
            Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        actions.Children.Add(test); actions.Children.Add(cancel); actions.Children.Add(commit);
        Place(submissions, status, 0); Place(submissions, actions, 1);

        var body = new Grid { RowSpacing = 6 };
        body.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var scroll = SettingsScroll(panel);
        Place(body, scroll, 0); Place(body, submissions, 1);
        var inputs = new List<(McpField Field, Func<string> Read)>();
        var custom = new List<(TextBox Name, PasswordBox Value)>();
        var declarations = server?.Remote.Headers ?? [];
        bool RequiresEntra() => server?.Remote.RequiresEntra == true;
        bool Eligible() => McpCatalog.Endpoint(url.Text) is { } endpoint && McpEdition.IsManagedMcp(endpoint) && McpCatalog.AcceptsManagedBearer(declarations);
        bool UseAccount() => Eligible() && (RequiresEntra() || account.IsChecked == true);
        bool testing = false;
        add.Click += (_, _) => AddRow("", "");

        foreach (var field in McpCatalog.Fields(declarations, server?.Values ?? []).Reverse())
        {
            var label = field.Input.Required ? field.Label + " *" : field.Label;
            FrameworkElement control;
            Func<string> read;
            if (field.Input.Secret)
            {
                var password = Password(label, field.Value);
                control = password; read = () => password.Password;
            }
            else if (field.Input.Choices is { } values && !field.Fixed)
            {
                var choice = new ComboBox { Header = label, ItemsSource = new[] { "" }.Concat(values).ToArray(),
                    SelectedItem = field.Value, HorizontalAlignment = HorizontalAlignment.Stretch };
                control = choice; read = () => choice.SelectedItem as string ?? "";
            }
            else
            {
                var text = new TextBox { Header = label, Text = field.Value, IsReadOnly = field.Fixed, MaxLength = 8192, IsSpellCheckEnabled = false };
                control = text; read = () => text.Text;
            }
            AutomationProperties.SetName(control, label);
            inputs.Add((field, read));
            fields.Children.Insert(0, control);
        }
        foreach (var header in server?.ExtraHeaders ?? []) AddRow(header.Name, header.Value);

        url.TextChanged += (_, _) => Refresh();
        account.Checked += (_, _) => Refresh();
        account.Unchecked += (_, _) => Refresh();
        cancel.Click += (_, _) => close();
        commit.Click += (_, _) =>
        {
            if (token.IsCancellationRequested || !active() || testing) return;
            try { if (save(Draft())) close(); }
            catch (ClientFailure error) { Report(error.Message); }
        };
        test.Click += async (_, _) =>
        {
            if (token.IsCancellationRequested || !active() || testing) return;
            testing = true;
            Refresh();
            try
            {
                var candidate = Draft();
                Report(L.Text("Connecting"));
                await CheckMcpAsync(candidate, token);
                if (!token.IsCancellationRequested) Report("Connection verified.");
            }
            catch (ClientFailure error) { if (!token.IsCancellationRequested) Report(error.Message); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally { testing = false; if (!token.IsCancellationRequested) Refresh(); }
        };
        Refresh();
        return body;

        McpServer Draft()
        {
            var endpoint = McpCatalog.Endpoint(url.Text) ?? throw new ClientFailure("Enter an HTTPS URL or a localhost HTTP URL without credentials, a query, or a fragment.");
            var useAccount = UseAccount();
            if (RequiresEntra() && !useAccount) throw new ClientFailure("Microsoft authentication is not configured for this MCP URL.");
            Dictionary<string, string> values = [];
            McpHeaderRow[] extras = [];
            if (!useAccount)
            {
                foreach (var (field, read) in inputs)
                    if (!field.Fixed && read() is var value && value != (field.Input.Default ?? "")) values[field.Key] = value;
                extras = custom.Select(row => new McpHeaderRow(row.Name.Text.Trim(), row.Value.Password))
                    .Where(row => row.Name.Length != 0 || row.Value.Length != 0).ToArray();
            }
            var remote = new McpRemote(endpoint.AbsoluteUri, declarations, RequiresEntra());
            var candidate = new McpServer(server?.Id ?? Guid.NewGuid(), name.Text.Trim() is { Length: > 0 } label ? label : endpoint.Host[..Math.Min(160, endpoint.Host.Length)],
                remote, server?.Listing, values, extras, useAccount || !Eligible() && account.IsChecked == true && values.Count == 0 && extras.Length == 0);
            if (!useAccount) McpCatalog.ResolveHeaders(candidate);
            return candidate;
        }

        void AddRow(string header, string value)
        {
            if (custom.Count >= McpCatalog.HeaderLimit) return;
            var key = new TextBox {  Text = header, MaxLength = 128, IsSpellCheckEnabled = false, MinWidth = 0 }.Localize(TextBox.HeaderProperty, "HeaderName");
            var secret = Password("Header value", value);
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new() { Width = new(1.5, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            var remove = IconButton(L.Ref("RemoveHeader"), Icon.Delete, (_, _) => { custom.Remove((key, secret)); rows.Children.Remove(row); Refresh(); });
            remove.VerticalAlignment = VerticalAlignment.Bottom;
            Grid.SetColumn(secret, 1); Grid.SetColumn(remove, 2);
            row.Children.Add(key); row.Children.Add(secret); row.Children.Add(remove);
            custom.Add((key, secret)); rows.Children.Add(row);
            Refresh();
        }

        void Refresh()
        {
            var eligible = Eligible();
            account.Visibility = eligible || RequiresEntra() ? Visibility.Visible : Visibility.Collapsed;
            account.IsEnabled = eligible && !RequiresEntra() && !testing;
            fields.Visibility = UseAccount() || RequiresEntra() ? Visibility.Collapsed : Visibility.Visible;
            name.IsEnabled = url.IsEnabled = !testing;
            foreach (var child in fields.Children) if (child is Control control) control.IsEnabled = !testing;
            foreach (var row in rows.Children.OfType<Grid>()) foreach (var child in row.Children.OfType<Control>()) child.IsEnabled = !testing;
            add.IsEnabled = !testing && custom.Count < McpCatalog.HeaderLimit;
            test.IsEnabled = commit.IsEnabled = !testing;
        }

        void Report(string message) { status.Text = message; status.Visibility = Visibility.Visible; }
        static PasswordBox Password(string header, string value) => new()
        {
            Header = header, Password = value, MaxLength = 8192, PasswordRevealMode = PasswordRevealMode.Hidden, MinWidth = 0
        };
    }
}

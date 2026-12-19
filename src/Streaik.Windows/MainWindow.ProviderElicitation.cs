using System.Globalization;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private readonly SemaphoreSlim _realtimeElicitation = new(1);

    private Func<ProviderInputForm, CancellationToken, Task<ProviderInputAnswer>> RealtimeElicitation(RealtimeRun run)
    {
        var session = run.Lifetime.Token;
        var dispatcher = DispatcherQueue;
        return async (form, token) =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(session, token);
            var ct = linked.Token;
            ct.ThrowIfCancellationRequested();
            var answer = new TaskCompletionSource<ProviderInputAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!dispatcher.TryEnqueue(async () =>
            {
                try
                {
                    // Realtime providers can have concurrent tools; WinUI can show only one dialog at a time.
                    await _realtimeElicitation.WaitAsync(ct);
                    try
                    {
                        if (!CurrentRealtime(run) || run.Stopping) { answer.TrySetResult(new("cancel")); return; }
                        answer.TrySetResult(await ShowProviderInputAsync(form, ct));
                    }
                    finally { _realtimeElicitation.Release(); }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { answer.TrySetCanceled(ct); }
                catch (Exception error) { answer.TrySetException(error); }
            })) throw new ClientFailure("The provider input dialog is unavailable.");
            return await answer.Task.WaitAsync(ct).ConfigureAwait(false);
        };
    }

    private async Task<ProviderInputAnswer> ShowProviderInputAsync(ProviderInputForm form, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!CanShowSettings || Shell.XamlRoot is not { } root)
            throw new ClientFailure("The provider input dialog is unavailable.");

        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(BodyText(form.Message));
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var dialog = new ContentDialog
        {
            XamlRoot = root, RequestedTheme = Shell.RequestedTheme, Title = L.Text("Elicitation"),
            PrimaryButtonText = L.Text("Accept"), SecondaryButtonText = L.Text("Decline"),
            DefaultButton = ContentDialogButton.Close,
            Content = new ScrollViewer { Content = content, MaxHeight = 440, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
        }.Localize(ContentDialog.CloseButtonTextProperty, "Cancel");

        foreach (var field in form.Fields)
        {
            var label = field.Required ? $"{field.Label} *" : field.Label;
            if (field.Description is { Length: > 0 } description) content.Children.Add(BodyText(description));
            var initial = field.Default;
            void Change(JsonElement value)
            {
                if (value.ValueKind == JsonValueKind.Undefined) values.Remove(field.Name);
                else values[field.Name] = value;
                dialog.IsPrimaryButtonEnabled = form.Valid(values);
            }
            if (initial.ValueKind != JsonValueKind.Undefined) values[field.Name] = initial;
            if (field.Type == "array" && field.Choices is { } choices)
            {
                content.Children.Add(BodyText(label));
                var selected = initial.ValueKind != JsonValueKind.Array ? new HashSet<string>(StringComparer.Ordinal)
                    : initial.EnumerateArray().Select(item => item.GetString()!).ToHashSet(StringComparer.Ordinal);
                foreach (var option in choices)
                {
                    var item = new CheckBox { Content = option.Label, IsChecked = selected.Contains(option.Value) };
                    void Update(object sender, RoutedEventArgs args)
                    {
                        if (item.IsChecked == true) selected.Add(option.Value);
                        else selected.Remove(option.Value);
                        Change(selected.Count == 0 && !field.Required ? default : JsonSerializer.SerializeToElement(selected));
                    }
                    item.Checked += Update;
                    item.Unchecked += Update;
                    content.Children.Add(item);
                }
                if (field.Required && initial.ValueKind == JsonValueKind.Undefined) Change(JsonSerializer.SerializeToElement(Array.Empty<string>()));
            }
            else if (field.Choices is not null || field.Type == "boolean")
            {
                var options = field.Choices ?? new ProviderInputChoice[] { new("true", L.Text("Yes")), new("false", L.Text("No")) };
                var input = new ComboBox { Header = label, HorizontalAlignment = HorizontalAlignment.Stretch };
                var defaultValue = initial.ValueKind == JsonValueKind.String ? initial.GetString() : initial.ValueKind == JsonValueKind.Undefined ? null : initial.GetRawText();
                if (!field.Required) input.Items.Add(new ComboBoxItem { Content = "—" });
                foreach (var option in options)
                {
                    var item = new ComboBoxItem { Content = option.Label, Tag = option.Value };
                    input.Items.Add(item);
                    if (option.Value == defaultValue) input.SelectedItem = item;
                }
                input.SelectionChanged += (_, _) => Change(input.SelectedItem is ComboBoxItem { Tag: string choice }
                    ? field.Type == "boolean" ? JsonSerializer.SerializeToElement(choice == "true") : JsonSerializer.SerializeToElement(choice)
                    : default);
                content.Children.Add(input);
            }
            else
            {
                var input = new TextBox { Header = label, Text = initial.ValueKind switch
                {
                    JsonValueKind.String => initial.GetString()!, JsonValueKind.Number => initial.GetRawText(), _ => ""
                } };
                void Update()
                {
                    var text = input.Text;
                    Change(text.Length == 0 && !field.Required ? default : field.Type == "string" ? JsonSerializer.SerializeToElement(text)
                        : double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number)
                            ? JsonSerializer.SerializeToElement(number) : JsonSerializer.SerializeToElement<object?>(null));
                }
                input.TextChanged += (_, _) => Update();
                if (field.Required && field.Type == "string") Update();
                AutomationProperties.SetName(input, label);
                content.Children.Add(input);
            }
        }

        dialog.IsPrimaryButtonEnabled = form.Valid(values);
        _settingsDialog = dialog;
        using var stop = token.Register(() => DispatcherQueue.TryEnqueue(() =>
        {
            if (ReferenceEquals(_settingsDialog, dialog)) dialog.Hide();
        }));
        try
        {
            var choice = await dialog.ShowAsync();
            token.ThrowIfCancellationRequested();
            return choice switch
            {
                ContentDialogResult.Primary when !_closed && form.Valid(values) => new("accept", values),
                ContentDialogResult.Secondary => new("decline"),
                _ => new("cancel")
            };
        }
        finally { if (ReferenceEquals(_settingsDialog, dialog)) _settingsDialog = null; }
    }
}

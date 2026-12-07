using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;

namespace Streaik.Windows;

internal sealed partial class OpenAIChatSettingsForm
{
    private sealed record SkillOption(string Id, string Key, string Name, Func<CancellationToken, Task<JsonObject>> Prepare);

    private void ShellSkills(ChatProviderFields fields, NativeField skills, JsonObject? environment)
    {
        if (_context.Skills is not { } catalog) return;
        var options = new Dictionary<string, SkillOption>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        bool localLoaded = false, remoteLoaded = catalog.List is null || catalog.Prepare is null;
        string? cursor = null;
        CancellationTokenSource? loaded = null;
        CancellationTokenSource? adding = null;
        var loading = false;
        var loadError = false;
        var updating = false;
        var select = new ComboBox {  HorizontalAlignment = HorizontalAlignment.Stretch }.Localize(ComboBox.HeaderProperty, "ShellSkills");
        var status = fields.Note("");
        status.Visibility = Visibility.Collapsed;
        select.Localize(AutomationProperties.NameProperty, "ShellSkills");
        fields.Panel.Children.Add(select);
        var retry = new Button {  Visibility = Visibility.Collapsed }.Localize(ContentControl.ContentProperty, "RetrySkillsCatalog");
        fields.Panel.Children.Add(retry);
        var lists = new StackPanel { Spacing = 8 };
        fields.Panel.Children.Add(lists);
        var shell = Tool("shell");
        var tool = shell.Object;

        fields.Panel.Loaded += async (_, _) =>
        {
            if (_context.Cancellation.IsCancellationRequested || loaded is not null) return;
            loaded = CancellationTokenSource.CreateLinkedTokenSource(_context.Cancellation);
            Render();
            await LoadAsync();
        };
        fields.Panel.Unloaded += (_, _) =>
        {
            if (adding is { } work)
            {
                adding = null;
                work.Cancel();
                _context.SkillBusyChanged?.Invoke(false);
            }
            if (loaded is not { } session) return;
            loaded = null;
            session.Cancel();
            session.Dispose();
            loading = false;
        };
        retry.Click += async (_, _) => await LoadAsync();
        select.SelectionChanged += async (_, _) =>
        {
            if (updating || adding is not null || loaded is null || select.SelectedItem is not SkillOption option) return;
            using var work = CancellationTokenSource.CreateLinkedTokenSource(loaded.Token);
            adding = work;
            _context.SkillBusyChanged?.Invoke(true);
            Render();
            var failed = false;
            try
            {
                var item = await option.Prepare(work.Token);
                if (work.IsCancellationRequested || !ReferenceEquals(shell.Object, tool)
                    || !ReferenceEquals(shell.At("environment").Object, environment)) return;
                Change(() =>
                {
                    var values = skills.Array ?? new();
                    var key = SkillKey(item);
                    if (values.Any(value => SkillKey(value) == key)) return;
                    values.Add(item);
                    if (skills.Array is null) skills.Write(values);
                });
            }
            catch (Exception) when (work.IsCancellationRequested) { }
            catch (Exception error) when (error is ClientFailure or IOException or InvalidDataException or System.Net.Http.HttpRequestException
                or OperationCanceledException or System.Text.Json.JsonException or NotSupportedException) { failed = true; }
            finally
            {
                if (adding == work)
                {
                    adding = null;
                    _context.SkillBusyChanged?.Invoke(false);
                    Render(failed ? "Could not attach skill." : null);
                }
            }
        };

        async Task LoadAsync()
        {
            if (loading || loaded is not { } session || localLoaded && remoteLoaded) return;
            var token = session.Token;
            loading = true;
            loadError = false;
            Render();
            try
            {
                if (!localLoaded)
                {
                    try
                    {
                        foreach (var item in await catalog.Local(token))
                        {
                            token.ThrowIfCancellationRequested();
                            var draft = item.Current.Draft;
                            var id = $"local:{item.Id}";
                            options[id] = new(id, InlineKey(draft.Name, draft.Description), draft.Name,
                                ct => Task.Run(() => OpenAIShellSkills.InlineLocalAsync(draft, ct), ct));
                        }
                        localLoaded = true;
                    }
                    catch (Exception error) when (error is ClientFailure or IOException or UnauthorizedAccessException) { loadError = true; }
                    if (!token.IsCancellationRequested) Render();
                }

                while (!remoteLoaded)
                {
                    var page = await catalog.List!(cursor, token);
                    token.ThrowIfCancellationRequested();
                    if (page.NextCursor is not null && !cursors.Add(page.NextCursor))
                        throw new ClientFailure("The gateway returned a repeated skill cursor.");
                    foreach (var item in page.Skills)
                    {
                        if (!OpenAIShellSkills.TryCentralId(item.Id, out var provider, out var id)) continue;
                        var key = provider == "openai" ? "reference:" + id : InlineKey(item.Name, item.Description);
                        options[item.Id] = new(item.Id, key, item.Name, ct => catalog.Prepare!(item, ct));
                    }
                    cursor = page.NextCursor;
                    remoteLoaded = cursor is null;
                    Render();
                }
            }
            catch (Exception) when (token.IsCancellationRequested) { }
            catch (Exception error) when (error is ClientFailure or IOException or System.Net.Http.HttpRequestException
                or OperationCanceledException or System.Text.Json.JsonException) { loadError = true; }
            finally
            {
                if (loaded == session)
                {
                    loading = false;
                    Render();
                }
            }
        }

        void Render(string? message = null)
        {
            var selected = skills.Array?.Select(SkillKey).OfType<string>().ToHashSet(StringComparer.Ordinal) ?? [];
            var available = options.Values.Where(option => !selected.Contains(option.Key))
                .OrderBy(option => option.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(option => option.Id, StringComparer.Ordinal).ToArray();
            updating = true;
            select.ItemsSource = available;
            select.DisplayMemberPath = nameof(SkillOption.Name);
            select.SelectedIndex = -1;
            select.IsEnabled = adding is null && available.Length != 0;
            select.PlaceholderText = adding is not null ? L.Text("AddingSkill") : available.Length != 0 ? L.Text("SelectASkill") : loading ? L.Text("LoadingSkills") : L.Text("NoMoreSkills");
            updating = false;
            status.Text = message ?? (loadError && !loading ? L.Text("CouldNotLoadAllSkills") : "");
            status.Visibility = status.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            retry.Visibility = loadError && !loading ? Visibility.Visible : Visibility.Collapsed;
            lists.Children.Clear();
            if (skills.Array is not { } entries) return;
            foreach (var (index, item) in entries.Index())
            {
                var key = SkillKey(item);
                var label = options.Values.FirstOrDefault(option => option.Key == key)?.Name ?? Text(item, "name") ?? Text(item, "skill_id") ?? "Skill";
                var row = new StackPanel { Spacing = 4 };
                row.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap });
                var remove = fields.Button(L.Text("Removee9639"), () =>
                {
                    Change(() =>
                    {
                        entries.RemoveAt(index);
                        if (entries.Count == 0) skills.Write(null);
                    });
                    Render();
                }, row);
                AutomationProperties.SetName(remove, "Remove skill " + label);
                lists.Children.Add(row);
            }
        }

        static string? Text(JsonNode? node, string key) => node is JsonObject item && item[key] is JsonValue value
            && value.TryGetValue<string>(out var text) ? text : null;
        static string InlineKey(string? name, string? description) => "inline:" + System.Text.Json.JsonSerializer.Serialize(new[] { name, description });
        static string? SkillKey(JsonNode? item) => Text(item, "type") switch
        {
            "inline" => InlineKey(Text(item, "name"), Text(item, "description")),
            "skill_reference" when Text(item, "skill_id") is { } id => "reference:" + id,
            _ => null
        };
    }
}

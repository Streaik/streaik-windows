using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using static Streaik.Client.AgentFields;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private sealed partial class AgentForm
    {
        private bool _attachingPlugin;

        private void BuildPlugins(StackPanel panel)
        {
            var tools = ToolsOfType("plugins").Where(AgentPluginArchives.IsDirectPluginTool).ToList();
            var initial = tools.FirstOrDefault();
            var unsupported = tools.Any(tool => tool["plugins"] is { } node && node is not JsonArray);
            JsonObject EnsureTool()
            {
                if (tools.Count != 0) return tools[0];
                var tool = AddTool("plugins");
                tool["plugins"] = new JsonArray();
                tools.Add(tool);
                return tool;
            }

            var controls = Columns(panel, 2);
            var mode = new StackPanel { MinWidth = 0 };
            AddColumn(controls, mode, 0);
            var execution = Choice(mode, "Execution", Text(initial?["execution"]), ExecutionChoices(), value =>
            {
                EnsureTool();
                foreach (var tool in tools) Set(tool, "execution", NonEmpty(value));
            }, !unsupported);
            var search = Input("SearchPlugins", "", 1);
            AddColumn(controls, search, 1);
            var rows = Group(panel, "Plugins");
            if (unsupported) { Empty(rows, "AgentPluginsUnsupported"); return; }

            AgentPluginPackage[] installed = [];
            var attachments = new List<(AgentPluginPackage? Package, JsonArray Entries, int Index)>();
            var owner = _window._edition.Profile;
            var loaded = false;
            search.TextChanged += (_, _) => RenderRows();
            RenderRows();
            _tabs.SelectionChanged += Select;
            Select(_tabs, null);

            bool Current() => !_token.IsCancellationRequested && !_window._closed && _window._edition.Profile == owner;

            void Select(NavigationView sender, NavigationViewSelectionChangedEventArgs? args)
            {
                if (!ReferenceEquals(sender.SelectedItem, sender.MenuItems[Array.IndexOf(_sectionOrder, Plugins)])) return;
                sender.SelectionChanged -= Select;
                _ = LoadAsync();
            }

            async Task LoadAsync()
            {
                try
                {
                    foreach (var entries in tools.Select(tool => tool["plugins"]).OfType<JsonArray>())
                        for (int i = 0; i < entries.Count; i++)
                        {
                            AgentPluginPackage? package = null;
                            try { package = await AgentPluginArchives.UnpackAsync(entries[i], _token); }
                            catch (Exception e) when (e is ClientFailure or IOException or JsonException) { }
                            attachments.Add((package, entries, i));
                        }
                    installed = await _window.PluginLibraryAsync(owner, null, _token);
                }
                catch (OperationCanceledException) when (!Current()) { }
                catch (Exception e) when (e is ClientFailure or IOException or UnauthorizedAccessException or JsonException)
                { if (Current()) Error(Problem(e)); }
                finally { loaded = true; if (Current()) RenderRows(); }
            }

            void RenderRows()
            {
                rows.Children.Clear();
                if (execution is not null) execution.IsEnabled = loaded && !_attachingPlugin;
                if (!loaded || _attachingPlugin) { Empty(rows, _attachingPlugin ? "AttachingAgentPlugin" : "AgentPluginsLoading"); return; }
                var query = search.Text.Trim();
                for (int position = 0; position < attachments.Count; position++)
                {
                    var (package, entries, index) = attachments[position];
                    if (package is not null && !package.Matches(query)) continue;
                    var name = package?.Manifest.Title ?? L.Text("AgentSavedPlugin", position + 1);
                    Row(name, true, () => Remove(entries, index));
                }
                foreach (var package in installed.Where(package => package.Matches(query) && !attachments.Any(item =>
                    item.Package?.Manifest.Name == package.Manifest.Name)))
                    Row(package.Manifest.Title, false, () => _ = AttachAsync(package));
                if (rows.Children.Count == 0) Empty(rows, query.Length == 0 ? "AgentNoPlugins" : "AgentNoMatchingPlugins");
            }

            void Row(string name, bool selected, Action change)
            {
                var toggle = new ToggleSwitch { Header = name, IsOn = selected };
                toggle.Toggled += (_, _) => { if (!_attachingPlugin && toggle.IsOn != selected) change(); };
                rows.Children.Add(toggle);
            }

            void Remove(JsonArray entries, int index)
            {
                entries.RemoveAt(index);
                attachments.RemoveAll(item => ReferenceEquals(item.Entries, entries) && item.Index == index);
                for (var i = 0; i < attachments.Count; i++)
                    if (ReferenceEquals(attachments[i].Entries, entries) && attachments[i].Index > index)
                        attachments[i] = (attachments[i].Package, entries, attachments[i].Index - 1);
                Status("");
                RenderRows();
            }

            async Task AttachAsync(AgentPluginPackage package)
            {
                _attachingPlugin = true;
                Status("");
                RenderRows();
                try
                {
                    var archive = await AgentPluginArchives.PackAsync(package, _token);
                    if (!Current()) return;
                    AgentPluginArchives.Validate(tools.Select(tool => tool["plugins"]).OfType<JsonArray>().SelectMany(array => array).Append(archive));
                    var target = EnsureTool();
                    if (target["plugins"] is not JsonArray entries) target["plugins"] = entries = new();
                    attachments.Add((package, entries, entries.Count));
                    entries.Add(archive);
                }
                catch (OperationCanceledException) when (!Current()) { }
                catch (Exception e) when (e is ClientFailure or IOException or JsonException)
                { if (Current()) Error(Problem(e)); }
                finally { _attachingPlugin = false; if (Current()) RenderRows(); }
            }
        }
    }
}

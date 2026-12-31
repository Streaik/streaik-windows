using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    // This form edits portable configuration only. It intentionally does not use the MCP client or connection library.
    private sealed class PluginMcpForm
    {
        private static readonly string[] Transports = ["streamable-http", "stdio", "sse"];
        private readonly List<ServerDraft> _servers = [];
        private readonly string _schema;
        private readonly ComboBox _selector = PluginCombo("PluginMcpServers");
        private readonly ComboBox _transport = PluginCombo("PluginTransport");
        private readonly TextBox _name, _url, _command, _args, _env, _cwd, _headers;
        private readonly StackPanel _form, _remote, _stdio;
        private readonly TextBlock _status = Caption("");
        private readonly Button _remove = PluginAction("PluginRemoveMcpServer", Icon.Delete);
        private readonly Button _reset = PluginAction("PluginRemoveMcpFile", Icon.Delete);
        private ServerDraft? _selected;
        private bool _changing, _changed, _clearFile, _invalidFile;

        public PluginMcpForm(AgentPluginPackage? package)
        {
            _schema = package?.Manifest.Schema ?? AgentPluginPackage.ManifestSchema;
            _name = PluginField("PluginServerName", null);
            _url = PluginField("PluginEndpointUrl", null);
            _command = PluginField("PluginCommand", null);
            _args = PluginField("PluginArgumentsJson", null, multiline: true);
            _env = PluginField("PluginEnvironmentJson", null, multiline: true);
            _cwd = PluginField("PluginWorkingDirectory", null);
            _headers = PluginField("PluginHeadersJson", null, multiline: true);
            _transport.ItemsSource = Transports;
            _remote = PluginPanel(_url, _headers);
            _stdio = PluginPanel(_command, _args, _env, _cwd);
            _form = PluginPanel(_name, _transport, _remote, _stdio);
            Panel = PluginPanel(_selector, _status);
            var add = PluginAction("PluginAddMcpServer", Icon.Add);
            Panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { add, _remove } });
            Panel.Children.Add(_reset);
            add.Click += (_, _) =>
            {
                var next = new ServerDraft("", Transports[0]);
                _servers.Add(next);
                _changed = true;
                _clearFile = _invalidFile = false;
                RefreshSelector(next);
                _name.Focus(FocusState.Programmatic);
            };
            _remove.Click += (_, _) =>
            {
                if (_selected is null) return;
                var index = _servers.IndexOf(_selected);
                _servers.RemoveAt(index);
                _changed = true;
                RefreshSelector(_servers.ElementAtOrDefault(Math.Min(index, _servers.Count - 1)));
            };
            _reset.Click += (_, _) =>
            {
                _invalidFile = false;
                _changed = _clearFile = true;
                RefreshSelector(null);
            };
            Panel.Children.Add(_form);
            _selector.SelectionChanged += (_, _) =>
            {
                if (_changing) return;
                RefreshSelectorSelection();
            };
            _transport.SelectionChanged += (_, _) => { Capture(); RefreshVisibility(); };
            foreach (var field in new[] { _name, _url, _command, _args, _env, _cwd, _headers }) field.TextChanging += (_, _) => Capture();

            var mcp = package?.Data.Files.FirstOrDefault(file => file.Path == AgentPluginPackage.McpPath);
            _invalidFile = package?.Data.DeniedPaths.Contains(AgentPluginPackage.McpPath) == true
                || package?.Data.Files.Any(file => file.Path.StartsWith("mcp.json/", StringComparison.Ordinal)) == true;
            if (mcp is not null)
            {
                if (mcp.Data is null) _invalidFile = true;
                else try
                {
                    foreach (var (name, value) in AgentPluginPackage.ReadMcp(mcp.Data, _schema))
                        _servers.Add(new(name, Text(value, "type"), value, Text(value, "url"), Text(value, "command"),
                            Raw(value, "args"), Raw(value, "env"), Text(value, "cwd"), Raw(value, "headers")));
                }
                catch (ClientFailure) { _invalidFile = true; }
            }
            RefreshSelector(_servers.FirstOrDefault());
        }

        public StackPanel Panel { get; }

        public (bool Changed, AgentPluginFile? File) GetChange(IReadOnlyList<string> denied)
        {
            if (!_changed) return (false, null);
            if (_clearFile) return (true, null);
            var configs = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var draft in _servers)
            {
                var name = draft.Modified || draft.Original is null ? draft.Name.Trim() : draft.Name;
                if ((draft.Modified || draft.Original is null) && name.Length == 0)
                    throw new ClientFailure(L.Text("PluginServerNameRequired"));
                if (configs.ContainsKey(name)) throw new ClientFailure(L.Text("PluginDuplicateServerName", name));
                if (!draft.Modified && draft.Original is { } original) { configs.Add(name, original); continue; }
                var config = new Dictionary<string, object> { ["type"] = draft.Transport };
                if (_schema == AgentPluginPackage.ManifestSchema && draft.Original is { ValueKind: JsonValueKind.Object } source
                    && source.TryGetProperty("extensions", out var extensions)) config["extensions"] = extensions;
                if (draft.Transport == "stdio")
                {
                    config["command"] = draft.Command;
                    if (draft.Cwd.Length > 0) config["cwd"] = draft.Cwd;
                    AddJson(config, "args", draft.Args, "PluginArgumentsJson");
                    AddJson(config, "env", draft.Env, "PluginEnvironmentJson");
                }
                else
                {
                    config["url"] = draft.Url.Trim();
                    AddJson(config, "headers", draft.Headers, "PluginHeadersJson");
                }
                var json = JsonSerializer.SerializeToElement(config);
                try { AgentPluginPackage.ValidateServer(json, denied, _schema); }
                catch (ClientFailure error) { throw new ClientFailure($"{name}: {error.Message}"); }
                configs.Add(name, json);
            }
            var file = AgentPluginPackage.WriteMcp(configs, _schema);
            if (file.Data!.Length > AgentPluginPackage.JsonLimit) throw new ClientFailure(L.Text("PluginMcpFileTooLarge"));
            return (true, file);
        }

        private static void AddJson(Dictionary<string, object> config, string key, string text, string label)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            if (text.Length > AgentPluginPackage.JsonLimit) throw new ClientFailure(L.Text("PluginMcpFileTooLarge"));
            try { using var json = JsonDocument.Parse(text); config[key] = json.RootElement.Clone(); }
            catch (JsonException) { throw new ClientFailure(L.Text("PluginInvalidJson", L.Text(label))); }
        }

        private void RefreshSelector(ServerDraft? selected)
        {
            _changing = true;
            _selector.ItemsSource = _servers.Select(draft => new ComboBoxItem { Tag = draft, Content = Label(draft) }).ToArray();
            _selector.SelectedIndex = selected is null ? -1 : _servers.IndexOf(selected);
            _changing = false;
            RefreshSelectorSelection();
        }

        private void RefreshSelectorSelection()
        {
            _selected = (_selector.SelectedItem as ComboBoxItem)?.Tag as ServerDraft;
            _changing = true;
            _name.Text = _selected?.Name ?? "";
            _transport.SelectedItem = _selected?.Transport;
            _url.Text = _selected?.Url ?? "";
            _command.Text = _selected?.Command ?? "";
            _args.Text = _selected?.Args ?? "";
            _env.Text = _selected?.Env ?? "";
            _cwd.Text = _selected?.Cwd ?? "";
            _headers.Text = _selected?.Headers ?? "";
            _changing = false;
            RefreshVisibility();
        }

        private void RefreshVisibility()
        {
            _selector.Visibility = _servers.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            _form.Visibility = _selected is not null ? Visibility.Visible : Visibility.Collapsed;
            _remove.IsEnabled = _selected is not null;
            _reset.Visibility = _invalidFile ? Visibility.Visible : Visibility.Collapsed;
            _stdio.Visibility = _transport.SelectedItem is "stdio" ? Visibility.Visible : Visibility.Collapsed;
            _remote.Visibility = _transport.SelectedItem is "streamable-http" or "sse" ? Visibility.Visible : Visibility.Collapsed;
            SetStatusText(_status, _servers.Count == 0 ? L.Text(_invalidFile ? "PluginInvalidMcpFile" : "PluginNoMcpServers") : null);
        }

        private void Capture()
        {
            if (_changing || _selected is not { } draft) return;
            var transport = _transport.SelectedItem as string ?? draft.Transport;
            var state = (_name.Text, transport, _url.Text, _command.Text, _args.Text, _env.Text, _cwd.Text, _headers.Text);
            if (state == (draft.Name, draft.Transport, draft.Url, draft.Command, draft.Args, draft.Env, draft.Cwd, draft.Headers)) return;
            (draft.Name, draft.Transport, draft.Url, draft.Command, draft.Args, draft.Env, draft.Cwd, draft.Headers) = state;
            draft.Modified = _changed = true;
            if (_selector.SelectedItem is ComboBoxItem item) item.Content = Label(draft);
        }

        private static string Label(ServerDraft draft) => draft.Name.Length == 0 ? L.Text("PluginUnnamedServer") : draft.Name;
        private static string Text(JsonElement node, string key)
        {
            try { return node.ValueKind == JsonValueKind.Object && node.TryGetProperty(key, out var value)
                && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : ""; }
            catch (InvalidOperationException) { return ""; } // Keep malformed imported entries unchanged until edited.
        }
        private static string Raw(JsonElement node, string key) => node.ValueKind == JsonValueKind.Object && node.TryGetProperty(key, out var value)
            ? value.GetRawText() : "";

        private sealed class ServerDraft(string name, string type, JsonElement? original = null, string url = "", string command = "", string args = "",
            string env = "", string cwd = "", string headers = "")
        {
            public string Name = name, Transport = type, Url = url, Command = command, Args = args, Env = env, Cwd = cwd, Headers = headers;
            public readonly JsonElement? Original = original;
            public bool Modified;
        }
    }
}

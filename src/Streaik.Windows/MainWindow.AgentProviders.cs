using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using static Streaik.Client.AgentFields;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private sealed partial class AgentForm
    {
        private sealed record ProviderModel(JsonObject Data, CatalogItem Catalog, ChatProviderFormRegistration? Registration)
        {
            public JsonObject? Options => Data["providerMetadata"] as JsonObject;
            public void Store(JsonObject options) => Set(Data, "providerMetadata", options.Count == 0 ? null : options.DeepClone());
        }

        private readonly Dictionary<string, NavigationViewItem> _providerTabs = new(StringComparer.OrdinalIgnoreCase);

        private void RefreshProviders()
        {
            var previous = _providerTabs.FirstOrDefault(pair => ReferenceEquals(pair.Value, _tabs.SelectedItem)).Key;
            if (previous is not null) _tabs.SelectedItem = _tabs.MenuItems[0];
            foreach (var tab in _providerTabs.Values) _tabs.MenuItems.Remove(tab);
            _providerTabs.Clear();

            foreach (var group in Models(_data).Select(data => (Data: data, Catalog: AgentCatalogModel(data)))
                .Select(item => (item.Data, item.Catalog, Provider: ModelPickerPresentation.ProviderId(item.Catalog)))
                .Where(item => item.Provider is not null).GroupBy(item => item.Provider!, StringComparer.OrdinalIgnoreCase))
            {
                var transport = _data["transport"] is JsonValue value && value.TryGetValue<string>(out var path) && !string.IsNullOrEmpty(path)
                    ? "/" + path.TrimStart('/') : "/api/chat";
                var models = group.Select(item => new ProviderModel(item.Data, item.Catalog,
                        item.Catalog.Type is null or "language" or "decision" ? ChatProviderForms.Find(item.Catalog, transport) : null))
                    .Where(model => model.Registration is not null || model.Options is { Count: > 0 }).ToArray();
                if (models.Length == 0) continue;

                var label = ModelPickerPresentation.ProviderLabel(group.Key);
                FrameworkElement view = models.Length == 1 ? SettingsScroll(BuildProviderModel(models[0])) : BuildProviderTabs(label, models);
                AddSection(_tabs, label, view);
                var tab = (NavigationViewItem)_tabs.MenuItems[^1];
                _providerTabs.Add(group.Key, tab);
                if (StringComparer.OrdinalIgnoreCase.Equals(group.Key, previous)) _tabs.SelectedItem = tab;
            }
        }

        private NavigationView BuildProviderTabs(string provider, ProviderModel[] models)
        {
            var tabs = SectionNavigation(L.Text("AgentProviderModels", provider), NavigationViewPaneDisplayMode.Left);
            tabs.OpenPaneLength = 184;
            tabs.IsPaneOpen = true;
            tabs.SizeChanged += (_, args) => tabs.OpenPaneLength = Math.Clamp(args.NewSize.Width * .3, 112, 192);
            var content = new ContentControl { IsTabStop = false, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch };
            tabs.Content = content;
            if (models[0].Registration is { } first && models.All(model => model.Registration?.Id == first.Id))
                AddSection(tabs, L.Text("All"), -1);
            for (var index = 0; index < models.Length; index++)
            {
                var catalog = models[index].Catalog;
                var name = ModelPickerPresentation.Label(catalog);
                var tab = new NavigationViewItem { Content = new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis }, Tag = index };
                AutomationProperties.SetName(tab, name);
                ToolTipService.SetToolTip(tab, catalog.Id);
                tabs.MenuItems.Add(tab);
            }

            int? shown = null;
            tabs.SelectionChanged += (_, _) => ShowSelection();
            tabs.SelectedItem = tabs.MenuItems[0];
            ShowSelection();
            return tabs;

            void ShowSelection()
            {
                if (tabs.SelectedItem is not NavigationViewItem { Tag: int index } || shown == index) return;
                shown = index;
                // Build from the current model data when switching so bulk edits and individual overrides stay in sync.
                content.Content = SettingsScroll(index < 0 ? BuildProviderAll(models) : BuildProviderModel(models[index]));
            }
        }

        private StackPanel BuildProviderModel(ProviderModel model)
        {
            var panel = new StackPanel { Spacing = 10 };
            if (_edit && model.Registration is not null)
                panel.Children.Add(CreateProviderForm(model, model.Store));
            else if (model.Options is { Count: > 0 } options)
                Display(panel, "Configuration", string.Join(" · ", options.Select(pair => pair.Key)));
            else Empty(panel, "NoAgentSettings");
            return panel;
        }

        private StackPanel BuildProviderAll(ProviderModel[] models)
        {
            var panel = new StackPanel { Spacing = 10 };
            var groups = models.Where(model => model.Registration is not null)
                .GroupBy(model => model.Catalog.Type!, StringComparer.Ordinal).ToArray();
            if (!_edit || groups.Length == 0)
            {
                Empty(panel, "AgentProviderNoBulkSettings");
                return panel;
            }

            panel.Children.Add(BodyText(L.Text("AgentProviderBulkHint")));
            var slot = new StackPanel();
            if (groups.Length == 1) panel.Children.Add(BodyText(L.Text("AgentProviderModelType", groups[0].Key)));
            else Choice(panel, "Type", groups[0].Key, groups.Select(group => (group.Key, group.Key)).ToArray(),
                type => ShowGroup(groups.Single(group => group.Key == type)));
            panel.Children.Add(slot);
            ShowGroup(groups[0]);
            return panel;

            void ShowGroup(IEnumerable<ProviderModel> group)
            {
                var targets = group.ToArray();
                var first = targets[0];
                var previous = (JsonObject?)first.Options?.DeepClone() ?? new JsonObject();
                slot.Children.Clear();
                slot.Children.Add(CreateProviderForm(first, draft =>
                {
                    if (JsonNode.DeepEquals(previous, draft)) return;
                    first.Store(draft);
                    foreach (var target in targets.Skip(1))
                    {
                        var merged = AgentProviderOptions.ApplyChanges(target.Options, previous, draft);
                        if (!JsonNode.DeepEquals(target.Options ?? new JsonObject(), merged)) target.Store(merged);
                    }
                    previous = (JsonObject)draft.DeepClone();
                }));
            }
        }

        private FrameworkElement CreateProviderForm(ProviderModel model, Action<JsonObject> apply)
        {
            IChatProviderForm? form = null;
            form = model.Registration!.Create(new(model.Catalog, model.Options ?? new(), () =>
            {
                if (form is not null) apply(form.Draft);
            }, _token, AllowTransientSecrets: false));
            return form.View;
        }
    }
}

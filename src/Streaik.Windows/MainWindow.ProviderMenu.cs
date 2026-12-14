using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private string? _providerFilterProfile;
    private ModelProviderFilters _providerFilters = new();

    private ModelProviderFilters ProviderFilters
    {
        get
        {
            var profile = _edition.Profile;
            if (_providerFilterProfile == profile) return _providerFilters;
            _providerFilterProfile = profile;
            _providerFilters = new();
            if (profile is not null)
            {
                try { _providerFilters = _state.ReadModelProviderFilters(profile); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { /* Use in-session preferences. */ }
            }
            return _providerFilters;
        }
    }

    private MenuFlyoutSubItem? ProviderMenu()
    {
        if (_edition.Profile is not { } profile || _page is not ("chat" or "images" or "videos" or "speech" or "transcriptions")) return null;
        var menu = new MenuFlyoutSubItem {  Icon = FluentIconOf(Icon.Building) }.Localize(MenuFlyoutSubItem.TextProperty, "Providers");
        var filters = ProviderFilters;
        if (_page == "chat")
        {
            // Direct chat may switch protocols when a model is picked, so use the full picker catalog.
            AddGroup("Language", ModelProviderType.Language, ChatModels);
            // The Gateway catalog advertises realtime models even though Windows does not run voice chat yet.
            AddGroup("Realtime", ModelProviderType.Realtime, _models.Where(ModelProviderFilters.IsRealtime));
        }
        else if (_page == "images") AddChecklist(menu, ModelProviderType.Image, ModelProviderFilters.ProviderIds(ImageModels));
        else if (_page == "speech") AddChecklist(menu, ModelProviderType.Speech, ModelProviderFilters.ProviderIds(SpeechModels));
        else if (_page == "transcriptions") AddChecklist(menu, ModelProviderType.Transcription, ModelProviderFilters.ProviderIds(TranscriptionModels));
        else AddChecklist(menu, ModelProviderType.Video, ModelProviderFilters.ProviderIds(VideoModels));
        return menu;

        void AddGroup(string label, ModelProviderType type, IEnumerable<CatalogItem> models)
        {
            var ids = ModelProviderFilters.ProviderIds(models);
            var group = new MenuFlyoutSubItem();
            void UpdateTitle() => group.Text = ids.Length == 0 ? label : $"{label} ({ids.Count(id => filters.IsEnabled(type, id))}/{ids.Length})";
            UpdateTitle();
            AddChecklist(group, type, ids, UpdateTitle);
            menu.Items.Add(group);
        }

        void AddChecklist(MenuFlyoutSubItem parent, ModelProviderType type, string[] ids, Action? updateTitle = null)
        {
            if (ids.Length == 0)
            {
                parent.Items.Add(new MenuFlyoutItem { Text = _connecting ? L.Text("LoadingProviders") : L.Text("NoProvidersAvailable"), IsEnabled = false });
                return;
            }
            foreach (var (id, label) in ids.Select(id => (id, ModelPickerPresentation.ProviderLabel(id)))
                .OrderBy(entry => entry.Item2, StringComparer.CurrentCultureIgnoreCase))
            {
                var item = new ToggleMenuFlyoutItem { Text = label, IsChecked = filters.IsEnabled(type, id) };
                item.Click += (_, _) =>
                {
                    if (!string.Equals(profile, _edition.Profile, StringComparison.Ordinal)) return;
                    filters.SetEnabled(type, id, item.IsChecked);
                    switch (type)
                    {
                        case ModelProviderType.Language: RefreshChatControls(); break;
                        case ModelProviderType.Image: _refreshImagePage?.Invoke(); break;
                        case ModelProviderType.Video: _refreshVideoPage?.Invoke(); break;
                        case ModelProviderType.Speech: _refreshSpeechPage?.Invoke(); break;
                        case ModelProviderType.Transcription: _refreshTranscriptionPage?.Invoke(); break;
                    }
                    updateTitle?.Invoke();
                    try { _state.SaveModelProviderFilters(profile, filters); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { /* Retain the in-session value. */ }
                };
                parent.Items.Add(item);
            }
        }
    }
}

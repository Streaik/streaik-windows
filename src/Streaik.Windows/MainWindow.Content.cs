using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private ConversationLibrary? _conversationLibrary;
    private CancellationTokenSource? _contentLifetime;
    private ContentClient? _centralContent;
    private ContentMediaCache? _contentMedia;
    private IReadOnlyList<Conversation>? _storedHistory;
    private CancellationTokenSource? _historyRequest;
    private bool _changingHistory;
    private int _savingRealtime;

    private ContentClient? AvailableContent => ((IEditionSession)_edition).Content;

    private void ResetContentSession(bool? local = null)
    {
        foreach (var request in _nameRequests.Values.ToArray()) request.Cancel();
        _nameRequests.Clear();
        _contentLifetime?.Cancel();
        _contentLifetime?.Dispose();
        CloseSpeechPlayback();
        _contentMedia?.Dispose();
        _contentMedia = null;
        _contentLifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _storedHistory = null;
        _scheduleTimer?.Stop();
        _scheduleRetry.Clear();
        _scheduleDraft = null;
        _runNotices.Clear();
        _centralContent = null;
        _conversationLibrary = null;
        if (_edition.Profile is not { } profile) return;
        if (AvailableContent is { } content)
        {
            // If we cannot read the preference, don't assume the user agreed to send new content centrally.
            try { if (!(local ?? _state.PrefersLocalContent(profile, content.BaseUrl))) _centralContent = content; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { SetStatus(L.Text("ReadLocalSettingsFailed")); }
        }
        _conversationLibrary = new(_state, profile, _centralContent, _contentLifetime.Token);
        if (_centralContent is not null) _contentMedia = new();
    }

    private FrameworkElement BuildStorageSetting(List<Action> refreshActions)
    {
        var picker = new ComboBox().Localize(AutomationProperties.NameProperty, "Storage");
        picker.Items.Add(new ComboBoxItem().Localize(ContentControl.ContentProperty, "Central"));
        picker.Items.Add(new ComboBoxItem().Localize(ContentControl.ContentProperty, "Local"));
        var card = PreferenceCard("Storage", picker);
        var refreshing = false;
        void Refresh()
        {
            refreshing = true;
            card.Visibility = AvailableContent is null || _edition.Profile is null ? Visibility.Collapsed : Visibility.Visible;
            picker.SelectedIndex = _centralContent is null ? 1 : 0;
            picker.IsEnabled = CanSwitchStorage;
            refreshing = false;
        }
        refreshActions.Add(Refresh);
        picker.SelectionChanged += (_, _) =>
        {
            if (refreshing) return;
            if (!CanSwitchStorage || AvailableContent is not { } content || _edition.Profile is not { } profile)
            { Refresh(); return; }
            var local = picker.SelectedIndex == 1;
            if (local == (_centralContent is null)) return;
            try { _state.SaveContentPreference(profile, content.BaseUrl, local); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { Refresh(); SetStatus(L.Text("SaveLocalSettingsFailed")); return; }
            ResetContentSession(local);
            _mcpSelections.Clear();
            SetHistoryTransferStatus("");
            ResetConversation();
            ResetImagesForProfile();
            ResetSpeechForProfile();
            ResetTranscriptionsForProfile();
            SyncVideoSession();
            RefreshHistory();
            if (_page != "chat") ShowPage(_page);
            Refresh();
        };
        return card;
    }

    private bool CanSwitchStorage => CanChangeConnection && !_transferring && !_changingHistory
        && _imageRun is null && _videoSubmit is null && _realtimeChat is null && _savingRealtime == 0;
}

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Streaik.Client;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private readonly List<ChatAttachment> _chatAttachments = [];
    private Button _attachmentMenu = null!;
    private ScrollViewer _attachmentStrip = null!;
    private StackPanel _attachmentBadges = null!;
    private InfoBar _attachmentDraftNotice = null!;
    private bool _loadingAttachments;
    private bool CanEditChatAttachments => !_closed && CanChangeConnection && !_loadingAttachments;

    private Button BuildChatAttachmentMenu()
    {
        _attachmentMenu = IconButton(L.Ref("AddAttachmentsOrModelContext"), Icon.Add);
        var menu = BuildComposerAttachmentFlyout(() => LoadChatFilesAsync(PickChatFilesAsync),
            AddChatLinkAsync, () => _preferences.ChatFileUploadsEnabled);
        AddModelContextSubmenu(menu);
        AddSkillsSubmenu(menu);
        AddPluginsSubmenu(menu);
        _attachmentMenu.Flyout = menu;
        return _attachmentMenu;
    }

    private FrameworkElement BuildChatAttachmentStrip()
    {
        _attachmentBadges = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        _attachmentStrip = new ScrollViewer { Content = _attachmentBadges, Name = "ChatAttachments",
            HorizontalScrollMode = ScrollMode.Enabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Visibility = Visibility.Collapsed };
        _attachmentStrip.Localize(AutomationProperties.NameProperty, "DraftAttachments");
        return _attachmentStrip;
    }

    private void UpdateChatAttachmentBadges(bool refresh = true)
    {
        _attachmentBadges.Children.Clear();
        foreach (var item in _chatAttachments)
        {
            var content = AttachmentBadgeContent(item.Name, item switch
            {
                ChatMcpResourceAttachment => ModelContextIcon,
                ChatLinkAttachment => Icon.Link,
                _ => Icon.Document
            });
            var dismiss = FluentIconOf(Icon.Dismiss);
            dismiss.FontSize = 12;
            dismiss.VerticalAlignment = VerticalAlignment.Center;
            content.Children.Add(dismiss);
            var badge = new Button { Content = content, CornerRadius = new(12), Padding = new(7, 3, 7, 3) };
            AutomationProperties.SetName(badge, L.Text("Remove", item.Name));
            ToolTipService.SetToolTip(badge, L.Text("Remove", item.Name));
            badge.Click += (_, _) =>
            {
                if (!CanEditChatAttachments) return;
                var index = _chatAttachments.FindIndex(candidate => ReferenceEquals(candidate, item));
                if (index < 0) return;
                _chatAttachments.RemoveAt(index);
                UpdateChatAttachmentBadges();
                SetStatus("");
                if (_attachmentBadges.Children.Count != 0)
                    ((Button)_attachmentBadges.Children[Math.Min(index, _attachmentBadges.Children.Count - 1)]).Focus(FocusState.Programmatic);
                else _prompt.Focus(FocusState.Programmatic);
            };
            _attachmentBadges.Children.Add(badge);
        }
        _attachmentStrip.Visibility = _chatAttachments.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (refresh) RefreshChatControls();
    }

    private static StackPanel AttachmentBadgeContent(string name, Icon icon)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        var glyph = FluentIconOf(icon);
        glyph.FontSize = 14;
        glyph.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetAccessibilityView(glyph, AccessibilityView.Raw);
        row.Children.Add(glyph);
        var label = Caption(name);
        label.MaxWidth = 220;
        label.TextWrapping = TextWrapping.NoWrap;
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        row.Children.Add(label);
        return row;
    }

    private bool RefreshChatAttachmentControls()
    {
        if (_chatAttachments.Any(item => item is ChatMcpResourceAttachment))
        {
            var connections = ComposerMcpServers().Select(entry => entry.Connection).ToHashSet();
            if (_chatAttachments.RemoveAll(item => item is ChatMcpResourceAttachment resource && !connections.Contains(resource.Connection)) != 0)
                UpdateChatAttachmentBadges(refresh: false);
        }
        var failure = ChatAttachments.CheckLimits(_chatAttachments, _preferences.ChatFileUploadsEnabled, _preferences.ChatMaxFileSizeMb);
        _attachmentDraftNotice.Message = failure is null ? "" : AttachmentLimitText(failure).ToString();
        _attachmentDraftNotice.IsOpen = failure is not null;
        UpdateChatNoticeVisibility(_attachmentDraftNotice);
        _attachmentMenu.IsEnabled = CanEditChatAttachments;
        foreach (var badge in _attachmentBadges.Children.OfType<Button>()) badge.IsEnabled = CanEditChatAttachments;
        return failure is null;
    }

    private static LocalizedText AttachmentLimitText(ChatAttachmentLimitFailure failure) => failure.Limit switch
    {
        ChatAttachmentLimit.UploadsDisabled => L.Ref("ChatFileUploadsDisabled"),
        ChatAttachmentLimit.PerFile => L.Ref("ChatFileOverLimit", failure.LimitMb),
        _ => L.Ref("ChatAttachmentsOverLimit", failure.LimitMb)
    };

    private void ClearChatAttachments()
    {
        if (_chatAttachments.Count == 0) return;
        _chatAttachments.Clear();
        UpdateChatAttachmentBadges();
    }

    private void EnableChatFileDrop(Panel composer)
    {
        composer.AllowDrop = true;
        composer.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        composer.AddHandler(UIElement.DragOverEvent, new DragEventHandler(ChatFileDragOver), true);
        composer.AddHandler(UIElement.DropEvent, new DragEventHandler(ChatFilesDropped), true);
    }

    private void ChatFileDragOver(object sender, DragEventArgs args)
    {
        if (!args.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var accept = CanEditChatAttachments && _preferences.ChatFileUploadsEnabled && _chatAttachments.Count < ChatAttachments.CountLimit;
        args.AcceptedOperation = accept ? DataPackageOperation.Copy : DataPackageOperation.None;
        if (accept) args.DragUIOverride.Caption = "Attach files";
        args.Handled = true;
    }

    private async void ChatFilesDropped(object sender, DragEventArgs args)
    {
        if (!args.DataView.Contains(StandardDataFormats.StorageItems)) return;
        args.Handled = true;
        var deferral = args.GetDeferral();
        try { await LoadChatFilesAsync(async () => await args.DataView.GetStorageItemsAsync()); }
        finally { deferral.Complete(); }
    }

    private async Task<IReadOnlyList<StorageFile>> PickChatFilesAsync()
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        picker.FileTypeFilter.Add("*");
        return await picker.PickMultipleFilesAsync();
    }

    private Task LoadChatFilesAsync<T>(Func<Task<IReadOnlyList<T>>> select) where T : IStorageItem =>
        LoadChatAttachmentsAsync(async () => ComposerStorageFiles(await select()));

    private async Task LoadChatAttachmentsAsync(Func<Task<IReadOnlyList<ComposerFile>>> select)
    {
        if (!CanEditChatAttachments) return;
        if (!_preferences.ChatFileUploadsEnabled) { SetStatus(L.Ref("ChatFileUploadsDisabled")); return; }
        if (_chatAttachments.Count == ChatAttachments.CountLimit) { SetStatus(AttachmentCountError); return; }
        var conversation = _conversation;
        _loadingAttachments = true;
        RefreshChatControls();
        try
        {
            var files = await select();
            if (!Current() || files.Count == 0) return;
            if (files.Count + _chatAttachments.Count > ChatAttachments.CountLimit) throw new ClientFailure(AttachmentCountError);
            var pending = new List<ChatAttachment>();
            foreach (var file in files)
            {
                var size = await file.GetSizeAsync();
                if (!Current()) return;
                pending.Add(new ChatFileAttachment(file.Name, ChatAttachments.MediaTypeForFile(file.Name, file.ContentType),
                    size, file.OpenReadAsync));
            }
            ChatAttachments.ValidateDraft((ChatAttachment[])[.. _chatAttachments, .. pending],
                _preferences.ChatFileUploadsEnabled, _preferences.ChatMaxFileSizeMb);
            _chatAttachments.AddRange(pending);
            SetStatus("");
            UpdateChatAttachmentBadges();
        }
        catch (ChatAttachmentLimitFailure failure) { if (Current()) SetStatus(AttachmentLimitText(failure)); }
        catch (Exception error)
        {
            if (Current()) SetStatus(error is ClientFailure ? Problem(error) : L.Text("WindowsCouldNotAddTheSelectedFiles"));
        }
        finally
        {
            _loadingAttachments = false;
            RefreshChatControls();
        }

        bool Current() => !_closed && CanChangeConnection && ReferenceEquals(conversation, _conversation);
    }

    private static string AttachmentCountError => $"Attach up to {ChatAttachments.CountLimit} items per message.";

    private async Task AddChatLinkAsync()
    {
        if (!CanEditChatAttachments || !CanShowSettings || Shell.XamlRoot is not { } root) return;
        if (_chatAttachments.Count == ChatAttachments.CountLimit) { SetStatus(AttachmentCountError); return; }
        var conversation = _conversation;
        var url = new TextBox {  PlaceholderText = "https://example.com", MaxLength = 4096 }.Localize(TextBox.HeaderProperty, "URL");
        var validation = Caption("");
        validation.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(validation, AutomationLiveSetting.Polite);
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(url);
        body.Children.Add(validation);
        var dialog = new ContentDialog { XamlRoot = root, RequestedTheme = Shell.RequestedTheme,  Content = body,
              DefaultButton = ContentDialogButton.Primary }.Localize(ContentDialog.CloseButtonTextProperty, "Cancel").Localize(ContentDialog.PrimaryButtonTextProperty, "Add").Localize(ContentDialog.TitleProperty, "AddLink");
        ChatLinkAttachment? attachment = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            attachment = ChatAttachments.Link(url.Text);
            args.Cancel = attachment is null;
            if (!args.Cancel) return;
            validation.Text = L.Text("EnterAnHTTPOrHTTPSURLWithoutCredentials");
            validation.Visibility = Visibility.Visible;
            url.Focus(FocusState.Programmatic);
        };
        _settingsDialog = dialog;
        try
        {
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || !CanEditChatAttachments
                || attachment is null || !ReferenceEquals(conversation, _conversation)) return;
            if (_chatAttachments.Count == ChatAttachments.CountLimit) { SetStatus(AttachmentCountError); return; }
            _chatAttachments.Add(attachment);
            SetStatus("");
            UpdateChatAttachmentBadges();
            _prompt.Focus(FocusState.Programmatic);
        }
        finally { _settingsDialog = null; }
    }
}

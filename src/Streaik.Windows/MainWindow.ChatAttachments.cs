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
    private bool _loadingAttachments;
    private bool CanEditChatAttachments => !_closed && CanChangeConnection && !_loadingAttachments;

    private Button BuildChatAttachmentMenu()
    {
        _attachmentMenu = IconButton("Add attachments", Icon.Add);
        var menu = new MenuFlyout();
        var file = new MenuFlyoutItem { Text = "Add file…", Icon = new SymbolIcon(Symbol.OpenFile) };
        var link = new MenuFlyoutItem { Text = "Add link…", Icon = new SymbolIcon(Symbol.Link) };
        file.Click += async (_, _) => await LoadChatFilesAsync(PickChatFilesAsync);
        link.Click += async (_, _) => await AddChatLinkAsync();
        menu.Items.Add(file);
        menu.Items.Add(link);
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
        AutomationProperties.SetName(_attachmentStrip, "Draft attachments");
        return _attachmentStrip;
    }

    private void UpdateChatAttachmentBadges()
    {
        _attachmentBadges.Children.Clear();
        foreach (var item in _chatAttachments)
        {
            var content = AttachmentBadgeContent(item.Name, item is ChatLinkAttachment ? Icon.Link : Icon.Document);
            var dismiss = FluentIconOf(Icon.Dismiss);
            dismiss.FontSize = 12;
            dismiss.VerticalAlignment = VerticalAlignment.Center;
            content.Children.Add(dismiss);
            var badge = new Button { Content = content, CornerRadius = new(12), Padding = new(7, 3, 7, 3) };
            AutomationProperties.SetName(badge, $"Remove {item.Name}");
            ToolTipService.SetToolTip(badge, $"Remove {item.Name}");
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
        RefreshChatControls();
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

    private void RefreshChatAttachmentControls()
    {
        _attachmentMenu.IsEnabled = CanEditChatAttachments;
        foreach (var badge in _attachmentBadges.Children.OfType<Button>()) badge.IsEnabled = CanEditChatAttachments;
    }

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
        var accept = CanEditChatAttachments && _chatAttachments.Count < ChatAttachments.CountLimit;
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

    private async Task LoadChatFilesAsync<T>(Func<Task<IReadOnlyList<T>>> select) where T : IStorageItem
    {
        if (!CanEditChatAttachments) return;
        if (_chatAttachments.Count == ChatAttachments.CountLimit) { SetStatus(AttachmentCountError); return; }
        var conversation = _conversation;
        _loadingAttachments = true;
        RefreshChatControls();
        try
        {
            var items = await select();
            if (!Current() || items.Count == 0) return;
            var files = items.OfType<StorageFile>().ToArray();
            if (files.Length != items.Count) throw new ClientFailure("Attach files, not folders.");
            if (files.Length + _chatAttachments.Count > ChatAttachments.CountLimit) throw new ClientFailure(AttachmentCountError);
            var pending = new List<ChatAttachment>();
            foreach (var file in files)
            {
                var properties = await file.GetBasicPropertiesAsync();
                if (!Current()) return;
                if (properties.Size > ChatAttachments.ByteLimit) throw new ClientFailure("Attach up to 10 MB of files per message.");
                pending.Add(new ChatFileAttachment(file.Name, ChatAttachments.MediaTypeForFile(file.Name, file.ContentType),
                    (long)properties.Size, async token => (await file.OpenReadAsync().AsTask(token)).AsStreamForRead()));
            }
            ChatAttachments.ValidateDraft((ChatAttachment[])[.. _chatAttachments, .. pending]);
            _chatAttachments.AddRange(pending);
            SetStatus("");
            UpdateChatAttachmentBadges();
        }
        catch (Exception error)
        {
            if (Current()) SetStatus(error is ClientFailure ? Problem(error) : "Windows could not add the selected files.");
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
        var url = new TextBox { Header = "URL", PlaceholderText = "https://example.com", MaxLength = 4096 };
        var validation = Caption("");
        validation.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(validation, AutomationLiveSetting.Polite);
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(url);
        body.Children.Add(validation);
        var dialog = new ContentDialog { XamlRoot = root, RequestedTheme = Shell.RequestedTheme, Title = "Add link", Content = body,
            PrimaryButtonText = "Add", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary };
        ChatLinkAttachment? attachment = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            attachment = ChatAttachments.Link(url.Text);
            args.Cancel = attachment is null;
            if (!args.Cancel) return;
            validation.Text = "Enter an HTTP or HTTPS URL without credentials.";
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

    private StackPanel BuildChatAttachmentSettings()
    {
        var panel = SettingsPanel("Attachments");
        var toggle = LabelSwitch("Convert files to text", _preferences.ConvertAttachmentsToText);
        toggle.Toggled += (_, _) =>
        {
            _preferences.ConvertAttachmentsToText = toggle.IsOn;
            SavePreferences();
        };
        panel.Children.Add(toggle);
        return panel;
    }

}

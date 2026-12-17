using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using Streaik.Vercel.Models;
using Windows.System;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private bool _openingReplyAttachment;

    private static IEnumerable<UIMessage> ReplyRounds(ReplyView view)
    {
        var rounds = new Stack<UIMessage>();
        for (ReplyView? current = view; current is not null; current = current.PreviousRound)
            if (current.Message is { } message) rounds.Push(message);
        return rounds;
    }

    private Button ReplyAttachmentButton(ReplyView view)
    {
        var menu = new MenuFlyout();
        menu.Opening += (_, _) =>
        {
            menu.Items.Clear();
            foreach (var file in view.Files)
            {
                var save = file.WriteContent is not null;
                var item = new MenuFlyoutItem { Text = file.Name, Icon = FluentIconOf(save ? Icon.ArrowDownload : Icon.Link) };
                item.Localize(AutomationProperties.NameProperty, save ? "SaveDocumentAs" : "OpenDocument", file.Name);
                item.Click += async (_, _) => await OpenReplyAttachmentAsync(view, file);
                menu.Items.Add(item);
            }
        };
        var button = IconButton(L.Ref("Attachments"), Icon.Attach);
        button.Name = "ReplyAttachments";
        button.Flyout = menu;
        button.Width = 36;
        button.Height = 32;
        button.Visibility = Visibility.Collapsed;
        return button;
    }

    private async Task OpenReplyAttachmentAsync(ReplyView view, LibraryDocument file)
    {
        bool Current() => !_closed && _replyViews.Contains(view);
        if (_openingReplyAttachment || !Current() || !view.Files.Contains(file)) return;
        var token = _lifetime.Token;
        _openingReplyAttachment = true;
        try
        {
            if (file.Link is { } link)
            {
                if (!await Launcher.LaunchUriAsync(link)) throw new IOException();
            }
            else await SaveDocumentCopyAsync(file, Current, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException
            or System.Runtime.InteropServices.COMException)
        {
            if (Current()) SetStatus(L.Ref("CouldNotOpenAttachment"));
        }
        finally { _openingReplyAttachment = false; }
    }
}

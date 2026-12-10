using Microsoft.UI.Xaml.Controls;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private static MenuFlyout BuildComposerAttachmentFlyout(Func<Task> addFile, Func<Task> addLink,
        Func<Task>? showModelContext = null, Func<bool>? canAddFile = null)
    {
        var menu = new MenuFlyout();
        var file = AddItem(L.Text("File"), Icon.Document, addFile);
        if (canAddFile is not null) menu.Opening += (_, _) => file.IsEnabled = canAddFile();
        AddItem(L.Text("AddLink"), Icon.Link, addLink);
        if (showModelContext is not null) AddItem(L.Text("ModelContext"), ModelContextIcon, showModelContext);
        return menu;

        MenuFlyoutItem AddItem(string label, Icon icon, Func<Task> action)
        {
            var item = new MenuFlyoutItem { Text = label, Icon = FluentIconOf(icon) };
            item.Click += async (_, _) => await action();
            menu.Items.Add(item);
            return item;
        }
    }
}

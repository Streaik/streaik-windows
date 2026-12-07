using Microsoft.UI.Xaml.Controls;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private static MenuFlyout BuildComposerAttachmentFlyout(Func<Task> addFile, Func<Task> addLink, Func<Task>? showModelContext = null)
    {
        var menu = new MenuFlyout();
        AddItem(L.Text("File"), Icon.Document, addFile);
        AddItem(L.Text("AddLink"), Icon.Link, addLink);
        if (showModelContext is not null) AddItem(L.Text("ModelContext"), Icon.Wrench, showModelContext);
        return menu;

        void AddItem(string label, Icon icon, Func<Task> action)
        {
            var item = new MenuFlyoutItem { Text = label, Icon = FluentIconOf(icon) };
            item.Click += async (_, _) => await action();
            menu.Items.Add(item);
        }
    }
}

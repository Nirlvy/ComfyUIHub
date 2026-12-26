using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace Hub;

public partial class MainWindow
{
    private string? globalTaskId;

    internal void UpdateQueueCount(int count)
    {
        QueueNav.Content = count > 0 ? $"下载中心  ({count})" : "下载中心";
        if (current == QueueNav) PageTitle.Text = QueueNav.Content.ToString();
    }

    internal void ShowGlobalTask(string? id, string summary)
    {
        globalTaskId = id;
        if (WorkspaceView is { } page && Home != null)
        {
            bool first = page.Item == null && page.InstallingName != null;
            Browse.IsEnabled = !first;
            if (page.Item == null && (Home.InstallProgress.Visibility == Visibility.Visible) != first)
                Home.ShowFirstInstall(page.InstallingName);
        }
        if (GlobalTaskLabel.Text == summary) return;
        GlobalTaskLabel.Text = summary;
        AutomationProperties.SetName(GlobalTaskButton, $"打开下载中心，{summary}");
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (!e.Handled && !e.IsRepeat) e.Handled = GlobalTaskShortcut(e.Key, Keyboard.Modifiers);
    }

    private bool GlobalTaskShortcut(Key key, ModifierKeys modifiers)
    {
        if (key != Key.J || modifiers != ModifierKeys.Control || !GlobalTaskButton.IsEnabled) return false;
        ReturnToTask();
        return true;
    }

    private void OpenGlobalTask(object sender, RoutedEventArgs e) => ReturnToTask();

    internal void ReturnToTask()
    {
        if (!Shell.IsEnabled || !QueueNav.IsEnabled) return;
        var id = globalTaskId;
        GoTo(QueueNav);
        var list = WorkspaceView.Tasks;
        var target = list.Items.OfType<QueueEntry>().FirstOrDefault(row => row.Id == id);
        if (target == null)
        {
            WorkspaceView.QueueNew.Focus();
            return;
        }
        list.SelectedItem = target;
        WorkspaceView.DisplayTaskLog(true);
        list.ScrollIntoView(target);
        list.UpdateLayout();
        if (list.ItemContainerGenerator.ContainerFromItem(target) is ListBoxItem item) item.Focus();
        else list.Focus();
    }
}

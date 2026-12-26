using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace Hub;

public partial class MainWindow
{
    private string? globalTaskId;

    internal void ShowGlobalTask(string? id, string summary)
    {
        globalTaskId = id;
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

    private void ReturnToTask()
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
        list.ScrollIntoView(target);
        list.UpdateLayout();
        if (list.ItemContainerGenerator.ContainerFromItem(target) is ListBoxItem item) item.Focus();
        else list.Focus();
    }
}

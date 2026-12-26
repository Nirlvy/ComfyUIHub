#if DEBUG
using System.IO;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace Hub;

public partial class WorkspacePage
{
    internal bool WaitingForCache => readingCache;

    internal (QueueEntry Task, Action<Transfer> Progress) SimulateTransfer(QueueEntry? retry = null)
    {
        if (queue == null) throw new InvalidOperationException("Missing synthetic queue");
        if (retry == null)
        {
            var request = new WorkspaceRequest(Library, "install", Name: "日常创作", Device: "cpu");
            queue.Add(request with { Name = "备用工作区" }, "安装  ·  备用工作区", "等待当前任务完成", false);
            retry = queue.Add(request, "安装  ·  日常创作", "CPU   ·   Python 3.13", false);
        }
        else EndJob(false);
        history.Start();
        runningTask = retry;
        queue.Set(retry, "处理中");
        Running = true;
        RenderQueue();
        var attempt = BeginJob(retry.Request, "安装完成");
        return (retry, ProgressFor(attempt) ?? throw new InvalidOperationException("Missing progress callback"));
    }

    internal void SimulateTaskFailure()
    {
        EndJob(false);
        var row = runningTask ?? throw new InvalidOperationException("No active task");
        history.Add("失败");
        queue!.Set(row, "失败", "下载中断，请检查镜像设置后重试。", history.Snapshot());
        runningTask = null;
        failedJob = row.Id;
        Running = false;
        RenderQueue(row.Id);
    }
}

public partial class MainWindow
{
    private async Task GlobalTasksSmoke(Func<string, Task> capture)
    {
        var root = Directory.CreateDirectory(Path.GetFullPath("build/checks/tasks-" + Guid.NewGuid().ToString("N")));
        var page = WorkspaceView;
        try
        {
            Width = 940;
            Height = 620;
            await LoadLibrary(root.FullName);
            await page.Detection;
            void Click() => GlobalTaskButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, GlobalTaskButton));
            Click();
            await capture("global-task-empty");
            Require(GlobalTaskButton.IsVisible && page.QueueBlank.IsVisible && page.Tasks.Items.Count == 0,
                "Empty download center");
            var point = GlobalTaskButton.TranslatePoint(new Point(GlobalTaskButton.ActualWidth / 2,
                GlobalTaskButton.ActualHeight / 2), this);
            Require(InputHitTest(point) is DependencyObject hit && (hit == GlobalTaskButton || GlobalTaskButton.IsAncestorOf(hit))
                && GlobalTaskButton.Focusable, "Title bar intercepts task button");
            GoTo(HomeNav);
            var (row, stale) = page.SimulateTransfer();
            var (_, progress) = page.SimulateTransfer(row);
            const int mb = 1024 * 1024;
            var sample = new Transfer("下载中", "torch.whl", "镜像", 2 * mb, 10 * mb, 4, 12, 2 * mb, 2 * mb);
            progress(sample with { Stage = "SECRET", Item = root.FullName, Source = "TOKEN_SENTINEL" });
            Require(!GlobalTaskLabel.Text.Contains("SECRET") && !GlobalTaskLabel.Text.Contains("TOKEN_SENTINEL") &&
                !GlobalTaskLabel.Text.Contains(root.FullName), "Untrusted transfer data in title bar");
            progress(sample);
            progress(sample with { Offset = 3 * mb });
            stale(sample with { Stage = "重试", Speed = mb });
            Require(GlobalTaskLabel.Text.Contains("下载中") && GlobalTaskLabel.Text.Contains(Package.FormatSize(2 * mb) + "/s")
                && page.Stage.Text.Contains("torch.whl"), "Missing speed or stale retry update");
            Require(Home.InstallProgress.IsVisible && Home.Title.Text.Contains("日常创作") &&
                !Browse.IsEnabled && page.QueueStats.Text.Contains("1 处理中"), "Missing in-progress first workspace");
            await capture("global-task-home");
            Home.InstallProgress.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Require(current == QueueNav && page.LogPanel.IsVisible && (page.Tasks.SelectedItem as QueueEntry)?.Id == row.Id,
                "First install status did not return to its log");
            GoTo(HomeNav);
            Require(!GlobalTaskShortcut(Key.J, ModifierKeys.None) && GlobalTaskShortcut(Key.J, ModifierKeys.Control),
                "Shortcut did not match Ctrl+J");
            Require(current == QueueNav && (page.Tasks.SelectedItem as QueueEntry)?.Id == row.Id &&
                page.Job.IsVisible && page.JobDetails.Text.Contains("/s"), "Shortcut lost active task");
            Require(page.LogPanel.IsVisible && page.LogLines.Text.Split("torch.whl").Length == 2 &&
                !page.LogLines.Text.Contains("TOKEN_SENTINEL") && !page.LogLines.Text.Contains("SECRET") &&
                !page.LogLines.Text.Contains("重试") && !page.LogLines.Text.Contains(root.FullName), "Repeated or unrelated progress");
            await capture("global-task-narrow");
            Require(page.Tasks.ActualHeight > 32, "Narrow queue list collapsed");
            page.Tasks.SelectedItem = page.Tasks.Items.OfType<QueueEntry>().Single(e => e.Id != row.Id);
            Require(!page.LogLines.Text.Contains("torch.whl") && page.LogLines.Text.Contains("开始任务后"), "Log crossed tasks");
            GoTo(SettingsNav);
            progress(sample with { Stage = "验证运行时", Speed = 0 });
            Require(GlobalTaskLabel.Text.Contains("验证运行时") && !GlobalTaskLabel.Text.Contains("/s"), "Stale speed");
            Click();
            Require((page.Tasks.SelectedItem as QueueEntry)?.Id == row.Id, "Selected wrong job after tab change");
            page.SimulateTaskFailure();
            progress(sample);
            GoTo(HomeNav);
            Require(GlobalTaskLabel.Text.Contains("失败") && !GlobalTaskLabel.Text.Contains("/s"), "Lost task error");
            Width = 1250;
            Height = 820;
            Click();
            Require(page.TaskInfo.Text.Contains("下载中断") && (page.Tasks.SelectedItem as QueueEntry)?.Id == row.Id,
                "Wrong error after navigation");
            await capture("global-task-failure");
            var disk = new QueueStore(root.FullName);
            disk.Read(page.CurrentCatalog);
            Require(disk.Entries.Single(e => e.Id == row.Id).Steps is { } steps &&
                steps.Any(l => l.Contains("验证运行时")) && steps.Last().EndsWith("失败"), "No saved task history");
            Require(disk.Entries.Count == 2 && disk.Entries.Single(e => e.Id == row.Id).Status == "失败",
                "Title action started another task");
        }
        finally
        {
            if (page.Running) page.SimulateTaskFailure();
            while (page.WaitingForCache) await Task.Delay(30);
            if (root.Parent?.FullName == Path.GetFullPath("build/checks") && root.Name.StartsWith("tasks-"))
                root.Delete(true);
        }
    }
}
#endif

using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace Hub;

public partial class WorkspacePage
{
    private QueueStore? queue;
    private QueueEntry? runningTask;
    private bool draining, stopAfter, closing, readingCache;
    private string? failedJob;
    private QueueEntry? SelectedTask => Tasks.SelectedItem as QueueEntry;
    private int cacheCount;

    private void OpenQueue()
    {
        try
        {
            var value = new QueueStore(parent!);
            value.Read(catalog);
            queue = value;
            RenderQueue();
        }
        catch (Exception ex)
        {
            queue = null;
            if (Window.GetWindow(this) is MainWindow owner) owner.ShowGlobalTask(null, "任务记录读取失败");
            Message("无法载入任务记录。" + ex.Message, true);
        }
    }

    internal string? InstallingName => runningTask?.Request is { Action: "install" } installing ? installing.Name : null;
    internal bool CanSuspend => runningTask != null && control != null;
    internal bool ClosingAfterStop => closing;

    internal void StopForExit()
    {
        if (cancelling || Signal("cancel"))
        {
            closing = cancelling = stopAfter = true;
            Cancel.IsEnabled = Pause.IsEnabled = false;
            Stage.Text = "正在保留下载进度，当前步骤结束后将关闭应用…";
            UpdateTaskHeader();
        }
    }

    internal void RenderQueue(string? select = null)
    {
        if (queue == null) return;
        var entries = queue.Entries;
        int waiting = entries.Count(x => x.Status == "等待中");
        int pending = entries.Count(x => x.Status is "待恢复" or "失败");
        int done = entries.Count(x => x.Status == "已完成");
        int active = entries.Count(x => x.Status == "处理中");
        QueueStats.Text = (active > 0 ? $"{active} 处理中   ·   " : "") +
            $"{waiting} 等待   ·   {pending} 待处理   ·   {done} 已完成";
        QueueHint.Text = draining ? (stopAfter ? "当前任务结束后暂停队列" : "任务依次执行，每个任务最多同时下载 4 个文件。")
            : "选择待恢复或失败的任务可继续。重试会使用最新网络设置。";
        var number = waiting + pending + active;
        if (Window.GetWindow(this) is MainWindow owner)
            owner.UpdateQueueCount(number);
        select ??= SelectedTask?.Id;
        Tasks.ItemsSource = entries.OrderBy(x => x.Status switch
        {
            "处理中" => 0, "等待中" => 1, "待恢复" => 2, "失败" => 3, _ => 4
        }).ThenByDescending(x => x.Status == "等待中" ? "" : x.Updated).ToArray();
        Tasks.SelectedItem = entries.FirstOrDefault(x => x.Id == select);
        if (Tasks.SelectedItem == null && entries.Count > 0) Tasks.SelectedIndex = 0;
        QueueBlank.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        bool interrupted = entries.Any(x => x.Status == "待恢复");
        StartList.Content = interrupted ? "继续队列" : "开始队列";
        StartList.IsEnabled = (waiting > 0 || interrupted) && !Running && !draining && !Checking;
        StopList.IsEnabled = draining && !stopAfter;
        QueueNew.IsEnabled = !closing;
        ClearList.IsEnabled = done > 0;
        PurgeCache.IsEnabled = !Running && !Checking && !draining && cacheCount > 0 && !readingCache;
        UpdateActions();
    }

    private void TaskPicked(object sender, SelectionChangedEventArgs e) => UpdateActions();
    private void UpdateActions()
    {
        if (RunTask == null) return;
        var row = SelectedTask;
        RunTask.IsEnabled = row?.CanRun == true && !Running && !draining && !Checking;
        RunTask.Content = row?.Status switch { "失败" or "已取消" => "重试任务", "等待中" => "开始此项", _ => "继续任务" };
        Prioritize.IsEnabled = row?.Status == "等待中";
        RemoveTask.IsEnabled = row != null && row.Status != "处理中";
        TaskInfo.Text = row == null ? "" : row.Detail + (row.Message == "" ? "" : "\n" + row.Message);
        TaskInfo.ToolTip = TaskInfo.Text;
        ShowTaskLog.IsEnabled = row != null;
        if (queue?.Entries.Count == 0) DisplayTaskLog(false);
        else ShowSteps();
        UpdateTaskHeader();
    }

    private void SizeTaskLog(object sender, SizeChangedEventArgs e)
    {
        // Keep the selected task and its actions visible in a 940 × 620 window.
        LogLines.Height = Math.Clamp(e.NewSize.Height - 295, 94, 288);
    }

    private void ToggleTaskLog(object sender, RoutedEventArgs e) =>
        DisplayTaskLog(LogPanel.Visibility != Visibility.Visible);

    internal void DisplayTaskLog(bool open)
    {
        LogPanel.Visibility = When(open);
        CachePanel.Visibility = QueueSummary.Visibility = When(!open);
        ShowTaskLog.Content = open ? "收起日志" : "查看日志";
        ShowSteps();
    }

    private void ShowSteps()
    {
        if (LogPanel.Visibility != Visibility.Visible || SelectedTask is not { } row) return;
        var lines = row.Id == runningTask?.Id ? history.Snapshot() : row.Steps;
        LogTitle.Text = $"任务日志   ·   {row.Title}";
        LogTitle.ToolTip = LogTitle.Text;
        var offset = LogLines.VerticalOffset;
        bool follow = offset < 1 || LogLines.Tag as string != row.Id;
        LogLines.Tag = row.Id;
        LogLines.Text = lines is { Length: > 0 } ? string.Join(Environment.NewLine, lines.Reverse()) :
            row.Status == "等待中" ? "开始任务后将显示安装步骤。" : "这项任务暂无过程记录。";
        if (follow) LogLines.ScrollToHome();
        else LogLines.ScrollToVerticalOffset(offset);
    }

    private void UpdateTaskHeader()
    {
        if (queue == null || Window.GetWindow(this) is not MainWindow owner) return;
        var task = runningTask ?? SelectedTask;
        if (task == null)
        {
            owner.ShowGlobalTask(null, "下载任务");
            return;
        }
        // Never promote free-form task titles, source addresses, filenames or errors to the title bar.
        string kind = task.Request.Action switch
        {
            "install" => "安装环境",
            "core-add" => "下载本体",
            "package-add" => "下载包",
            "trial" => "副本试装",
            "flow-apply" or "flow-copy" => "补齐工作流依赖",
            "restore" => "恢复快照",
            "create" or "clone" => "创建工作区",
            _ => "下载任务"
        };
        string phase = runningTask != null ? cancelling ? "正在取消" : paused ? "已暂停" : progressLabel :
            task.Status is "失败" or "已取消" or "已完成" or "待恢复" or "等待中" ? task.Status : "待核对";
        owner.ShowGlobalTask(task.Id, $"{kind}  ·  {phase}");
    }

    private (string, string) DescribeJob(WorkspaceRequest r)
    {
        string workspace = catalog.Workspaces.FirstOrDefault(w => w.Id == r.Workspace)?.Name ?? "";
        string group = catalog.Groups.FirstOrDefault(g => g.Id == r.Group)?.Label ?? "";
        string plugins = r.Plan == null ? "无" : PluginNames(r.Plan);
        return r.Action switch
        {
            "install" => ($"安装  ·  {r.Name}", $"Python {r.Python}   ·   PyTorch {r.Torch}   ·   {HardwareReport.Label(r.Device!)}   ·   插件 {plugins}"),
            "create" => ($"新建工作区  ·  {r.Name}", $"{group}   ·   插件 {plugins}"),
            "clone" => ($"复制工作区  ·  {r.Name}", $"来自 {workspace}，独立的插件、依赖和工作流"),
            "trial" => ($"副本试装  ·  {r.Name}", $"来自 {workspace}，安装后启动临时服务验证节点和选项"),
            "flow-apply" => ($"补齐工作流依赖  ·  {workspace}", "先保存快照，安装后待启动验证"),
            "flow-copy" => ($"补齐工作流依赖  ·  {r.Name}", $"来自 {workspace}，副本安装后待启动验证"),
            "restore" => ($"恢复快照  ·  {workspace}", r.Name ?? "恢复为独立的新版本"),
            "plugins" => ($"安装插件  ·  {workspace}", plugins),
            "package-apply" => ($"Python 包  ·  {workspace}", r.Name ?? "应用已确认的包变更"),
            "package-add" => ($"下载 Python 包  ·  {r.Name}", $"按「{workspace}」的运行环境解析，仅保存到资源仓库"),
            "core-add" => ($"下载本体  ·  {r.Ref}", "保存到资源仓库，保留工作区当前选择"),
            "plugin-add" => ($"下载插件  ·  {r.Component}", r.Repo + "   " + r.Ref),
            "switch" => ($"切换运行环境  ·  {workspace}", group),
            _ => ($"版本变更  ·  {workspace}", r.Name ?? "已确认的工作区变更")
        };
    }

    internal async Task<bool> Submit(WorkspaceRequest request, string success, bool onlyQueue)
    {
        try
        {
            if (queue == null || closing) throw new InvalidOperationException("队列尚未就绪，请刷新后重试。");
            SaveSettings();
            var (title, detail) = DescribeJob(request);
            if (request.Action == "install" && queue.Entries.Any(x =>
                x.Status is "处理中" or "等待中" or "待恢复" && x.Request.Action == "install" &&
                string.Equals(x.Request.Name, request.Name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("已有同名安装任务，请在下载中心继续或移除旧记录。");
            if (request.Action is "change" or "package-apply" && queue.Entries.Any(x =>
                x.Status is "处理中" or "等待中" or "待恢复" && x.Request.Action is "change" or "package-apply" &&
                x.Request.Workspace == request.Workspace && x.Request.Expected == request.Expected))
                throw new InvalidDataException("此工作区已有待应用的版本变更，请先在下载中心处理，再预览下一项。");
            bool start = !onlyQueue && !Running && !draining && !Checking;
            var row = queue.Add(request, title, detail, start);
            RenderQueue(row.Id);
            if (request.Action == "install" && Window.GetWindow(this) is MainWindow owner)
            {
                owner.GoTo(owner.QueueNav);
                DisplayTaskLog(start);
                Tasks.ScrollIntoView(Tasks.SelectedItem);
            }
            if (start) return await Drain(row, false, success);
            Message($"已加入下载中心。{title}");
            return true;
        }
        catch (Exception ex) { Message(ex.Message, true); return false; }
    }

    private async Task<bool> Drain(QueueEntry first, bool runAll, string success = "任务完成，工作区已更新。")
    {
        if (queue == null || draining || Running || Checking || !first.CanRun) return false;
        draining = true;
        stopAfter = false;
        try
        {
            QueueEntry? row = first;
            while (row != null)
            {
                queue.Set(row, "处理中", steps: []);
                history.Start();
                runningTask = row;
                RenderQueue(row.Id);
                bool ok = await Execute(row.Request, success);
                var status = ok ? "已完成" : closing ? "待恢复" : cancelling ? "已取消" : "失败";
                history.Add(status);
                queue.Set(row, status, ok ? "" : State.Text, history.Snapshot());
                failedJob = ok ? null : row.Id;
                if (!ok || !runAll || stopAfter) return ok;
                row = queue.Entries.FirstOrDefault(x => x.Status == "等待中");
                success = "任务完成，工作区已更新。";
            }
            return true;
        }
        catch (Exception ex) { Message("任务列表保存失败。" + ex.Message, true); return false; }
        finally
        {
            string? finished = runningTask?.Id;
            runningTask = null;
            draining = false;
            RenderQueue(finished);
            Render();
            if (closing) Owner.Close();
            else if (QueuePage.IsVisible) await CacheUsage();
        }
    }

    private async void RunWaiting(object sender, RoutedEventArgs e)
    {
        if (queue == null || Running || Checking || draining) return;
        int count = queue.Entries.Count(x => x.Status == "待恢复");
        if (count > 0)
        {
            if (!Confirm($"继续上次未完成的 {count} 项任务和等待中的任务？将使用当前网络设置，依次验证并恢复。")) return;
            EditQueue(rows => rows.Select(x => x.Status == "待恢复" ? x with { Status = "等待中", Message = "" } : x));
        }
        if (queue.Entries.FirstOrDefault(x => x.Status == "等待中") is { } row) await Drain(row, true);
    }

    private void StopAfter(object sender, RoutedEventArgs e)
    {
        stopAfter = true;
        RenderQueue();
    }

    private async void RunSelected(object sender, RoutedEventArgs e)
    {
        if (SelectedTask is not { CanRun: true } row) return;
        if (row.Status != "等待中" && !Confirm($"继续「{row.Title}」？\n{row.Detail}\n将复用已校验的下载文件。")) return;
        DisplayTaskLog(true);
        await Drain(row, false);
    }

    private void EditQueue(Func<List<QueueEntry>, IEnumerable<QueueEntry>> change)
    {
        try
        {
            if (queue == null) return;
            queue.Save(change(queue.Entries));
            if (!queue.Entries.Any(x => x.Id == failedJob)) Retry.Visibility = Visibility.Collapsed;
            RenderQueue();
        }
        catch (Exception ex) { Message(ex.Message, true); }
    }
    private void MoveFirst(object sender, RoutedEventArgs e)
    {
        if (SelectedTask is { Status: "等待中" } row)
            EditQueue(rows => rows.Where(x => x.Id != row.Id).Prepend(row));
    }
    private void RemoveSelected(object sender, RoutedEventArgs e)
    {
        if (SelectedTask is { } row && row.Status != "处理中")
            EditQueue(rows => rows.Where(x => x.Id != row.Id));
    }
    private void ForgetDone(object sender, RoutedEventArgs e) =>
        EditQueue(rows => rows.Where(x => x.Status != "已完成"));

    private async Task CacheUsage(bool clear = false)
    {
        if (parent == null || readingCache) return;
        readingCache = true;
        PurgeCache.IsEnabled = false;
        try
        {
            if (clear)
            {
                if (Running || Checking || draining || MessageBox.Show(Owner,
                    "清理工具包下载缓存，包括未完成文件？继续安装时可能需要重新下载。已安装的环境和快照将保留。",
                    "清理下载缓存", MessageBoxButton.OKCancel, MessageBoxImage.Warning,
                    MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
                var removed = (await Ipc.Work(new(parent, "clear-cache"))).Result!.Cache!;
                Message($"已清理 {removed.Files} 个文件，释放 {Package.FormatSize(removed.Size)}。");
            }
            var info = (await Ipc.Work(new(parent, "cache"))).Result!.Cache!;
            cacheCount = info.Files;
            CacheStats.Text = $"{info.Files} 个文件   ·   {Package.FormatSize(info.Size)}   ·   {info.Partial} 个下载未完成";
        }
        catch (Exception ex) { CacheStats.Text = ex.Message; }
        finally
        {
            readingCache = false;
            PurgeCache.IsEnabled = !Running && !Checking && !draining && cacheCount > 0;
        }
    }
    private async void ClearCache(object sender, RoutedEventArgs e) => await CacheUsage(true);
    private async void RefreshCache(object sender, RoutedEventArgs e) => await CacheUsage();
}

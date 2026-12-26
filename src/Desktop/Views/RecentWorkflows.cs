using System.Diagnostics;
using System.IO;
using System.Windows;

namespace Hub;

public partial class HomePage
{
    private sealed record RecentFile(string Path, string Name, string Summary, string Status, bool Attention, string Activity)
    {
        public override string ToString() => $"{Name}，{Activity}，{Status}";
        public string Tint => Attention ? "#FFF1DA" : "#E2F0FF";
        public string Accent => Attention ? "#944D00" : "#075BA6";
    }

    private CancellationTokenSource? reading;
    private string? recentRevision;
    internal Task Reading { get; private set; } = Task.CompletedTask;

    private void ShowRecentGuide(WorkspaceItem item)
    {
        bool ready = WindowHost.Run.Ready && WindowHost.Run.Matches(item);
        RecentGuide.Text = (ready ? "若有模板窗口，先关闭。" : "启动此区后，") +
            "在网页左栏「工作流 / Workflows」按路径选择，或定位文件后拖到画布。";
        RecentGuide.Visibility = Recent.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ClearRecent()
    {
        reading?.Cancel();
        Recent.ItemsSource = null;
        RecentGuide.Visibility = Visibility.Collapsed;
        WorkflowCount.Text = "工作流";
        RecentHint.Text = "正在读取工作流目录…";
        RecentHint.Visibility = Visibility.Visible;
    }

    internal void ReloadRecent()
    {
        if (Window.GetWindow(this) is not MainWindow window || window.WorkspaceView?.Item is not { } item) return;
        if (recentRevision != item.Current) ClearRecent();
        else reading?.Cancel();
        recentRevision = item.Current;
        var viewed = window.WorkspaceView.Recents.ViewedIn(item.Id);
        reading = new CancellationTokenSource();
        Reading = ReadRecent(item, viewed, window.PluginsFor(item), reading);
    }

    private async Task ReadRecent(WorkspaceItem item, ResumeHistory.View? viewed, Plugin[]? inventory, CancellationTokenSource source)
    {
        var token = source.Token;
        try
        {
            var (total, files) = await Task.Run(() =>
            {
                string folder = Path.Combine(item.Active.Path, "ComfyUI", "user", "default", "workflows");
                var result = new List<RecentFile>();
                if (!Directory.Exists(folder)) return (0, result);
                var paths = Directory.EnumerateFiles(Scanner.CheckedPath(folder), "*.json", new EnumerationOptions
                {
                    RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint
                }).Select(p => { token.ThrowIfCancellationRequested(); return new FileInfo(p); })
                  .OrderByDescending(f => f.LastWriteTimeUtc).ThenBy(f => f.FullName).ToArray();
                // Only use files enumerated within this revision. History stores relative names, never file targets.
                var previous = viewed == null ? null : paths.FirstOrDefault(f =>
                    string.Equals(Path.GetRelativePath(folder, f.FullName), viewed.RelativePath, StringComparison.OrdinalIgnoreCase));
                var visible = paths.Take(2);
                if (previous != null) visible = visible.Prepend(previous).Distinct();
                foreach (var file in visible)
                {
                    token.ThrowIfCancellationRequested();
                    string label = Path.GetRelativePath(folder, file.FullName);
                    string activity = (file == previous ? $"上次在 Hub 查看 {viewed!.At.LocalDateTime:MM-dd HH:mm}    ·    " : "") +
                        $"修改于 {file.LastWriteTime:MM-dd HH:mm}";
                    try
                    {
                        var graph = WorkflowGraph.Parse(WorkflowFile.Read(file.FullName), token);
                        var report = WorkflowCheck.Analyze(graph, item, null, inventory);
                        var count = report.Findings.Length;
                        string status = count > 0 ? $"{count} 项待核对" : $"{report.Total} 个节点";
                        result.Add(new(file.FullName, label, $"{report.Total} 个节点、{report.Subgraphs} 个子图", status, count > 0, activity));
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        result.Add(new(file.FullName, label, "请进入工作流页面查看原因", "读取失败", true, activity));
                    }
                }
                return (paths.Length, result);
            }, token);
            if (token.IsCancellationRequested || revision != item.Current) return;
            bool hasViewed = files.Any(f => string.Equals(f.Name, viewed?.RelativePath, StringComparison.OrdinalIgnoreCase));
            string heading = hasViewed ? "接着上次做" : total == 0 ? "工作流" : "最近修改";
            WorkflowCount.Text = $"{heading}   ·   {item.Name}";
            ManageRecent.Content = $"全部工作流 ({total})";
            // Activation and inventory can finish between focus and the button click.
            // Keep the existing controls when the same rows are still on screen.
            if (Recent.ItemsSource is not IEnumerable<RecentFile> visible || !visible.SequenceEqual(files))
                Recent.ItemsSource = files;
            ShowRecentGuide(item);
            RecentHint.Visibility = files.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            RecentHint.Text = "当前工作区还没有工作流。点「全部工作流」导入 JSON，或在 ComfyUI 中保存工作流。";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested) RecentHint.Text = "无法读取工作流目录。" + ex.Message;
        }
        finally
        {
            if (reading == source) reading = null;
            source.Dispose();
        }
    }

    private void OpenRecent(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: RecentFile flow } && Host.Item?.Current == revision && Recent.Items.Contains(flow))
            WindowHost.OpenWorkflow(flow.Path);
    }

    private void LocateRecent(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: RecentFile flow } ||
            Host.Item?.Current != revision || !Recent.Items.Contains(flow)) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe")
                { UseShellExecute = false, ArgumentList = { "/select,", Scanner.CheckedPath(flow.Path) } });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
        { RecentGuide.Text = "无法定位该文件，请点刷新核对列表。"; }
    }

    private void RefreshRecent(object sender, RoutedEventArgs e) => ReloadRecent();
}

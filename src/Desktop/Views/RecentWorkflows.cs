using System.IO;
using System.Windows;

namespace Hub;

public partial class HomePage
{
    private sealed record RecentFile(string Path, string Name, string Summary, string Status, bool Attention)
    {
        public string Tint => Attention ? "#FFF1DA" : "#E2F0FF";
        public string Accent => Attention ? "#944D00" : "#075BA6";
    }

    private CancellationTokenSource? reading;
    internal Task Reading { get; private set; } = Task.CompletedTask;

    private void ClearRecent()
    {
        reading?.Cancel();
        Recent.ItemsSource = null;
        WorkflowCount.Text = "工作流";
        RecentHint.Text = "正在读取工作流目录…";
        RecentHint.Visibility = Visibility.Visible;
    }

    internal void ReloadRecent()
    {
        ClearRecent();
        if (Window.GetWindow(this) is not MainWindow window || window.WorkspaceView?.Item is not { } item) return;
        reading = new CancellationTokenSource();
        Reading = ReadRecent(item, reading);
    }

    private async Task ReadRecent(WorkspaceItem item, CancellationTokenSource source)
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
                  .OrderByDescending(f => f.LastWriteTimeUtc).ToArray();
                foreach (var file in paths.Take(2))
                {
                    token.ThrowIfCancellationRequested();
                    string label = Path.GetRelativePath(folder, file.FullName);
                    try
                    {
                        var graph = WorkflowGraph.Parse(WorkflowFile.Read(file.FullName), token);
                        var report = WorkflowCheck.Analyze(graph, item, null);
                        var count = report.Findings.Length;
                        string status = count > 0 ? $"{count} 项待核对" : "启动后核对";
                        result.Add(new(file.FullName, label, $"{report.Total} 个节点、{report.Subgraphs} 个子图", status, count > 0));
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        result.Add(new(file.FullName, label, "请进入工作流页面查看原因", "读取失败", true));
                    }
                }
                return (paths.Length, result);
            }, token);
            if (token.IsCancellationRequested || revision != item.Current) return;
            WorkflowCount.Text = $"工作流   {total}";
            Recent.ItemsSource = files;
            RecentHint.Visibility = files.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            RecentHint.Text = "当前工作区还没有工作流。点击「管理工作流」导入 JSON 文件。";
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
        if (sender is FrameworkElement { DataContext: RecentFile flow } && Host.Item?.Current == revision)
            WindowHost.OpenWorkflow(flow.Path);
    }
}

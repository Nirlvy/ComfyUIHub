using Microsoft.Win32;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;

namespace Hub;

public partial class WorkflowPanel : UserControl
{
    private record Row(string Path, string Name, string Size, string Modified);
    private WorkspacePage? host;
    private WorkspaceItem? selected;

    private CancellationTokenSource? evaluating;
    private Uri? currentEndpoint;
    private NodeRegistry? registry;
    private bool refreshing;
    internal Task Checking { get; private set; } = Task.CompletedTask;
    internal WorkflowReport? Report { get; private set; }

    public static readonly DependencyProperty RowHeightProperty = DependencyProperty.Register(nameof(RowHeight),
        typeof(double), typeof(WorkflowPanel), new PropertyMetadata(68d));
    public double RowHeight { get => (double)GetValue(RowHeightProperty); set => SetValue(RowHeightProperty, value); }
    public WorkflowPanel()
    {
        InitializeComponent();
        SizeChanged += (_, _) =>
        {
            RowHeight = ActualHeight < 460 ? 51 : 68;
            Art.MaxHeight = ActualHeight < 460 ? 55 : 116;
        };
    }

    private MainWindow Owner => (MainWindow)Window.GetWindow(this);
    private string Workflows => new WorkspaceFiles(host!.Library, selected!).Folder("workflows");
    private bool Editable => host != null && selected != null && host.Item?.Current == selected.Current &&
        !host.Running && !host.Checking && !host.IsServing(selected.Id);

    internal void Read(WorkspacePage source, string? prefer = null, bool explicitOpen = false)
    {
        if (selected?.Current == source.Item?.Current && Grid.SelectedItem is Row previous) prefer ??= previous.Path;
        Leave();
        host = source;
        selected = source.Item;
        refreshing = true;
        Grid.ItemsSource = null;
        try
        {
            if (selected == null) return;
            var folder = Workflows;
            var files = Directory.EnumerateFiles(folder, "*.json", new EnumerationOptions
            {
                AttributesToSkip = FileAttributes.ReparsePoint, RecurseSubdirectories = true, IgnoreInaccessible = false
            }).Select(x => new FileInfo(x)).OrderByDescending(f => f.LastWriteTime)
              .Select(f => new Row(f.FullName, Path.GetRelativePath(folder, f.FullName), Package.FormatSize(f.Length),
                  f.LastWriteTime.ToString("yyyy-MM-dd HH:mm"))).ToArray();
            Grid.ItemsSource = files;
            Grid.SelectedItem = files.FirstOrDefault(x => x.Path == prefer) ?? files.FirstOrDefault();
            Grid.Visibility = files.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            Message.Text = "";
            Message.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex) { Feedback("无法读取工作流目录。" + ex.Message); }
        finally { refreshing = false; }
        CheckSelected(explicitOpen && Grid.SelectedItem is Row picked && picked.Path == prefer);
    }

    internal void Leave()
    {
        CloseIndex();
        evaluating?.Cancel();
        registry = null;
        currentEndpoint = null;
        Report = null;
        ResetSelections();
    }

    internal void ServiceChanged()
    {
        if (selected == null || currentEndpoint == Owner.Run.NodesFor(selected)) return;
        Read(host!);
    }

    internal void UpdateButtons()
    {
        IndexButton.IsEnabled = selected != null && host is { Running: false, Checking: false };
        SlimButton.IsEnabled = CanCopySelection;
        UpdateBatch();
        ImportButton.IsEnabled = Editable;
        RemoveButton.IsEnabled = SingleFile.Visibility == Visibility.Visible && Editable && Grid.SelectedItem is Row;
        Findings.IsEnabled = Inactive.IsEnabled = host is { Running: false, Checking: false };
        if (PreviewButton != null) PreviewButton.IsEnabled = Findings.IsEnabled && CanPreview;
    }

    private void Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!refreshing) CheckSelected(true);
    }

    private void CheckSelected(bool explicitOpen = false)
    {
        CloseIndex();
        UpdateButtons();
        evaluating?.Cancel();
        Report = null;
        ResetSelections();
        Findings.ItemsSource = Inactive.ItemsSource = null;
        Numbers.Text = Grid.Items.Count == 0 ? "当前工作区还没有工作流" : "正在读取…";
        Warning.Visibility = Visibility.Collapsed;
        Results.Visibility = Progress.Visibility = Visibility.Collapsed;
        Empty.Visibility = Visibility.Visible;
        Mode.Text = "仅检查，不执行";
        EmptyTitle.Text = "拖入工作流 JSON";
        EmptyHelp.Text = "选择工作流即可检查节点来源、子图和选项。";
        if (selected == null || Grid.SelectedItem is not Row row) return;
        var endpoint = Owner.Run.NodesFor(selected);
        if (currentEndpoint != endpoint) registry = null;
        currentEndpoint = endpoint;
        EmptyTitle.Text = "正在检查工作流";
        EmptyHelp.Text = endpoint == null ? "正在读取节点和子图…" : "正在核对当前服务的节点和选项…";
        Progress.Visibility = Visibility.Visible;
        evaluating = new CancellationTokenSource();
        Checking = Inspect(row, selected, endpoint, evaluating, explicitOpen);
    }

    private async Task Inspect(Row row, WorkspaceItem workspace, Uri? endpoint, CancellationTokenSource request, bool explicitOpen)
    {
        var token = request.Token;
        try
        {
            string folder = Workflows;
            var info = new FileInfo(row.Path);
            var modified = info.LastWriteTimeUtc;
            var (graph, digest) = await Task.Run(() =>
            {
                if (!row.Path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("文件不在当前工作区中。");
                var bytes = WorkflowFile.Read(row.Path);
                return (WorkflowGraph.Parse(bytes, token), Convert.ToHexStringLower(SHA256.HashData(bytes)));
            }, token);
            string? warning = null;
            if (endpoint != null && registry == null)
            {
                try
                {
                    var result = await NodeRegistry.ReadAsync(endpoint, token);
                    token.ThrowIfCancellationRequested();
                    registry = result;
                }
                catch (Exception ex) when (!token.IsCancellationRequested &&
                    ex is HttpRequestException or TaskCanceledException or JsonException or InvalidDataException)
                {
                    warning = "服务节点列表读取失败，已改按安装清单检查。可点击「重新检查」重试。";
                }
            }
            token.ThrowIfCancellationRequested();
            var live = registry;
            var inventory = Owner.PluginsFor(workspace);
            var report = await Task.Run(() => WorkflowCheck.Analyze(graph, workspace, live, inventory), token);
            token.ThrowIfCancellationRequested();
            if (host?.Item?.Current != workspace.Current || Owner.Run.NodesFor(workspace) != endpoint) return;
            info.Refresh();
            if (!info.Exists || info.LastWriteTimeUtc != modified)
                throw new InvalidDataException("检查时文件已变化，请重新检查。");
            Report = report;
            SingleRuntime.Text = DescribeRuntime([graph]);
            SetSelections(graph, report, workspace, row, digest);
            Present(report, warning);
            if (explicitOpen && IsVisible && ReferenceEquals(Grid.SelectedItem, row))
                host.Recents.ViewedDetails(workspace.Id, row.Name);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested) return;
            Mode.Text = Numbers.Text = "未完成";
            EmptyTitle.Text = "无法检查这个工作流";
            EmptyHelp.Text = ex is JsonException ? "JSON 格式异常或嵌套太深，请检查文件。" : ex.Message;
        }
        finally
        {
            if (evaluating == request)
            {
                evaluating = null;
                Progress.Visibility = Visibility.Collapsed;
            }
            request.Dispose();
        }
    }

    private void Present(WorkflowReport report, string? warning)
    {
        bool live = report.Available > 0;
        Mode.Text = live ? $"当前服务  ·  {report.Available} 种节点" : "安装清单";
        Headline.ToolTip = report.Summary;
        Numbers.Text = $"{report.Total} 个节点   ·   {report.Subgraphs} 个子图   ·   {report.Skipped} 个已旁路   ·   {Mode.Text}";
        Numbers.ToolTip = Numbers.Text + (live ? $"  ·  已注册 {report.MatchedTypes} 种  ·  核对了 {report.CheckedOptions} 个选项" : "");
        Scope.Text = (live ? "本次服务已核对注册和部分选项，尚未验证出图。" : "静态建议，尚未核对服务注册。") + "模型请自行选择。";
        if (report.CanvasControls > 0) Scope.Text += $" {report.CanvasControls} 个画布控件请在浏览器确认。";
        if (!report.HasOutput && report.Total > 0) warning += " 未识别输出节点，无法确认执行路径。";
        Warning.Text = warning?.Trim() ?? "";
        Warning.Visibility = string.IsNullOrEmpty(Warning.Text) ? Visibility.Collapsed : Visibility.Visible;
        if (report.Findings.Length > 80)
        {
            Warning.Text += " 问题较多，当前只显示前 80 项。";
            Warning.Visibility = Visibility.Visible;
        }
        Bypassed.Header = $"已旁路或禁用    {report.Skipped} 个节点    ·    默认不安装" + (report.Inactive.Length > 80 ? "（前 80 组）" : "");
        Bypassed.Visibility = report.Inactive.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Bypassed.IsExpanded = Details.IsExpanded = false;
        Details.Header = live ? "已核对的节点和选项" : "启动后可核对的项目";
        Details.Visibility = report.Details.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Proof.Text = string.Join("\n", report.Details.Take(100)) + (report.Details.Length > 100 ? "\n仅显示前 100 条。" : "");
        Empty.Visibility = Visibility.Collapsed;
        Results.Visibility = Visibility.Visible;
        Results.ScrollToTop();
    }

    private string DescribeRuntime(IEnumerable<WorkflowGraph> graphs) =>
        host?.ActiveRuntime is { } group && host.Item is { } space ?
            WorkflowRuntime.Describe(group, space.Active, Owner.Home.SelectedProfile, graphs,
                host.DetectedHardware, host.RuntimeProblem(space)) : "";

    private void Feedback(string text)
    {
        Message.Text = text;
        Message.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void More(object sender, RoutedEventArgs e)
    {
        var source = (FrameworkElement)sender;
        source.ContextMenu!.PlacementTarget = source;
        source.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        source.ContextMenu.IsOpen = true;
    }

    private void OpenFolder(object sender, RoutedEventArgs e) => host?.OpenPath("workflows");
    private void OpenTrash(object sender, RoutedEventArgs e) => host?.OpenPath("已移除的工作流");
    private void Reload(object sender, RoutedEventArgs e) => Read(host!);

    internal static string CopyJson(string source, string directory)
    {
        var file = new FileInfo(source);
        var content = WorkflowFile.Read(source);
        using var doc = WorkflowFile.Open(content);
        string path = Path.Combine(Scanner.CheckedPath(directory), file.Name);
        if (File.Exists(path)) throw new IOException("已存在同名文件，未覆盖。");
        string temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) stream.Write(content);
            File.Move(temp, path);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
        return path;
    }

    private void DropFiles(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] names) ImportFiles(names);
    }

    private void Import(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Title = "导入工作流", Multiselect = true, Filter = "工作流 JSON|*.json" };
        if (picker.ShowDialog(Window.GetWindow(this)) == true) ImportFiles(picker.FileNames);
    }

    private void ImportFiles(string[] names)
    {
        if (!Editable) return;
        var errors = new List<string>();
        string? imported = null;
        foreach (var path in names)
        {
            try
            {
                var target = CopyJson(path, Workflows);
                imported ??= target;
            }
            catch (Exception ex) { errors.Add(Path.GetFileName(path) + "  " + ex.Message); }
        }
        Read(host!, imported);
        Feedback($"已导入 {names.Length - errors.Count} 个工作流。" + string.Join("  ", errors.Take(3)));
    }

    private async void Remove(object sender, RoutedEventArgs e) => await ReviewRemoval();

    internal async Task ReviewRemoval()
    {
        if (!Editable || Grid.SelectedItem is not Row row) return;
        await Owner.Removal.Preview(row.Name.Replace('\\', '/'), null);
    }

    internal void MoveOnly(string file)
    {
        if (!Editable || Grid.SelectedItem is not Row row || row.Name.Replace('\\', '/') != file) return;
        try
        {
            string folder = new WorkspaceFiles(host!.Library, selected!).Folder("已移除的工作流");
            string path = Scanner.CheckedPath(row.Path);
            if (!path.StartsWith(Workflows + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("工作区已切换，请刷新。");
            File.Move(path, Path.Combine(folder, $"{DateTime.Now:yyyyMMdd-HHmmssfff}-{Path.GetFileName(row.Path)}"));
            Read(host!);
        }
        catch (Exception ex) { Feedback(ex.Message); }
    }
}

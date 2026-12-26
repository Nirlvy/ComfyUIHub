using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Hub;

public partial class SnapshotPanel : UserControl
{
    private WorkspacePage? host;
    private WorkspaceItem? bound;
    private LocalSnapshot? Selected => List.SelectedItem as LocalSnapshot;
    private CancellationTokenSource? pending;
    private bool loading, applying;
    internal SnapshotCheck? Review { get; private set; }
    internal Task Checking { get; private set; } = Task.CompletedTask;
    private bool CanWrite => host != null && bound != null && !host.Running && !host.Checking && !applying &&
        bound.Id == host.Item?.Id && bound.Current == host.Item.Current && !host.IsServing(bound.Id);
    private static Visibility Show(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
    public SnapshotPanel() => InitializeComponent();

    internal void BindWorkspace(WorkspacePage page)
    {
        host = page;
        if (!ReferenceEquals(bound, page.Item))
        {
            bool same = bound?.Id == page.Item?.Id;
            string? previous = same ? Selected?.Id : null;
            bound = page.Item;
            if (!same)
            {
                Message.Visibility = Composer.Visibility = Visibility.Collapsed;
                SetFilter(bound?.Snapshots is { Length: > 0 } all && all.All(x => !x.Manual) ? 1 : 0);
            }
            else Filter(previous);
        }
        Controls();
    }

    private void FilterChanged(object sender, RoutedEventArgs e)
    {
        if (bound != null && !loading) Filter(Selected?.Id);
    }

    private void ResetFilter(object sender, RoutedEventArgs e) => SetFilter(2);

    private void SetFilter(int kind)
    {
        loading = true;
        KindFilter.SelectedIndex = kind;
        Search.Text = "";
        loading = false;
        Filter(null);
    }

    private void Filter(string? previous)
    {
        var all = bound?.Snapshots ?? [];
        var query = Search.Text.Trim();
        var records = all.Where(r => (KindFilter.SelectedIndex == 2 || r.Manual == (KindFilter.SelectedIndex == 0))
            && $"{r.Title}\n{r.Note}\n{r.Created}\n{r.Id}".Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(r => r.Created, StringComparer.Ordinal).ToArray();
        Count.Text = $"{records.Length} / {all.Length}";
        Filters.Visibility = Show(all.Length != 0);
        Empty.Visibility = Show(records.Length == 0);
        EmptyTitle.Text = all.Length == 0 ? "还没有快照" : "没有匹配的记录";
        EmptyHelp.Text = all.Length == 0 ? "调整插件或运行环境前，可以先保存当前组合、界面设置和工作流。" :
            "可切换手动与自动记录，或清除筛选查看全部快照。";
        ContentArea.Visibility = Show(records.Length > 0);
        loading = true;
        List.ItemsSource = records;
        List.SelectedItem = records.FirstOrDefault(r => r.Id == previous) ?? records.FirstOrDefault();
        loading = false;
        Recheck();
    }

    private void Controls()
    {
        NewButton.IsEnabled = SaveButton.IsEnabled = CanWrite;
        Retry.IsEnabled = pending == null && Selected != null && !applying;
        RestoreButton.IsEnabled = CanWrite && Selected != null && Review is { Issues.Length: 0 } && pending == null;
        CopyButton.IsEnabled = CanWrite && Selected != null && Review is { CopyIssues.Length: 0 } && pending == null;
        Filters.IsEnabled = List.IsEnabled = !applying;
        if (bound != null && host?.IsServing(bound.Id) == true)
            Info("当前工作区正在运行。停止服务后可以保存或恢复快照。");
        else if (Message.Text.StartsWith("当前工作区正在运行")) Info("");
    }

    internal void Leave()
    {
        pending?.Cancel();
        pending = null;
        Review = null;
        bound = null;
        Composer.Visibility = Visibility.Collapsed;
        Message.Visibility = Visibility.Collapsed;
    }

    private void Pick(object sender, SelectionChangedEventArgs e) { if (!loading) Recheck(); }
    private void Refresh(object sender, RoutedEventArgs e) => Recheck();
    private void History(object sender, RoutedEventArgs e) => ((MainWindow)Window.GetWindow(this)).ShowHistory();
    internal void Recheck()
    {
        pending?.Cancel();
        pending = null;
        Review = null;
        Checking = Task.CompletedTask;
        Rows.ItemsSource = null;
        Busy.Visibility = Visibility.Collapsed;
        Controls();
        if (Selected is not { } saved || host == null || bound == null) return;
        SelectedTitle.Text = saved.Title;
        SelectedTitle.ToolTip = saved.Title;
        Stamp.Text = $"{saved.Kind}  ·  {saved.Stamp}  ·  {Package.FormatSize(saved.Size)}";
        Notes.Text = string.IsNullOrWhiteSpace(saved.Note) ? "" : saved.Note + "\n";
        var version = bound.Versions.FirstOrDefault(v => v.Id == saved.Revision);
        var runtime = host.CurrentCatalog.Groups.FirstOrDefault(g => g.Id == version?.Group);
        Notes.Text += version != null && runtime != null ?
            $"ComfyUI {version.Sources.GetValueOrDefault("ComfyUI")?.Label}  ·  Python {runtime.Python}  ·  PyTorch {runtime.Torch}"
            : "缺少历史组合记录，请核对本机管理库。";
        Notes.ToolTip = $"{Package.FormatSize(saved.Size)}   ·   SHA-256  {saved.Digest}";
        ChangeCount.Text = "";
        Warning.Visibility = Visibility.Collapsed;
        Readiness.Text = "正在核对快照归档和共享环境…";
        Readiness.Foreground = Brushes.SlateGray;
        Scroll.ScrollToHome();
        Busy.Visibility = Visibility.Visible;
        pending = new CancellationTokenSource();
        Checking = Inspect(host.ForCurrent("snapshot-check", version: saved.Id), pending);
        Controls();
    }

    private async Task Inspect(WorkspaceRequest request, CancellationTokenSource op)
    {
        try
        {
            await Task.Delay(160, op.Token);
            var result = await Ipc.Work(request, cancellationToken: op.Token);
            op.Token.ThrowIfCancellationRequested();
            var check = result.Result?.SnapshotCheck ?? throw new InvalidDataException("没有取得快照检查结果。");
            if (pending != op || bound?.Id != request.Workspace || Selected?.Id != request.Version || bound?.Current != request.Expected) return;
            Review = check;
            Rows.ItemsSource = check.Rows;
            int changed = check.Rows.Count(r => r.Changed);
            ChangeCount.Text = check.ArchiveOk ? changed > 0 ? $"{changed} 类变更" : "已核对项一致" : "归档不可用";
            Readiness.Text = string.Join("     ", new[] {
                check.ArchiveOk ? "✓ 本机归档" : "× 本机归档",
                check.SharedOk ? "✓ 共享运行环境" : !check.ArchiveOk ? "未检查共享环境" : "× 共享运行环境",
                !check.ArchiveOk ? "未估算空间" :
                    $"\n另建需 {Package.FormatSize(check.CopyRequired)}    恢复需 {Package.FormatSize(check.Required)}    可用 {Package.FormatSize(check.Available)}" });
            Readiness.ToolTip = $"目标磁盘可用 {Package.FormatSize(check.Available)}";
            Readiness.Foreground = check.CopyIssues.Length == 0 ? Brushes.SeaGreen : Brushes.Firebrick;
            Warning.Text = string.Join("\n", check.Issues.Concat(check.CopyIssues).Distinct().Concat(check.Warnings));
            Warning.Visibility = Show(Warning.Text.Length > 0);
        }
        catch (OperationCanceledException) when (op.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!op.IsCancellationRequested)
            {
                Review = null;
                Readiness.Text = ex.Message;
                Readiness.Foreground = Brushes.Firebrick;
            }
        }
        finally
        {
            if (pending == op)
            {
                pending = null;
                Busy.Visibility = Visibility.Collapsed;
                Controls();
            }
            op.Dispose();
        }
    }

    private void Info(string text, bool error = false)
    {
        Message.Text = text;
        Message.Foreground = error ? Brushes.Firebrick : Brushes.SteelBlue;
        Message.Visibility = Show(text.Length != 0);
    }

    internal void OpenComposer()
    {
        if (CanWrite) New(this, new());
    }

    private void New(object sender, RoutedEventArgs e)
    {
        Composer.Visibility = Visibility.Visible;
        Title.Text = "";
        Note.Text = "";
        Title.Focus();
        Info("");
    }

    private void Cancel(object sender, RoutedEventArgs e) => Composer.Visibility = Visibility.Collapsed;
    private async void Save(object sender, RoutedEventArgs e) => await SaveCurrent();
    internal async Task SaveCurrent()
    {
        if (!CanWrite || host == null) return;
        if (string.IsNullOrWhiteSpace(Title.Text)) { Info("请填写快照名称。", true); Title.Focus(); return; }
        var request = host.ForCurrent("snapshot") with { Name = Title.Text.Trim(), Note = Note.Text.Trim() };
        if (await Apply(request, "已保存本机快照。") && bound?.Id == request.Workspace)
        {
            Composer.Visibility = Visibility.Collapsed;
            SetFilter(0);
            if (Selected != null) List.ScrollIntoView(Selected);
        }
    }

    internal WorkspaceRequest CopyRequest(string name)
    {
        if (!CanWrite || host == null || Selected is not { } saved || Review is not { CopyIssues.Length: 0 } review)
            throw new InvalidDataException("请重新检查快照后再试。");
        return host.ForCurrent("snapshot-copy", version: saved.Id) with { Review = review.Id, Name = name };
    }

    private async void CopySnapshot(object sender, RoutedEventArgs e)
    {
        if (!CopyButton.IsEnabled || host == null || Selected is not { } saved) return;
        var draft = CopyRequest("");
        var name = host.Prompt("从快照另建工作区", $"使用「{bound!.Name}」的「{saved.Title}」\n{saved.Stamp}\n" +
            "恢复本体、插件、包、工作流和界面设置。验证通过后切到新工作区。原工作区保持不变。");
        if (name == null || !CanWrite || Selected?.Id != saved.Id || Review?.Id != draft.Review) return;
        await Apply(draft with { Name = name }, "已从快照创建独立工作区。");
    }

    private async void Restore(object sender, RoutedEventArgs e)
    {
        if (!CanWrite || host == null || Selected is not { } saved || Review is not { Issues.Length: 0 } review) return;
        var draft = host.ForCurrent("restore", version: saved.Id) with { Review = review.Id, Name = saved.Title };
        if (!host.Confirm($"将「{bound!.Name}」恢复到「{saved.Title}」？\n{saved.Stamp}\n在新目录解压并验证，成功后启用新版本。\n" +
            string.Join("\n", review.Warnings))) return;
        if (Selected?.Id == saved.Id && Review?.Id == review.Id)
            await Apply(draft, "已恢复为新版本。可从版本历史切换回去。");
    }

    internal async Task<bool> Apply(WorkspaceRequest request, string success)
    {
        if (host == null || !CanWrite) return false;
        pending?.Cancel();
        applying = true;
        Controls();
        Info(request.Action == "snapshot" ? "正在归档并校验文件…" : "正在核验、解压并验证新版本…");
        try
        {
            bool ok = await host.Apply(request, success);
            if (ok && request.Action == "snapshot-copy" && bound?.Name == request.Name) Info(success);
            if (request.Workspace == bound?.Id)
            {
                Info(ok ? success : host.LastMessage, !ok);
                if (!ok) Recheck();
            }
            return ok;
        }
        finally { applying = false; Controls(); }
    }
}

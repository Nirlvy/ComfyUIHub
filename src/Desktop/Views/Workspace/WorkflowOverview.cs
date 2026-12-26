using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace Hub;

public partial class WorkflowPanel
{
    private CancellationTokenSource? indexing;
    private CancellationTokenSource? comparing;
    private WorkflowIndex? index;
    private readonly List<(WorkspaceItem Space, Analysis Inventory)> comparisons = [];
    private string[] included = [];
    private string[] candidates = [];
    internal Task Indexing { get; private set; } = Task.CompletedTask;
    private bool CanCopySelection => Editable && index?.Complete == true && included.Length > 0
        && indexing == null && comparing == null;

    private void CloseIndex()
    {
        indexing?.Cancel();
        comparing?.Cancel();
        comparing = null;
        indexing = null;
        index = null;
        comparisons.Clear();
        included = [];
        if (IndexButton == null) return;
        IndexButton.Content = "工作区分析";
        SingleFile.Visibility = SingleHeader.Visibility = Visibility.Visible;
        BatchHeader.Visibility = Visibility.Collapsed;
        IndexView.Visibility = IndexBody.Visibility = Visibility.Collapsed;
        FileSelection.Children.Clear();
        SetBatch([]);
        OmitPlugins.Children.Clear();
        UpdateButtons();
    }

    private async void ToggleIndex(object sender, RoutedEventArgs e)
    {
        if (IndexView.Visibility == Visibility.Visible) { CloseIndex(); return; }
        await (Indexing = OpenIndex());
    }

    internal async Task OpenIndex()
    {
        if (host == null || selected is not { } current) return;
        CloseIndex();
        BatchHeader.Visibility = IndexView.Visibility = Visibility.Visible;
        SingleFile.Visibility = SingleHeader.Visibility = Visibility.Collapsed;
        UpdateButtons();
        IndexButton.Content = "返回单文件";
        IndexView.ScrollToHome();
        IndexTitle.Text = current.Name + "  ·  正在分析工作流…";
        IndexStatus.Text = "只读本地声明，不安装或运行节点。";
        LiveStatus.Text = "";
        using var cts = new CancellationTokenSource();
        var token = cts.Token;
        indexing = cts;
        try
        {
            var spaces = host.CurrentCatalog.Workspaces;
            var scan = await Task.Run(() => WorkflowIndex.Read(current, token), token);
            var errors = new List<string>();
            foreach (var item in spaces.OrderByDescending(s => s.Id == current.Id))
            {
                token.ThrowIfCancellationRequested();
                IndexStatus.Text = $"读取插件声明  ·  {item.Name}";
                try
                {
                    var inventory = await Ipc.Scan(item.Active.Path, token);
                    token.ThrowIfCancellationRequested();
                    if (!inventory.Root.Equals(item.Active.Path, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("工作区目录不符。");
                    comparisons.Add((item, inventory.Data));
                }
                catch (Exception ex) when (item.Id != current.Id && !token.IsCancellationRequested)
                { errors.Add($"{item.Name} · 无法比较，{ex.Message}"); }
            }
            await Checking;
            token.ThrowIfCancellationRequested();
            if (host.Item?.Current != current.Current || host.Item.Id != current.Id || comparisons.FirstOrDefault().Space != current)
                throw new InvalidDataException("工作区已变化，请重新分析。");
            var data = comparisons[0].Inventory;
            var live = Owner.Run.NodesFor(current) == currentEndpoint ? registry : null;
            var all = await Task.Run(() => WorkflowAdvice.Analyze(current, scan.Files, data, scan.Complete, token, live), token);
            var usage = await Task.Run(() => WorkflowUsage.Describe(current, scan.Files, data, scan.Complete, token, all), token);
            token.ThrowIfCancellationRequested();
            UsageSummary.Text = usage;
            index = scan;
            var files = scan.Files;
            IndexTitle.Text = $"{current.Name}  ·  {files.Length} 份工作流   /   {files.Count(f => f.Error != null)} 份异常";
            IndexStatus.Text = string.Join("\n", new[] { $"全部文件  ·  {all.Summary}", scan.Error }
                .Concat(errors).Where(x => !string.IsNullOrEmpty(x)));
            LiveStatus.Text = live == null ? "静态分析  ·  无本次服务证据，未验证出图" :
                $"本次服务注册 {live.Count} 种节点  ·  只用于当前工作区核对，未验证出图";
            var focus = (Grid.SelectedItem as Row)?.Name.Replace('\\','/');
            foreach (var f in files)
            {
                string label = f.Graph is { } g ? $"{f.File}   ·   {(g.Api ? "API" : "画布")}   ·   {g.Total} 个节点 / {g.Subgraphs} 个子图" :
                    $"{f.File}   ·   {f.Error}";
                var box = new CheckBox { Content = label, Tag = f.File, IsChecked = f.File == focus && f.Error == null,
                    IsEnabled = f.Error == null, ToolTip = label, Margin = new Thickness(0,2,0,2) };
                box.Click += async (_, _) => await RefreshComparison();
                FileSelection.Children.Add(box);
            }
            AdviceText.Text = Section("本体版本与注册", all.Missing.Take(all.CoreGaps).ToArray()) +
                Section("待补齐 · 勾选文件后可合并预览", all.Missing.Skip(all.CoreGaps).ToArray()) +
                Section("需人工核对", all.Uncertain) +
                Section("保留", all.Retained) + (all.Candidates.Length == 0 ? "没有可建议停用的插件。" :
                "全部工作流未见引用，建议先在副本停用  ·  " + string.Join("、", all.Candidates));
            References.Text = all.Evidence.Length == 0 ? "无节点来源记录。" :
                string.Join("\n", all.Evidence.Take(250)) + (all.Evidence.Length >= 250 ? "\n只展示前 250 条。" : "");
            IndexBody.Visibility = Visibility.Visible;
            await RefreshComparison();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                index = null;
                IndexTitle.Text = "工作区分析未完成";
                IndexStatus.Text = ex.Message;
                IndexBody.Visibility = Visibility.Collapsed;
            }
        }
        finally
        {
            if (indexing == cts) { indexing = null; UpdateButtons(); }
        }
    }

    private static string Section(string heading, string[] values) => values.Length == 0 ? "" :
        $"{heading}（{values.Length}）\n" + string.Join("\n", values.Take(24)) +
        (values.Length > 24 ? "\n仅显示前 24 项。" : "") + "\n\n";

    private async Task RefreshComparison()
    {
        if (index == null || selected == null) return;
        comparing?.Cancel();
        comparing = null;
        var chosen = FileSelection.Children.OfType<CheckBox>().Where(c => c.IsChecked == true)
            .Select(c => (string)c.Tag).ToHashSet();
        included = [];
        var files = index.Files.Where(f => chosen.Contains(f.File)).ToArray();
        BatchRuntime.Text = "";
        BatchCore.Content = BatchEncoder.Content = null;
        OmitPlugins.Children.Clear();
        CopySummary.Text = "选择要带入副本的工作流。";
        CopyStatus.Text = index.Complete ? "" : "目录为空、扫描不完整或含坏文件。请处理后重新分析。";
        UpdateButtons();
        if (files.Length == 0) { SetBatch([]); Ranking.Text = "尚未选择工作流"; return; }
        var spaces = comparisons.ToArray();
        bool complete = index.Complete;
        Ranking.Text = "正在比较所选工作流…";
        using var cts = new CancellationTokenSource();
        var token = cts.Token;
        comparing = cts;
        UpdateBatch();
        try
        {
            var rows = await Task.Run(() => spaces.Select(row => (row.Space, Advice: WorkflowAdvice.Analyze(
                row.Space, files, row.Inventory, complete, token))).ToArray(), token);
            var live = Owner.Run.NodesFor(spaces[0].Space) == currentEndpoint ? registry : null;
            var batch = await Task.Run(() => AnalyzeBatch(spaces[0].Space, spaces[0].Inventory.Plugins, files, live, token), token);
            token.ThrowIfCancellationRequested();
            ShowRanking(rows, files.Length, complete);
            BatchRuntime.Text = DescribeRuntime(files.Select(f => f.Graph!)) +
                CoreSummary(batch.Sum(b => b.CoreChecks), batch.SelectMany(b => b.Findings), live != null);
            included = chosen.Order().ToArray();
            SetBatch(batch);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) Ranking.Text = "比较失败 · " + ex.Message; }
        finally
        {
            if (comparing == cts) { comparing = null; UpdateButtons(); }
        }
    }

    private void ShowRanking((WorkspaceItem Space, WorkflowAdvice Advice)[] rows, int count, bool complete)
    {
        Ranking.Text = "静态匹配顺序  ·  仅比较所选文件，不切换工作区\n" +
            string.Join("\n", rows.OrderBy(row => row.Advice.CoreGaps > 0)
                .ThenBy(row => row.Advice.Missing.Length + row.Advice.Uncertain.Length)
                .ThenBy(row => row.Space.Active.Sources.Count)
                .Select(row => $"{row.Space.Name}  ·  {row.Advice.Summary}" +
                    (row.Advice.Missing.Concat(row.Advice.Uncertain).FirstOrDefault() is { } issue ? $"  ·  {issue}" : "")));
        var use = rows[0].Advice;
        candidates = use.Candidates;
        CopySummary.Text = $"仅带入所选 {count} 份文件和界面设置，保留全部 Python 包。勾选下列插件可在新副本中省略它们。原工作区不变。";
        if (use.Candidates.Length == 0 && complete)
            CopyStatus.Text = "未找到可省略的插件，副本将保留全部插件。";
        else if (use.Candidates.Length > 0)
            CopyStatus.Text = "静态分析可能遗漏运行时依赖。建议在新副本中验证工作流。";
        foreach (var name in use.Candidates)
            OmitPlugins.Children.Add(new CheckBox { Content = $"副本不带入 {name}  ·  所选文件未见引用", Tag = name });
    }

    internal WorkspaceRequest CopyRequest(string name)
    {
        if (host == null || index == null || selected == null || !CanCopySelection)
            throw new InvalidDataException("请重新分析工作区并选择工作流。");
        var omitted = OmitPlugins.Children.OfType<CheckBox>().Where(c => c.IsChecked == true)
            .Select(c => (string)c.Tag).ToArray();
        return host.ForCurrent("slim") with { Name = name, Plan = new(omitted, [], true),
            Scope = index.Scope(selected) with { Selected = included, Candidates = candidates } };
    }

    private async void MakeSlim(object sender, RoutedEventArgs e)
    {
        if (!CanCopySelection || host == null) return;
        try
        {
            var draft = CopyRequest("");
            var omit = draft.Plan!.Plugins;
            var name = host.Prompt("创建精简副本", $"复制「{selected!.Name}」中选定的 {included.Length} 份工作流和全部 Python 包。" +
                (omit.Length == 0 ? "保留全部插件。" : $"\n仅在副本省略 {string.Join("、", omit)}。动态依赖可能未识别。") +
                "\n不会自动安装、启动或删除。输入输出和历史独立。");
            if (name == null || !CanCopySelection) return;
            bool ok = await host.Apply(draft with { Name = name }, "已创建独立副本，尚未验证运行。");
            if (ok) Read(host);
            Feedback(ok ? "已创建独立副本，尚未验证运行。" : host.LastMessage);
        }
        catch (Exception ex) { Feedback(ex.Message); }
    }
}

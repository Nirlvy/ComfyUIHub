using System.ComponentModel;
using System.Windows;
using System.Windows.Media;

namespace Hub;

public partial class WorkflowPanel
{
    private record SavedChoice(bool Picked, string? Repo, string? Ref, string? Local);
    private readonly Dictionary<string, Dictionary<string, SavedChoice>> remembered = new();
    private string? key;
    private WorkflowTarget? target;
    private BatchReview? preview;
    private WorkflowChoice[] options = [];
    internal WorkflowChoice[] Choices => options;
    internal BatchReview? PreviewResult => preview;
    private bool HasChoices => options.Any(x => x.Selectable && x.Item.Area != WorkflowArea.Skipped);
    private static string Key(WorkflowChoice row) => $"{row.Item.Area}:{row.Name}:{row.Item.Title}";

    private void ResetSelections()
    {
        foreach (var row in options) row.PropertyChanged -= Picked;
        options = [];
        target = null;
        key = null;
        preview = null;
    }

    internal static WorkflowTarget TargetFor(WorkflowGraph graph, string name, string digest)
    {
        var nodes = graph.Nodes.Where(n => !n.Skipped && n.Type is not ("Note" or "MarkdownNote" or "Reroute" or
            "PrimitiveNode") && !WorkflowProviders.CanvasExtension(n.Type)).ToArray();
        return new(name.Replace('\\', '/'), digest, nodes.Select(n => n.Type).Distinct().ToArray(),
            nodes.SelectMany(n => n.Options.Where(o => o.Value != null).Select(o => new TrialOption(n.Type, o.Field, o.Value!)))
                 .Distinct().ToArray(), 0);
    }

    private void SetSelections(WorkflowGraph graph, WorkflowReport report, WorkspaceItem workspace, Row file, string digest)
    {
        target = TargetFor(graph, file.Name, digest);
        key = $"{workspace.Id}:{workspace.Current}:{file.Path}:{digest}";
        if (!remembered.TryGetValue(key, out var states))
        {
            if (remembered.Count >= 100) remembered.Remove(remembered.Keys.First());
            remembered[key] = states = new();
        }
        SingleCore.Content = CoreNotice.From(report.Findings.Select(item => ("", item)));
        var required = report.Findings.Where(x => x.Area != WorkflowArea.Core).Take(80).Select(x => new WorkflowChoice(x)).ToArray();
        var skipped = report.Inactive.Take(80).Select(x => new WorkflowChoice(x)).ToArray();
        options = [.. required, .. skipped];
        foreach (var choice in options)
        {
            if (choice.Selectable && states.TryGetValue(Key(choice), out var state))
            {
                choice.SetSource(state.Repo, state.Ref, state.Local);
                choice.Picked = state.Picked;
            }
            choice.PropertyChanged += Picked;
        }
        Findings.ItemsSource = required.Where(c => c.Item.Area != WorkflowArea.Provenance).ToArray();
        var versions = required.Where(c => c.Item.Area == WorkflowArea.Provenance).ToArray();
        Versions.Visibility = versions.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Versions.Header = $"插件来源与版本待核对  ·  {versions.Length} 个";
        Versions.IsExpanded = false;
        VersionRows.ItemsSource = versions;
        Inactive.ItemsSource = skipped;
        Summary();
    }

    private void Picked(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not WorkflowChoice row || key == null) return;
        remembered[key][Key(row)] = new(row.Picked, row.Repo, row.Ref, row.Local);
        preview = null;
        Summary();
    }

    internal void SetSource(WorkflowChoice chosen, string? repo, string? commit, string? local)
    {
        var rows = mergedChoices.Contains(chosen) ? mergedChoices : options;
        foreach (var row in rows.Where(r => r.Selectable && r.Name.Equals(chosen.Name, StringComparison.OrdinalIgnoreCase)))
            row.SetSource(repo, commit, local);
    }

    private void Summary()
    {
        if (Report is not { } report) return;
        var wanted = options.Where(c => c.Item.Area != WorkflowArea.Skipped && c.Selectable).ToArray();
        int count = options.Where(c => c.Picked).Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        bool complete = report.Findings.Length == 0;
        Headline.Text = complete ? "工作流检查" :
            report.Findings.All(x => x.Area == WorkflowArea.Provenance) ?
                report.Available > 0 ? "已核对本次注册，版本来源待确认" : "清单已匹配，版本来源待确认" :
            wanted.Length == report.Findings.Length ?
            $"建议安装   {wanted.Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()} 个插件" :
            $"需要核对   {report.Findings.Length} 项";
        ToggleButton.Visibility = wanted.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ToggleButton.Content = wanted.All(x => x.Picked) ? "取消全选" : "全选";
        Passed.Visibility = complete && SingleEncoder.Content == null ? Visibility.Visible : Visibility.Collapsed;
        PassedText.Text = report.Summary;
        bool selectable = wanted.Length > 0 || count > 0;
        bool checkVersion = report.Available == 0 && SingleCore.Content is CoreNotice { First.Support: CoreSupport.Missing };
        CardTitle.Text = selectable ? "补齐工作流依赖" : report.Available > 0 ? "当前服务" :
            checkVersion ? "先核对本体版本" : "核对实际加载";
        CardNote.Text = selectable && SingleCore.Content != null ? "本次仅补装插件和 Python 包。本体版本请单独核对。" :
            selectable ? "预览后安装到当前工作区或副本。默认不启动 ComfyUI。" :
            report.Available > 0 ? "以当前服务返回的节点与支持的选项为准。画布控件请在浏览器确认。" :
            checkVersion ? "安装插件无法补齐这项本体能力。切换版本前可先预览变更。" :
            "启动后可核对节点注册、同名节点和实际支持的选项。";
        ChosenLabel.Text = selectable ? "已选插件" : "已找到节点";
        ChosenCount.Text = selectable ? $"{count} 个" : report.Available > 0 ? $"{report.MatchedTypes} 种" : "待启动";
        DeltaLabel.Text = selectable ? "新增 Python 包" : "核对选项";
        PackageCount.Text = selectable ? preview == null ? "待解析" : preview.Issues.Length > 0 ? "未完成" :
            $"{preview.Packages.Count(p => p.Added)} 个" : report.Available > 0 ? $"{report.CheckedOptions} 个" : "待启动";
        ConflictLabel.Text = selectable ? "包版本冲突" : "画布控件";
        ConflictState.Text = selectable ? preview == null ? "待检查" : preview.Issues.Length == 0 ? "✓ 未发现" : "需处理" :
            $"{report.CanvasControls} 个";
        ConflictState.Foreground = preview == null ? Brushes.SlateGray : preview.Issues.Length == 0 ? Brushes.SeaGreen : Brushes.Firebrick;
        Shared.Text = selectable ? "复用现有 Python 和 PyTorch" : "模型由你选择";
        UpdatePreviewAction();
    }

    private void UpdatePreviewAction()
    {
        if (PreviewButton == null) return;
        PreviewButton.IsEnabled = false;
        if (Report == null || host?.Item is not { } current || selected?.Current != current.Current ||
            selected.Id != current.Id) return;
        bool picked = options.Any(x => x.Picked);
        bool preview = HasChoices || picked;
        bool version = Report.Available == 0 && SingleCore.Content is CoreNotice { First.Support: CoreSupport.Missing };
        var run = Owner.Run;
        PreviewButton.Content = preview ? "预览变更    →" : version ? "查看本体版本" :
            run.Owns(current.Id) ? "查看运行日志" : run.Active ? "其他工作区正在运行" : "启动 ComfyUI";
        PreviewButton.IsEnabled = !host.Running && !host.Checking &&
            (preview ? picked : version || (run.Active ? run.Owns(current.Id) : host.LaunchButton.IsEnabled));
    }

    private void ToggleAll(object sender, RoutedEventArgs e)
    {
        var wanted = options.Where(x => x.Selectable && x.Item.Area != WorkflowArea.Skipped).ToArray();
        bool pick = wanted.Any(x => !x.Picked);
        foreach (var row in wanted) row.Picked = pick;
    }

    private void OpenChoice(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: WorkflowChoice row } || !(options.Contains(row) || mergedChoices.Contains(row)) ||
            host is not { Running: false, Checking: false } || selected?.Current != host.Item?.Current) return;
        Owner.Trial.Detail(host, row);
    }

    private async void Preview(object sender, RoutedEventArgs e)
    {
        UpdatePreviewAction();
        if (!PreviewButton.IsEnabled) return;
        if (!options.Any(c => c.Picked || c.Selectable && c.Item.Area != WorkflowArea.Skipped))
        {
            if (Report?.Available == 0 && SingleCore.Content is CoreNotice { First.Support: CoreSupport.Missing } notice)
                ViewCore(notice.First);
            else if (Owner.Run.Active) Owner.ShowLog();
            else await Owner.StartSelected();
            return;
        }
        await PreviewSelection();
    }

    internal async Task PreviewSelection()
    {
        if (host is not { Running: false, Checking: false } || selected?.Current != host.Item?.Current ||
            target == null || Report == null || !options.Any(c => c.Picked)) return;
        if (options.FirstOrDefault(c => c.Picked && !c.Ready) is { } missing)
        {
            Owner.Trial.Detail(host, missing);
            return;
        }
        var captured = target;
        try
        {
            var choices = WorkflowChoice.Merge(options);
            int pending = Report.Findings.Length - options.Count(c => c.Picked && c.Item.Area != WorkflowArea.Skipped);
            var request = host.ForCurrent("batch-review") with { Choices = choices, Workflow = target with { Pending = pending } };
            var result = await Owner.Trial.Preview(host, request, coreNotice: (SingleCore.Content as CoreNotice)?.Body,
                encoderNotice: SingleEncoder.Content as string);
            if (captured == target)
            {
                preview = result;
                Summary();
            }
        }
        catch (Exception ex) { Feedback(ex.Message); }
    }
}

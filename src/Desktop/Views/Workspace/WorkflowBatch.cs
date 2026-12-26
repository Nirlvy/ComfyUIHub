using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace Hub;

public partial class WorkflowPanel
{
    private sealed record BatchFile(string File, string Digest, WorkflowFinding[] Findings, int CoreChecks, string? EncoderUse);
    private BatchFile[] batchFiles = [];
    private WorkflowChoice[] mergedChoices = [];
    internal WorkflowChoice[] MergedChoices => mergedChoices;

    private static BatchFile[] AnalyzeBatch(WorkspaceItem workspace, Plugin[] plugins, IndexedFlow[] files, NodeRegistry? live, CancellationToken token)
    {
        var conflicts = WorkflowCheck.ConflictingTypes(files.SelectMany(f => f.Graph!.Nodes));
        return files.Select(file =>
        {
            token.ThrowIfCancellationRequested();
            var report = WorkflowCheck.Analyze(file.Graph!, workspace, live, plugins, conflicts);
            return new BatchFile(file.File, file.Digest!, report.Findings, report.CoreChecks, report.EncoderUse);
        }).ToArray();
    }

    private void SetBatch(BatchFile[] files)
    {
        foreach (var choice in mergedChoices) choice.PropertyChanged -= BatchChanged;
        var previous = mergedChoices.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        batchFiles = files;
        var rows = files.SelectMany(f => f.Findings.Select(x => (f.File, Item: x))).ToArray();
        BatchCore.Content = CoreNotice.From(rows);
        BatchEncoder.Content = EncoderNotice(files.FirstOrDefault(f => f.EncoderUse != null) is { } video
            ? $"{video.File}  ·  {video.EncoderUse}" : null);
        mergedChoices = rows.Where(x => x.Item.Search != null && x.Item.Component == null)
            .GroupBy(x => x.Item.Search!, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var names = group.Select(x => x.File).Distinct().ToArray();
                var evidence = string.Join("\n", group.Take(12).Select(x => $"{x.File}  ·  {x.Item.Evidence}"));
                var choice = new WorkflowChoice(group.First().Item with { Evidence = evidence });
                choice.Usage = $"{names.Length} 份引用   ·   {string.Join("、", names.Take(3))}";
                if (previous.TryGetValue(choice.Name, out var saved))
                {
                    choice.SetSource(saved.Repo, saved.Ref, saved.Local);
                    choice.Picked = saved.Picked;
                }
                choice.PropertyChanged += BatchChanged;
                return choice;
            }).OrderByDescending(c => c.Picked).ThenBy(c => c.Name).ToArray();
        BatchChoices.ItemsSource = mergedChoices;
        var notes = rows.Where(x => x.Item.Area != WorkflowArea.Core && (x.Item.Search == null || x.Item.Component != null))
            .Select(x => $"{x.File} · {x.Item.Title} · {x.Item.Reason}" +
                (x.Item.Area == WorkflowArea.Provenance ? "\n" + x.Item.Evidence : "")).Distinct().ToArray();
        BatchUnresolved.Visibility = notes.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        BatchUnresolved.Header = $"需人工核对 {notes.Length} 项，未纳入安装";
        BatchNotes.Text = string.Join("\n", notes.Take(40)) + (notes.Length > 40 ? "\n仅显示前 40 项。" : "");
        UpdateBatch();
    }

    private void BatchChanged(object? sender, PropertyChangedEventArgs e) => UpdateBatch();

    private void UpdateBatch()
    {
        if (BatchButton == null || IndexView.Visibility != Visibility.Visible) return;
        var count = mergedChoices.Count(c => c.Picked);
        int candidates = mergedChoices.Count(c => c.Picked && c.Item.Area == WorkflowArea.Option);
        bool ready = comparing == null && indexing == null && included.Length > 0 && index?.Error == null;
        BatchButton.IsEnabled = Editable && ready && count is > 0 and <= 40;
        BatchChoices.IsEnabled = ready;
        SelectFiles.IsEnabled = index?.Files.Any(f => f.Graph != null) == true && indexing == null;
        SelectFiles.Content = FileSelection.Children.OfType<CheckBox>().All(c => !c.IsEnabled || c.IsChecked == true) ?
            "取消全选" : "全选";
        BatchSummary.Text = comparing != null ? "正在合并依赖…" : included.Length == 0 ? "请选择要检查的工作流" :
            count > 40 ? "单次最多安装 40 个插件，请减少选择" :
            mergedChoices.Length == 0 ? $"已选 {included.Length} 份 · 暂无可补装插件" :
            $"{included.Length} 份工作流 · 已选 {count} / {mergedChoices.Length} 个插件" +
                (candidates > 0 ? $"，含 {candidates} 个参数候选" : "");
    }

    private async void SelectAllFiles(object sender, RoutedEventArgs e) => await ToggleFiles();

    internal async Task ToggleFiles()
    {
        var boxes = FileSelection.Children.OfType<CheckBox>().Where(b => b.IsEnabled).ToArray();
        bool select = boxes.Any(b => b.IsChecked != true);
        foreach (var box in boxes) box.IsChecked = select;
        await RefreshComparison();
    }

    private async void BatchPreview(object sender, RoutedEventArgs e) => await PreviewBatch();

    internal async Task<BatchReview?> PreviewBatch()
    {
        if (host == null || !BatchButton.IsEnabled || !Editable) return null;
        if (mergedChoices.FirstOrDefault(c => c.Picked && !c.Ready) is { } unset)
        {
            Owner.Trial.Detail(host, unset);
            return null;
        }
        try
        {
            var choices = mergedChoices.Where(c => c.Picked).ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
            int pending = 0;
            var workflows = batchFiles.Select(file =>
            {
                var selectedRows = new List<WorkflowChoice>();
                foreach (var finding in file.Findings)
                {
                    var row = new WorkflowChoice(finding);
                    if (!row.Selectable || !choices.TryGetValue(row.Name, out var chosen)) { pending++; continue; }
                    row.SetSource(chosen.Repo, chosen.Ref, chosen.Local);
                    row.Picked = true;
                    selectedRows.Add(row);
                }
                return new WorkflowBatch(file.File, file.Digest, WorkflowChoice.Merge(selectedRows));
            }).ToArray();
            if (!workflows.Select(w => w.File).ToHashSet().SetEquals(included))
                throw new InvalidDataException("所选文件有变化，请重新分析。");
            return await Owner.Trial.Preview(host, host.ForCurrent("batch-review") with { Workflows = workflows }, pending,
                (BatchCore.Content as CoreNotice)?.Body, BatchEncoder.Content as string);
        }
        catch (Exception ex) { BatchSummary.Text = ex.Message; return null; }
    }
}

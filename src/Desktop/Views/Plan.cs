using System.Windows;
using System.Windows.Controls;

namespace Hub;

public partial class MainWindow
{
    private Inventory? preview;
    private PlanOptions? calculated;
    private readonly List<CheckBox> choices = [];
    private string caveats = "";

    private void OpenPlanner(object sender, RoutedEventArgs e) => PlanNav.IsChecked = true;

    private void ResetPlan(Inventory snapshot)
    {
        Picks.Children.Clear();
        choices.Clear();
        PickSearch.Clear();
        Manual.Clear();
        Extras.IsChecked = true;
        foreach (var plugin in snapshot.Data.Plugins.Where(p => p.Enabled))
        {
            var box = new CheckBox
            {
                Content = new TextBlock { Text = plugin.Name, TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxWidth = 173, FontSize = 13 },
                Tag = plugin.Name, ToolTip = plugin.Name, MinHeight = 31
            };
            box.Click += PlanChanged;
            choices.Add(box);
            Picks.Children.Add(box);
        }
        ClearEstimate();
    }

    private void PickFilter(object sender, TextChangedEventArgs e)
    {
        foreach (var box in choices)
            box.Visibility = ((string)box.Tag).Contains(PickSearch.Text.Trim(), StringComparison.OrdinalIgnoreCase)
                ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PlanChanged(object sender, RoutedEventArgs e) => ClearEstimate();

    private void ClearEstimate()
    {
        if (PlanTable == null || PlanEvidence == null) return;
        preview = null;
        calculated = null;
        caveats = "";
        RunPlan.Content = $"计算预览  ·  {choices.Count(x => x.IsChecked == true)} 个插件";
        PlanTotal.Text = "按所选组合重新计算";
        PlanHint.Text = Extras.IsChecked == true ? "不选插件时只计算本体。额外保留的包会带上自己的依赖。"
            : "省略模板后，部分核心版本会报告模板缺失。";
        PlanTable.ItemsSource = null;
        PlanEvidence.Text = "清单只决定新工作区带入的内容，不会影响原环境。";
        PlanEmpty.Text = "点击「计算预览」查看结果";
        PlanEmpty.Visibility = Visibility.Visible;
    }

    private async void Preview(object sender, RoutedEventArgs e) => await CalculatePlan();

    private async Task CalculatePlan()
    {
        if (report == null || active != null) return;
        string[] selected = choices.Where(c => c.IsChecked == true).Select(c => (string)c.Tag).ToArray();
        string[] extra = Manual.Text.Split([',','，',' ','\t'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var plan = new PlanOptions(selected, extra, Extras.IsChecked == true);
        ClearEstimate();
        using var cancel = new CancellationTokenSource();
        active = cancel;
        Planner.IsEnabled = Refresh.IsEnabled = false;
        Busy.Visibility = Visibility.Visible;
        Status.Visibility = Visibility.Collapsed;
        PlanTotal.Text = "正在计算依赖和体积…";
        PlanEmpty.Text = "正在读取安装记录";
        try
        {
            var result = await Ipc.Scan(report.Root, cancel.Token, plan);
            cancel.Token.ThrowIfCancellationRequested();
            preview = result;
            calculated = plan;
            var items = result.Data.Packages;
            var keep = items.Where(p => p.Required).ToArray();
            int unknown = items.Count(p => p.RecordBytes == null && p.Version != "");
            var total = items.Sum(p => p.RecordBytes ?? 0);
            var used = keep.Sum(p => p.RecordBytes ?? 0);
            var skip = items.Length - keep.Length;
            string estimate = total == 0 ? "记录不足" :
                $"{Package.FormatSize(total)}  →  {Package.FormatSize(used)}";
            PlanTotal.Text = estimate + (unknown == 0 ? "" : "  ·  部分已知");
            var warnings = new List<string>(result.Data.Notes);
            if (!plan.IncludeResources) warnings.Insert(0, "未选择本体资源，工作流模板与离线文档可能不可用。");
            if (unknown > 0) warnings.Insert(0, $"{unknown} 个已装包无法估计体积。");
            caveats = string.Join("\n", warnings);
            int issues = keep.Count(p => p.Problem);
            PlanHint.Text = $"需 {keep.Length} 个包  ·  不带入 {skip} 个  ·  {issues} 项待核对  ·  {warnings.Count} 条说明"
                + (plan.IncludeResources ? "" : "\n已省略模板与文档，可能出现模板缺失提示。");
            KeepFilter.SelectedIndex = 0;
            PlanSearch.Clear();
            UpdateResults();
        }
        catch (Exception ex)
        {
            ClearEstimate();
            PlanHint.Text = ex is OperationCanceledException ? "已取消本次计算。" : $"未生成预览。{ex.Message}";
        }
        finally
        {
            active = null;
            Planner.IsEnabled = Refresh.IsEnabled = true;
            Busy.Visibility = Visibility.Collapsed;
            if (last is { } next && report == null) _ = RefreshSelection(next);
        }
    }

    private void PlanFilter(object sender, RoutedEventArgs e)
    {
        if (preview != null) UpdateResults();
    }

    private void UpdateResults()
    {
        if (preview == null) return;
        string query = PlanSearch.Text.Trim();
        bool Matches(string text) => text.Contains(query, StringComparison.OrdinalIgnoreCase);
        var visible = preview.Data.Packages.Where(p => KeepFilter.SelectedIndex switch
        {
            1 => !p.Required,
            2 => p.Required && p.Problem,
            _ => p.Required
        }).Where(p => Matches(p.Name) || p.Owners.Any(Matches)).OrderByDescending(p => p.RecordBytes).ToArray();
        PlanTable.ItemsSource = visible;
        PlanEmpty.Visibility = visible.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        PlanEmpty.Text = "没有符合条件的包";
        PlanTable.SelectedIndex = visible.Length > 0 ? 0 : -1;
        if (visible.Length > 0) PlanTable.ScrollIntoView(visible[0]);
        ExplainPlan();
    }

    private void PlanDetails(object sender, SelectionChangedEventArgs e) => ExplainPlan();

    private void ExplainPlan()
    {
        if (PlanEvidence == null || preview == null) return;
        string detail = "";
        if (PlanTable.SelectedItem is Package p)
            detail = p.Required ? string.Join("\n", p.Conflict.Concat(p.Paths).Distinct())
                                 : $"{p.Name}  ·  所选组合没有声明对它的依赖，留在原环境。";
        PlanEvidence.Text = string.Join("\n", new[] {caveats, detail}.Where(s => s != ""));
        PlanEvidence.ScrollToHome();
    }
}

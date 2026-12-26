using Microsoft.Win32;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;

namespace Hub;

public partial class TrialDrawer : UserControl
{
    private enum Screen { Details, Resolving, Confirm, Installing, Failed, Complete }
    private MainWindow Main => (MainWindow)Window.GetWindow(this);
    private WorkspacePage host = null!;
    private Screen screen;
    private WorkflowChoice? choice;
    private WorkspaceRequest? reviewed;
    private BatchReview? plan;
    private int pendingItems;
    private string? coreNotice;
    private string? encoderNotice;
    private string? local, completedId, previewControl;
    private bool cancelled;
    private System.Windows.IInputElement? previousFocus;
    private static Visibility Show(bool on) => on ? Visibility.Visible : Visibility.Collapsed;

    public TrialDrawer() => InitializeComponent();

    private void ShowPanel(WorkspacePage page)
    {
        host = page;
        previousFocus = System.Windows.Input.Keyboard.FocusedElement;
        Main.Shell.IsEnabled = false;
        Visibility = Visibility.Visible;
        Source.Text = "来源    " + host.CurrentName;
        Badge.Text = "预览不修改工作区";
        completedId = null;
        cancelled = false;
        Scroll.ScrollToHome();
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        var slide = new DoubleAnimation(26, 0, TimeSpan.FromMilliseconds(180)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        BeginAnimation(OpacityProperty, fade);
        SheetOffset.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty, slide);
        CloseButton.Focus();
    }

    private void Panel(Screen state, string title, string primary, string secondary = "返回调整")
    {
        screen = state;
        bool dialog = state is Screen.Complete or Screen.Failed or Screen.Resolving or Screen.Installing;
        Sheet.HorizontalAlignment = dialog ? HorizontalAlignment.Center : HorizontalAlignment.Right;
        Sheet.VerticalAlignment = dialog ? VerticalAlignment.Center : VerticalAlignment.Stretch;
        Sheet.CornerRadius = dialog ? new CornerRadius(12) : new CornerRadius(12, 0, 0, 12);
        Footer.CornerRadius = dialog ? new CornerRadius(0, 0, 12, 12) : new CornerRadius(0, 0, 0, 12);
        Success.Visibility = Metrics.Visibility = Show(state == Screen.Complete);
        SourceLine.Visibility = Step.Visibility = Explain.Visibility = Show(state != Screen.Complete);
        Stats.ItemsSource = null;
        Heading.Text = title;
        Editor.Visibility = Show(state == Screen.Details);
        Plan.Visibility = Show(state == Screen.Confirm);
        ProgressArea.Visibility = Show(state is not (Screen.Details or Screen.Confirm));
        Progress.Visibility = Show(state is Screen.Resolving or Screen.Installing);
        Progress.IsIndeterminate = true;
        Aux.Visibility = Show(state == Screen.Failed && reviewed != null);
        Primary.Content = primary;
        Primary.Visibility = Show(primary != "");
        Primary.IsEnabled = true;
        Secondary.Content = secondary;
        Secondary.Visibility = Visibility.Visible;
        Secondary.IsEnabled = true;
        CloseButton.IsEnabled = state is not (Screen.Resolving or Screen.Installing);
        Warn("");
        Scroll.ScrollToHome();
    }

    private void Warn(string message)
    {
        Error.Text = message;
        Alert.Visibility = Show(message.Length > 0);
    }

    internal void Detail(WorkspacePage page, WorkflowChoice row)
    {
        ShowPanel(page);
        choice = row;
        Panel(Screen.Details, row.Name, row.Selectable ? "保存来源" : "知道了", "返回");
        Badge.Text = row.Category;
        Purpose.Text = row.Subtitle;
        Evidence.Text = row.Evidence;
        Fields.Visibility = Show(row.Selectable);
        Repo.Text = row.Repo ?? "";
        Commit.Text = row.Ref ?? "";
        ChangeLocal(row.Local);
        Lookup.Visibility = Show(row.Item.Search != null || row.Item.Component != null);
        Lookup.Content = row.Item.Component != null ? "查看已安装版本" : "在插件页查找";
    }

    private void ChangeLocal(string? file)
    {
        local = file;
        Repo.IsEnabled = Commit.IsEnabled = file == null;
        Local.Text = local ?? "";
        ResetFile.Visibility = Show(file != null);
    }

    private void ChooseFolder(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择含 __init__.py 的本地插件目录" };
        if (dialog.ShowDialog(Main) == true) ChangeLocal(dialog.FolderName);
    }

    private void ChooseZip(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "选择本地插件压缩包", Filter = "插件 ZIP|*.zip" };
        if (dialog.ShowDialog(Main) == true) ChangeLocal(dialog.FileName);
    }

    private void ClearLocal(object sender, RoutedEventArgs e) => ChangeLocal(null);

    private void SaveSource()
    {
        if (choice is not { Selectable: true })
        {
            TryClose();
            return;
        }
        if (local == null)
        {
            if (!Regex.IsMatch(Repo.Text.Trim(), @"^(?:https://)?(?:github\.com/)?[A-Za-z0-9][A-Za-z0-9-]{0,38}/[A-Za-z0-9_.-]{1,104}/?$"))
            {
                Warn("请填写 GitHub 仓库或选择本机来源。");
                return;
            }
            if (!Regex.IsMatch(Commit.Text.Trim(), @"^(?:[0-9a-fA-F]{40})?$"))
            {
                Warn("请填完整的 40 位提交号，或留空以使用预览时的最新提交。");
                return;
            }
        }
        Main.Flows.SetSource(choice, local == null ? Repo.Text : null, local == null ? Commit.Text : null, local);
        choice.Picked = true;
        TryClose();
    }

    internal void NavigateSource()
    {
        if (choice == null) return;
        var finding = choice.Item;
        TryClose();
        Main.ShowSource(finding);
    }

    private void Follow(object sender, RoutedEventArgs e) => NavigateSource();

    private void Update(Transfer t)
    {
        if (cancelled) return;
        Step.Text = t.Stage;
        string size = t.Size > 0 ? $"  ·  {100d * t.Offset / t.Size:F0}%" : "";
        string total = t.Total > 0 ? $"已校验 {t.Done} / {t.Total} 个包" : "";
        var fields = new[] { t.Item + size, t.Source, total,
            t.Received > 0 ? "已接收 " + Package.FormatSize(t.Received) : "" };
        Explain.Text = string.Join("   ·   ", fields.Where(f => f.Length > 0));
        Progress.IsIndeterminate = t.Total == 0 || t.Done == t.Total || t.Size == 0;
        if (!Progress.IsIndeterminate) Progress.Value = 100d * t.Done / t.Total;
    }

    internal async Task<BatchReview?> Preview(WorkspacePage page, WorkspaceRequest request, int pendingBatch = 0,
        string? coreNotice = null, string? encoderNotice = null)
    {
        ShowPanel(page);
        reviewed = null;
        plan = null;
        Panel(Screen.Resolving, "预览变更", "", "取消解析");
        Step.Text = "核对来源与依赖";
        pendingItems = request.Workflow?.Pending ?? pendingBatch;
        this.coreNotice = coreNotice;
        this.encoderNotice = encoderNotice;
        Explain.Text = request.Workflows is { } files ? $"正在合并 {files.Length} 份工作流的插件与 Python 依赖…" :
            $"正在读取 {request.Choices!.Length} 个插件的声明…";
        Hint.Text = "仅解析与缓存源码，不运行插件。原工作区保持不变。";
        host.Previewing = true;
        host.Render();
        try
        {
            var network = host.SaveSettings() with { Task = Guid.NewGuid().ToString("N") };
            previewControl = Path.Combine(host.Library, "ComfyUI-HubData", ".task-" + network.Task);
            var data = await Ipc.Work(request with { Network = network }, Update);
            if (cancelled) return null;
            if (host.Item is not { } current || current.Current != request.Expected || current.Id != request.Workspace)
                throw new InvalidDataException("工作区已变化，请重新检查工作流。");
            plan = data.Result?.Batch ?? throw new InvalidDataException("未收到安装清单。");
            reviewed = request;
            DisplayPlan(plan);
            return plan;
        }
        catch (Exception ex)
        {
            if (!cancelled) Failed("未能生成预览", ex.Message);
            return null;
        }
        finally
        {
            host.Previewing = false;
            host.Render();
            if (cancelled)
            {
                if (previewControl != null)
                    try { File.Delete(previewControl); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                screen = Screen.Failed;
                TryClose();
            }
            previewControl = null;
        }
    }

    private void DisplayPlan(BatchReview value)
    {
        string baseName = host.CurrentName ?? "工作区";
        if (baseName.Length > 47) baseName = baseName[..47];
        string unique = baseName + " · 副本";
        int index = 1;
        while (host.CurrentCatalog.Workspaces.Any(w => string.Equals(w.Name, unique, StringComparison.OrdinalIgnoreCase)))
            unique = baseName + " · 副本 " + (++index);
        Panel(Screen.Confirm, "补齐工作流依赖", "安装到当前工作区");
        Destination.SelectedIndex = 0;
        VerifyCopy.Visibility = Show(reviewed?.Workflows == null);
        VerifyCopy.IsEnabled = reviewed?.Workflows == null;
        ManageLocal.IsChecked = false;
        NewName.Text = unique;
        PluginGroup.Header = $"插件    +{value.Plugins.Length}";
        PluginGroup.IsExpanded = value.Issues.Length == 0;
        Plugins.ItemsSource = value.Plugins;
        PackageGroup.Header = value.Issues.Length > 0 ? "Python 包    ·    解析未完成" : $"Python 包    +{value.Packages.Count(p => p.Added)}";
        PackageGroup.IsExpanded = false;
        ShowExisting.IsChecked = false;
        RenderPackages(this, new());
        var group = host.ActiveRuntime!;
        Layers.Text = $"ComfyUI {group.Core}\nPython {group.Python}  ·  PyTorch {group.Torch}\n" +
            $"复用 {group.Packages.Count} 个共享包，保留原有 {host.Item!.Active.Packages.Count} 个私有包。";
        SizeInfo.Text = value.Issues.Length > 0 ? "请返回调整插件来源、版本或勾选范围，再重新预览。" :
            $"预计下载 {Package.FormatSize(value.DownloadBytes)}    ·    建议预留 {Package.FormatSize(value.Required)}";
        int pending = pendingItems;
        var summary = value.Packages.Where(p => p.Added && p.Owners.Length > 1)
            .Select(p => $"{p.Name} 由 {p.Owners.Length} 个插件共用，仅安装一份。");
        Warnings.Text = string.Join("\n", summary.Concat(value.Warnings).Prepend(pending > 0 ?
            $"仍有 {pending} 项未纳入本次安装。" : "").Prepend(coreNotice == null ? "" :
            $"仅补装插件和 Python 包，本体版本保持不变。\n{coreNotice}").Prepend(encoderNotice ?? "")
            .Where(x => x.Length > 0));
        ValidateName();
    }

    private void NameChanged(object sender, TextChangedEventArgs e) { if (screen == Screen.Confirm) ValidateName(); }
    private void DestinationChanged(object sender, SelectionChangedEventArgs e)
    {
        if (screen == Screen.Confirm) ValidateName();
    }
    private void ValidateName()
    {
        if (plan == null || reviewed == null) return;
        bool current = Destination.SelectedIndex == 0, trial = Destination.SelectedIndex == 2;
        CopyLabel.Visibility = NewName.Visibility = Show(!current);
        ManageLocal.Visibility = Show(!trial && (reviewed.Choices?.Any(c => c.Local != null) == true ||
            reviewed.Workflows?.Any(f => f.Choices.Any(c => c.Local != null)) == true));
        InstallNote.Text = trial ? "将执行插件代码，检查节点注册和选项，不提交生成任务。" :
            (current ? $"安装到「{host.CurrentName}」。可通过快照恢复。" : "保留原工作区。") +
            "仅核对依赖，节点和画布待启动验证。";
        if (reviewed.Workflows is { } flows)
            InstallNote.Text = $"合并 {flows.Length} 份工作流   ·   {string.Join("、", flows.Take(3).Select(f => f.File))}" +
                (flows.Length > 3 ? " 等" : "") + "\n" + InstallNote.Text;
        Primary.Content = current ? "安装到当前工作区" : trial ? "试装并启动验证" : "安装到副本";
        var name = NewName.Text.Trim();
        string error = plan.Issues.Length > 0 ? string.Join("\n", plan.Issues) :
            host.IsServing(reviewed.Workspace!) ? "请先停止当前工作区的服务。" :
            current ? "" :
            name.Length == 0 || name is "纯净工作区" or "常用工作区" ? "请为副本填写一个独立的名称。" :
            host.CurrentCatalog.Workspaces.Any(w => w.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) ?
            "工作区名称已使用，请换一个名称。" : "";
        Warn(error);
        Primary.IsEnabled = error == "" && plan.Id.Length > 0 && !(trial && reviewed.Workflows != null);
        Badge.Text = plan.Issues.Length > 0 ? "暂不能安装" : trial ? "将启动验证" : "不启动服务";
    }

    private void RenderPackages(object sender, RoutedEventArgs e)
    {
        Packages.ItemsSource = plan?.Packages.Where(p => p.Added || ShowExisting.IsChecked == true)
            .OrderByDescending(p => p.Added).ThenByDescending(p => p.Owners.Length).ThenBy(p => p.Name);
    }

    internal async Task Install()
    {
        if (screen != Screen.Confirm || plan == null || reviewed == null) return;
        ValidateName();
        if (!Primary.IsEnabled || host.Running || host.Checking) return;
        bool current = Destination.SelectedIndex == 0, trial = Destination.SelectedIndex == 2;
        string? name = current ? null : NewName.Text.Trim();
        var request = new WorkspaceRequest(host.Library, current ? "flow-apply" : trial ? "trial" : "flow-copy",
            Name: name, Workspace: reviewed.Workspace, Expected: reviewed.Expected, Review: plan.Id,
            ManageLocal: !trial && ManageLocal.IsChecked == true);
        Panel(Screen.Installing, trial ? "在副本中试装" : "正在补齐工作流依赖", "", "取消安装");
        Step.Text = current ? "正在保存快照" : "正在创建副本";
        Explain.Text = name ?? host.CurrentName;
        Hint.Text = trial ? "核验共享环境和私有包后，临时启动 ComfyUI 检查节点、选项和前端扩展。" :
            "核验共享环境和私有包，不启动 ComfyUI。";
        host.JobUpdated += Update;
        try
        {
            bool ok = await host.Apply(request, trial ? "试装完成，原工作区保持不变。" : "已安装，待启动验证。");
            var created = host.CurrentCatalog.Workspaces.FirstOrDefault(w => current ? w.Id == reviewed.Workspace : w.Name == name);
            if (!trial)
            {
                if (!ok || created == null) { Failed(cancelled ? "已取消安装" : "安装未完成", host.LastMessage); return; }
                completedId = current ? null : created.Id;
                Panel(Screen.Complete, "已安装，待启动验证", current ? "完成" : "切换到副本", "留在当前工作区");
                Secondary.Visibility = Show(!current);
                Succeeded.Text = $"已补齐「{created.Name}」所选依赖。" + (current ? "已保存安装前快照。" : "原工作区保持不变。");
                Stats.ItemsSource = new Dictionary<string, string> {
                    ["新增插件"] = $"{plan.Plugins.Length} 个", ["新增私有包"] = $"{plan.Packages.Count(p => p.Added)} 个" };
                Hint.Text = "未启动 ComfyUI。节点注册、选项与画布效果待验证。";
                if (pendingItems > 0 || encoderNotice != null)
                    Warn((pendingItems > 0 ? $"另有 {pendingItems} 项未纳入本次安装。" : "") +
                        (coreNotice == null ? "" : "本体版本仍需单独核对。") +
                        (encoderNotice == null ? "" : "请回到工作流检查视频编码器。"));
                return;
            }
            if (!ok || created?.Active.Trial is not { } result)
            {
                Failed(cancelled ? "已取消试装" : "试装未完成", host.LastMessage);
                return;
            }
            completedId = created.Id;
            Panel(Screen.Complete, "副本验证完成", "切换到副本", "留在原工作区");
            Succeeded.Text = $"已创建「{created.Name}」。原工作区和历史快照保持不变。";
            var summary = new Dictionary<string, string>
            {
                ["新增插件"] = $"{plan.Plugins.Length} 个",
                ["新增私有包"] = $"{plan.Packages.Count(p => p.Added)} 个",
                ["服务注册"] = $"{result.Registered:N0} 种节点",
                ["工作流后端节点"] = $"{result.Matched} / {reviewed.Workflow!.Nodes.Length}",
                ["已核对选项"] = $"{result.Options} / {reviewed.Workflow.Options.Length}"
            };
            if (result.Extensions > 0) summary["画布控件"] = "已找到扩展，待手动试用";
            Stats.ItemsSource = summary;
            string details = result.Extensions > 0 ? $"已加载 {result.Extensions} 组前端扩展，画布控件请在浏览器中确认。\n" : "";
            Hint.Text = details + "临时服务已停止。模型由你选择，未提交生成任务。";
            if (result.Missing.Length > 0 || result.Pending > 0)
                Warn($"本次只验证所选插件。原清单有 {result.Pending} 项未纳入。 " +
                    (result.Missing.Length > 0 ? "仍需核对 " + string.Join("、", result.Missing.Take(12)) : ""));
        }
        catch (Exception ex) { Failed("安装未完成", ex.Message); }
        finally { host.JobUpdated -= Update; }
    }

    private void Failed(string title, string message)
    {
        Panel(Screen.Failed, title, "", "返回调整");
        Badge.Text = "原工作区未切换";
        Step.Text = "请核对来源和版本";
        Explain.Text = reviewed != null ? "可在下载中心查看任务记录。" : "没有执行安装。";
        Hint.Text = "";
        Warn(message);
    }

    private async void DoAction(object sender, RoutedEventArgs e)
    {
        if (screen == Screen.Details) SaveSource();
        else if (screen == Screen.Confirm) await Install();
        else if (screen == Screen.Complete && completedId == null) TryClose();
        else if (screen == Screen.Complete) SwitchToCopy();
    }

    internal void SwitchToCopy()
    {
        if (screen != Screen.Complete || completedId == null) return;
        var workspace = completedId;
        TryClose();
        host.SelectWorkspace(workspace);
        Main.OpenWorkflows();
    }

    private void GoDownloads(object sender, RoutedEventArgs e) { TryClose(); Main.GoTo(Main.QueueNav); }
    private void Back(object sender, RoutedEventArgs e)
    {
        if (screen is not (Screen.Resolving or Screen.Installing)) { TryClose(); return; }
        if (screen == Screen.Resolving && previewControl != null)
        {
            try
            {
                WorkspacePage.PublishCommand(previewControl, "cancel");
            }
            catch (Exception ex) { Warn(ex.Message); return; }
        }
        else host.CancelTransfer();
        cancelled = true;
        Secondary.IsEnabled = false;
        Step.Text = "正在取消";
        Explain.Text = "等待当前步骤结束并清理临时文件…";
    }

    internal void TryClose()
    {
        if (screen is Screen.Resolving or Screen.Installing) return;
        Visibility = Visibility.Collapsed;
        Main.Shell.IsEnabled = true;
        host.Render();
        if (previousFocus is UIElement { IsVisible: true, IsEnabled: true } button) button.Focus();
        previousFocus = null;
    }
}

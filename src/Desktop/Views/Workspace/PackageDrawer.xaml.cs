using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Hub;

public partial class PackageDrawer : UserControl
{
    private MainWindow Main => (MainWindow)Window.GetWindow(this);
    private WorkspacePage Host => Main.WorkspaceView;
    private WorkspaceRequest? request;
    private string? control;
    private bool remove;
    internal PackageReview? Pending { get; private set; }

    public PackageDrawer() => InitializeComponent();

    internal void Open(string text = "", bool removing = false, string? artifact = null)
    {
        if (Host.Running || Host.Checking || Host.Item is not { } workspace || Host.IsServing(workspace.Id)) return;
        remove = removing;
        request = Host.ForCurrent("package-review") with { Component = removing ? "remove" : null, Ref = artifact };
        Main.Shell.IsEnabled = false;
        Host.Previewing = true;
        Host.Render();
        Visibility = Visibility.Visible;
        Heading.Text = removing ? "移出手动安装的包" : artifact == null ? "按包名安装" : "从仓库安装 Python 包";
        Prompt.Text = removing ? "要移出的手动要求" : "包名与版本条件";
        Target.Text = workspace.Name;
        Target.ToolTip = workspace.Name;
        Runtime.Text = Host.ActiveRuntime?.Label;
        Guide.Text = removing ? "仍被本体或其他插件依赖的包会保留。确认前请核对将移出的间接依赖。" :
            artifact != null ? "已选择仓库版本。Python、PyTorch 或依赖不兼容时会停止安装。" :
            "每次输入一个包名，可指定版本范围，如 humanize>=4.12,<5。只接受 Windows 兼容的 wheel 包。";
        Input.Text = text;
        Input.IsEnabled = !remove && artifact == null;
        Reset();
        Sheet.ScrollToHome();
        if (Input.IsEnabled) { Input.Focus(); Input.CaretIndex = text.Length; }
        else Next.Focus();
    }

    private void Reset()
    {
        Pending = null;
        SaveOnly.Visibility = ReviewArea.Visibility = Status.Visibility = Visibility.Collapsed;
        Next.Content = "预览变更";
        Next.IsEnabled = !string.IsNullOrWhiteSpace(Input.Text);
    }

    private void Edit(object sender, TextChangedEventArgs e)
    {
        if (Next != null && Status != null && ReviewArea != null) Reset();
    }

    private void Message(string text, bool error = false)
    {
        Status.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        Status.Text = text;
        Status.Foreground = error ? Brushes.Firebrick : Brushes.DarkSlateGray;
    }

    private async void InputKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Pending == null && Next.IsEnabled)
        {
            e.Handled = true;
            await Preview();
        }
    }

    private async void Proceed(object sender, RoutedEventArgs e)
    {
        if (Pending is null) await Preview();
        else await Confirm();
    }

    internal async Task Preview()
    {
        if (request == null || control != null || !Next.IsEnabled) return;
        Busy.Visibility = Visibility.Visible;
        Next.IsEnabled = Input.IsEnabled = Dismiss.IsEnabled = false;
        Back.Content = "取消预览";
        Message("正在核对版本、依赖和磁盘空间…");
        try
        {
            var network = Host.SaveSettings() with { Task = Guid.NewGuid().ToString("N") };
            control = Path.Combine(Host.Library, "ComfyUI-HubData", ".task-" + network.Task);
            var data = await Ipc.Work(request with { Name = Input.Text.Trim(), Network = network },
                t => Message($"{t.Stage}   {t.Item}"));
            if (!Back.IsEnabled) { Message("预览已取消。"); return; }
            var plan = data.Result?.Package ?? throw new InvalidDataException("未返回依赖预览，请重试。");
            Pending = plan;
            Message("");
            Headline.Text = plan.Name + (remove ? "  ·  移出手动要求" : "  ·  " + plan.Target);
            var owners = plan.Owners;
            Ownership.Text = (plan.Installed.Length == 0 ? "尚未安装" : "已安装 " + plan.Installed) +
                (owners.Length == 0 ? "   ·   暂无其他已知依赖方" : "   ·   依赖方  " + string.Join("、", owners));
            Changes.ItemsSource = plan.Changes;
            ChangeList.Visibility = plan.Changes.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            SaveOnly.Visibility = !remove && plan.Changes.Any(c => !c.Cached) ? Visibility.Visible : Visibility.Collapsed;
            string transfer = plan.DownloadBytes > 0 ? "下载 " + Package.FormatSize(plan.DownloadBytes) : "无需下载";
            Totals.Text = $"变更 {plan.Changes.Length} 项    ·    {transfer}" +
                $"    ·    预计需可用空间 {Package.FormatSize(plan.Required)}";
            Impact.Text = (remove ? (plan.Target.Length == 0 ? "将移出以上依赖，可通过快照恢复。" :
                    "取消手动要求，已有依赖仍需此包，会保留当前版本。") :
                plan.Shared && plan.Changes.Length > 0 ? "将为此工作区创建独立的依赖版本，其他工作区继续使用原文件。" :
                plan.Changes.Length == 0 ? "现有版本满足条件，只记录手动要求和保护标记。" :
                "新包只装入这个工作区，手动安装的包默认受保护。") +
                (plan.Possible.Length > 0 ? "\n新版若不再需要下列依赖，且没有其他引用，将从新版本移出。\n" +
                    string.Join("、", plan.Possible) : "") +
                "\n应用前自动保存快照。验证会运行 Python，请确认来源可信。";
            Next.Content = remove ? "确认移出" : "确认安装";
            ReviewArea.Visibility = Visibility.Visible;
        }
        catch (Exception ex) { Message(ex.Message, true); }
        finally
        {
            try { if (control != null) File.Delete(control); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            control = null;
            Busy.Visibility = Visibility.Collapsed;
            Back.Content = "取消";
            Back.IsEnabled = Next.IsEnabled = Dismiss.IsEnabled = true;
            Input.IsEnabled = !remove && request.Ref == null;
        }
    }

    private async void Download(object sender, RoutedEventArgs e) => await Confirm(true);

    internal async Task<bool> Confirm(bool downloadOnly = false)
    {
        if (Pending is not { } plan || request == null || control != null) return false;
        if (Host.Item?.Id != request.Workspace || Host.Item?.Current != request.Expected)
        {
            Message("工作区已变化，请返回后重新预览。", true);
            return false;
        }
        var action = request with { Action = downloadOnly ? "package-add" : "package-apply", Review = plan.Id,
            Name = remove ? "移出 " + plan.Name : plan.Request };
        Close();
        Main.GoTo(Main.QueueNav);
        return await Host.Apply(action, downloadOnly ? "安装包已存入资源仓库，工作区保持原样。" :
            $"已更新「{Target.Text}」的 Python 包，变更前的快照已保存。");
    }

    private void Exit(object sender, RoutedEventArgs e) => Close();
    internal void Close()
    {
        if (control != null)
        {
            try
            {
                WorkspacePage.PublishCommand(control, "cancel");
                Back.IsEnabled = false;
                Message("正在停止预览…");
            }
            catch (Exception ex) { Message(ex.Message, true); }
            return;
        }
        Visibility = Visibility.Collapsed;
        Pending = null;
        request = null;
        Main.Shell.IsEnabled = true;
        Host.Previewing = false;
        Host.Render();
    }
}

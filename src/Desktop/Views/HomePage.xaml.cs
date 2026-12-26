using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.IO;

namespace Hub;

public partial class HomePage : UserControl
{
    private bool updating;
    private Preferences? lastSettings;
    private string? revision;
    private MainWindow WindowHost => (MainWindow)Window.GetWindow(this);
    private WorkspacePage Host => WindowHost.WorkspaceView;
    internal LaunchProfile SelectedProfile => Profile.SelectedItem as LaunchProfile ?? LaunchProfile.Defaults[0];

    internal sealed record WorkspaceCard(WorkspaceItem Space, string Detail, string Status, string Action,
        bool Enabled, bool Selected, bool Online, bool Problem, string Hint, bool LastOpened)
    {
        public string Accessible => $"{Space.Name}，{Status}，{(LastOpened ? BrowserLabel + "，" : "")}{Action}";
        public override string ToString() => Accessible;
        public string BrowserLabel => LastOpened ? "上次打开网页" : "";
        public string Background => Selected ? "#F2F8FF" : "#FFFFFF";
        public string Border => Selected ? "#96C5F3" : "#DBE5EE";
        public string Tint => Online ? "#D9F5E7" : Problem ? "#FFF0D9" : "#E8F0FA";
        public string Ink => Online ? "#086844" : Problem ? "#8F4600" : "#33536F";
    }

    public HomePage() => InitializeComponent();

    internal void Render(WorkspacePage host, Inventory? report)
    {
        updating = true;
        var workspace = host.Item;
        var runtime = host.ActiveRuntime;
        var config = host.Settings.Saved;
        var cat = host.CurrentCatalog;
        if (host.Library != null) LoadProjects(host.Library);
        Work.ItemsSource = cat.Workspaces;
        Work.SelectedItem = workspace;
        Work.IsEnabled = !host.Running && !host.Checking;
        if (!ReferenceEquals(config, lastSettings))
        {
            Profile.ItemsSource = config.Options;
            Profile.SelectedIndex = config.Selected;
            lastSettings = config;
        }
        bool ready = workspace != null && runtime != null;
        LaunchRow.Visibility = Work.Visibility = RecentPane.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
        Title.Visibility = ready ? Visibility.Collapsed : Visibility.Visible;
        Hero.Visibility = Welcome.Visibility = ready ? Visibility.Collapsed : Visibility.Visible;
        LaunchPane.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
        Notice.Text = host.ReadError ?? "";
        Adapter.Text = host.HardwareTitle.Text;
        Hardware.Text = host.GpuInfo.Text;
        if (host.Recommended is { } recommended)
            Hardware.Text += "    ·    新装建议 " + HardwareReport.Label(recommended);
        if (workspace == null || runtime == null)
        {
            revision = null;
            ClearRecent();
            ShowFirstInstall(host.InstallingName);
            StateDot.Fill = new SolidColorBrush(Color.FromRgb(0, 103, 192));
            StateBadge.Background = new SolidColorBrush(Color.FromRgb(216, 235, 252));
            State.Foreground = new SolidColorBrush(Color.FromRgb(32, 74, 115));
            Cards.ItemsSource = null;
            PythonStatus.Text = host.PythonSummary;
            Welcome.IsEnabled = !host.Running && host.ReadError == null;
        }
        else
        {
            var active = workspace.Active.Sources["ComfyUI"].Label;
            var versions = (cat.Cores?.Values.Select(pin => pin.Label) ?? cat.Groups.Select(g => g.Core))
                .Prepend(active).Distinct().ToArray();
            bool switched = revision != workspace.Current;
            if (switched)
            {
                revision = workspace.Current;
                ReloadRecent();
                Notice.Text = "";
            }
            if (switched || !Core.Items.Cast<string>().SequenceEqual(versions))
            {
                var chosen = Core.SelectedItem as string;
                Core.ItemsSource = versions;
                Core.SelectedItem = !switched && chosen != null && versions.Contains(chosen) ? chosen : active;
            }
            Title.Text = workspace.Name;
            Title.ToolTip = workspace.Name;
            int plugins = workspace.Active.Sources.Count - 1;
            int packages = workspace.Active.Packages.Count + runtime.Packages.Count;
            Summary.Text =
                $"{plugins} 个插件    ·    {packages} 个 Python 包" +
                (report == null ? "" : report.Data.Packages.Count(p => p.Problem) is > 0 and var count
                    ? $"    ·    {count} 项包依赖待核对" : "    ·    已装包未发现依赖问题");
            Summary.ToolTip = Summary.Text;
        }
        updating = false;
        UpdateLaunch();
    }

    private void Workflows(object sender, RoutedEventArgs e) => WindowHost.OpenWorkflows();

    private void UpdateLaunch()
    {
        if (updating || Window.GetWindow(this) is not MainWindow host || host.WorkspaceView.Item is not { } item ||
            Host.ActiveRuntime is not { } runtime) return;
        bool otherCore = (string?)Core.SelectedItem != item.Active.Sources["ComfyUI"].Label;
        bool serving = host.Run.Active;
        bool busy = Host.Running || Host.Checking;
        Core.IsEnabled = !busy && !serving;
        var issue = Host.RuntimeProblem(item) ?? SelectedProfile.Problem(runtime, item.Active);
        Profile.IsEnabled = !busy && !serving;
        var settings = Host.Settings.Saved;
        Attention.Text = LaunchProfile.AttentionOptions[SelectedProfile.Attention];
        Attention.ToolTip = Attention.Text;
        RunHint.Visibility = Visibility.Visible;
        RunHint.Text = serving ? $"「{host.Run.DisplayName}」{host.Run.Phase}。切换工作区不会中止服务。" :
            otherCore ? "先核对前端和依赖变化，确认后为当前工作区准备新版本。" :
            issue ?? $"{(settings.Port == 0 ? "自动分配端口" : "端口 " + settings.Port)}    ·    " +
            (settings.Browser ? "自动打开浏览器" : "手动打开浏览器") + "    ·    " +
            "注意力后端 " + LaunchProfile.AttentionOptions[SelectedProfile.Attention];
        var cards = Host.CurrentCatalog.Workspaces.Select(w => CardFor(w, busy, otherCore))
            .Where(c => StatusFilter.SelectedIndex != 1 || c.Online)
            .OrderByDescending(c => c.Online).ThenByDescending(c => c.LastOpened).ToArray();
        WorkspaceCount.Text = $"我的工作区   {cards.Length}";
        bool selectedVisible = cards.Any(c => c.Selected);
        LaunchPane.Visibility = RecentPane.Visibility = selectedVisible ? Visibility.Visible : Visibility.Collapsed;
        NoService.Visibility = selectedVisible ? Visibility.Collapsed : Visibility.Visible;
        NoService.Text = cards.Length == 0 ? "暂无已就绪的工作区。选择「全部工作区」可查看启动进度。" :
            $"点上方「{cards[0].Space.Name}」的名称，查看该工作区的最近工作流。";
        if (Cards.ItemsSource is not WorkspaceCard[] old || !cards.SequenceEqual(old)) Cards.ItemsSource = cards;
        ShowRecentGuide(item);
        if (CommandPane.IsExpanded) UpdatePreview();
    }

    private WorkspaceCard CardFor(WorkspaceItem space, bool busy, bool switching)
    {
        var run = WindowHost.Run;
        var group = Host.CurrentCatalog.Groups.First(g => g.Id == space.Active.Group);
        bool selected = Host.Item?.Id == space.Id;
        bool session = run.Matches(space);
        bool own = session && run.Active;
        bool online = own && run.Ready;
        bool blocked = !own && run.Active;
        bool preview = selected && switching && !run.Active;
        var issue = !own ? Host.RuntimeProblem(space) ?? SelectedProfile.Problem(group, space.Active) : null;
        string failure = session ? run.Failure : "";
        string status = own ? run.Phase : failure != "" ? "启动异常" : issue != null ? "需检查" : "未启动";
        string action = online ? "打开 ComfyUI" : own ? run.CanCancel ? "取消启动" : "正在停止" :
            blocked ? "其他服务占用" : preview ? "预览切换" : failure != "" || issue != null ? "查看原因" : "启动 ComfyUI";
        string detail = $"ComfyUI {space.Active.Sources["ComfyUI"].Label}  ·  Python {group.Python}  ·  PyTorch {group.Torch}" +
            $"  ·  选择 {LaunchDiagnostics.Selection(group)}" + (own ? $"  ·  实测 {run.ActualDevice}" : "");
        string hint = failure != "" ? failure : issue ?? (own ? run.Reconnect : "");
        return new(space, detail, status, action, own ? online || run.CanCancel : !blocked && !busy,
            selected, online, failure != "" || issue != null, hint, Host.Recents.BrowserWorkspace == space.Id);
    }

    private void PreviewExpanded(object sender, RoutedEventArgs e) => UpdatePreview();

    private void UpdatePreview()
    {
        if (Host.Item is not { } item || Host.ActiveRuntime is not { } runtime) return;
        if (WindowHost.Run.Active && WindowHost.Run.Matches(item))
        {
            PreviewLine.Text = WindowHost.Run.Diagnostic;
            return;
        }
        if (Core.SelectedItem as string != item.Active.Sources["ComfyUI"].Label)
        {
            PreviewLine.Text = "请先完成本体切换，再核对该组合的命令。";
            return;
        }
        try
        {
            var settings = Host.Settings.Saved;
            var info = new WorkspaceFiles(Host.Library, item, preview: true).Launch(runtime, settings.Port, false, SelectedProfile, settings.Models);
            PreviewLine.Text = $"预览  ·  {LaunchDiagnostics.Selection(runtime)}  ·  路径已隐藏\n" + LaunchDiagnostics.Command(info);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        { PreviewLine.Text = "无法生成命令。请检查本体、模型目录与当前预设。"; }
    }

    private void FocusCard(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not WorkspaceCard card) return;
        Host.SelectWorkspace(card.Space.Id);
    }

    private void ChooseWorkspace(object sender, SelectionChangedEventArgs e)
    {
        if (!updating && Work.SelectedItem is WorkspaceItem item) Host.SelectWorkspace(item.Id);
    }

    private void ChoiceChanged(object sender, SelectionChangedEventArgs e) => UpdateLaunch();
    internal void ShowFirstInstall(string? name)
    {
        if (Hero.Visibility != Visibility.Visible) return;
        bool busy = name != null;
        Title.Text = busy ? $"正在创建「{name}」" : "创建第一个工作区";
        Title.ToolTip = Title.Text;
        State.Text = busy ? "安装中" : "首次使用";
        WelcomeHint.Text = busy ? "安装完成后，工作区会显示在这里。" : "选择模板，确认运行环境后创建自己的工作区。";
        InstallProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        Welcome.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowInstallation(object sender, RoutedEventArgs e) => WindowHost.ReturnToTask();

    private void UseTemplate(object sender, RoutedEventArgs e) => Host.ChooseTemplate(sender, e);
    private void OpenEnvironment(object sender, RoutedEventArgs e) => WindowHost.InstallNav.IsChecked = true;
    private void OpenArgs(object sender, RoutedEventArgs e) => WindowHost.GoTo(WindowHost.SettingsNav);
    private void OpenFolder(object sender, RoutedEventArgs e) => Host.OpenPath((string)((FrameworkElement)sender).Tag);

    private void Versions(object sender, RoutedEventArgs e)
    {
        WindowHost.GoTo(WindowHost.VersionNav);
        Host.VersionPage.SelectComponent("ComfyUI");
    }

    private async void LaunchClick(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not WorkspaceCard card || !card.Enabled) return;
        var run = WindowHost.Run;
        if (run.Active)
        {
            if (!run.Matches(card.Space)) return;
            if (run.Ready) run.OpenReady();
            else if (run.CanCancel) await run.StopWithConfirmation("取消启动");
            return;
        }
        Host.SelectWorkspace(card.Space.Id);
        if (Host.Item?.Current != card.Space.Current) return;
        if (Core.SelectedItem is string selected && selected != Host.Item.Active.Sources["ComfyUI"].Label)
        {
            Versions(sender, e);
            await Host.VersionPage.ReviewCore(selected);
            return;
        }
        if (run.Matches(card.Space) && run.Failure != "") { WindowHost.ShowLog(); return; }
        if (card.Problem) { LaunchPane.BringIntoView(); CommandPane.IsExpanded = true; return; }
        await WindowHost.StartSelected();
    }
}

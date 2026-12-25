using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Hub;

public partial class HomePage : UserControl
{
    private bool updating;
    private Preferences? lastSettings;
    private string? revision;
    private MainWindow WindowHost => (MainWindow)Window.GetWindow(this);
    private WorkspacePage Host => WindowHost.WorkspaceView;
    internal LaunchProfile SelectedProfile => Profile.SelectedItem as LaunchProfile ?? LaunchProfile.Defaults[0];

    public HomePage() => InitializeComponent();

    internal void Render(WorkspacePage host, Inventory? report)
    {
        updating = true;
        var workspace = host.Item;
        var runtime = host.ActiveRuntime;
        var config = host.Settings.Saved;
        var cat = host.CurrentCatalog;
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
        Welcome.Visibility = ready ? Visibility.Collapsed : Visibility.Visible;
        LaunchPane.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
        Notice.Text = host.ReadError ?? "";
        Adapter.Text = host.HardwareTitle.Text;
        Hardware.Text = host.GpuInfo.Text;
        if (host.Recommended is { } recommended)
            Hardware.Text += "    ·    推荐 " + HardwareReport.Label(recommended);
        if (workspace == null || runtime == null)
        {
            revision = null;
            ClearRecent();
            Title.Text = "创建第一个工作区";
            State.Text = "首次使用";
            StateDot.Fill = new SolidColorBrush(Color.FromRgb(0, 103, 192));
            StateBadge.Background = new SolidColorBrush(Color.FromRgb(216, 235, 252));
            State.Foreground = new SolidColorBrush(Color.FromRgb(32, 74, 115));
            Summary.Text = "选择一个只读模板，确认硬件推荐后创建可编辑的副本。";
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
            bool serving = host.IsServing(workspace.Id);
            State.Text = serving ? "当前工作区   ·   正在运行" : "当前工作区   ·   未启动";
            StateDot.Fill = serving ? new SolidColorBrush(Color.FromRgb(18, 138, 87)) : new SolidColorBrush(Color.FromRgb(110, 134, 158));
            StateBadge.Background = serving ? new SolidColorBrush(Color.FromRgb(218, 245, 234)) : new SolidColorBrush(Color.FromRgb(220, 234, 248));
            State.Foreground = serving ? new SolidColorBrush(Color.FromRgb(7, 106, 81)) : new SolidColorBrush(Color.FromRgb(36, 74, 112));
            int plugins = workspace.Active.Sources.Count - 1;
            int packages = workspace.Active.Packages.Count + runtime.Packages.Count;
            Summary.Text = $"Python {runtime.Python}    ·    PyTorch {runtime.Torch}\n" +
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
        Launch.Content = serving ? "运行日志" : otherCore ? "预览切换" : "启动 ComfyUI";
        Launch.IsEnabled = serving || !busy && (issue == null || otherCore);
        var settings = Host.Settings.Saved;
        Attention.Text = LaunchProfile.AttentionOptions[SelectedProfile.Attention];
        Attention.ToolTip = Attention.Text;
        RunHint.Visibility = serving || otherCore || issue != null ? Visibility.Visible : Visibility.Collapsed;
        RunHint.Text = serving ? $"「{host.Run.DisplayName}」正在运行。切换工作区不会中止服务。" :
            otherCore ? "先核对前端和依赖变化，确认后为当前工作区准备新版本。" :
            issue ?? $"{(settings.Port == 0 ? "自动分配端口" : "端口 " + settings.Port)}    ·    " +
            (settings.Browser ? "自动打开浏览器" : "手动打开浏览器") + "    ·    " +
            "注意力后端 " + LaunchProfile.AttentionOptions[SelectedProfile.Attention];
        Launch.ToolTip = RunHint.Text;
    }

    private void ChooseWorkspace(object sender, SelectionChangedEventArgs e)
    {
        if (!updating && Work.SelectedItem is WorkspaceItem item) Host.SelectWorkspace(item.Id);
    }

    private void ChoiceChanged(object sender, SelectionChangedEventArgs e) => UpdateLaunch();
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
        if (WindowHost.Run.Active) { WindowHost.ShowLog(); return; }
        if (Host.Item == null) return;
        if (Core.SelectedItem is string selected && selected != Host.Item.Active.Sources["ComfyUI"].Label)
        {
            Versions(sender, e);
            await Host.VersionPage.ReviewCore(selected);
            return;
        }
        await WindowHost.StartSelected();
    }
}

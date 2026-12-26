using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using FluentWindow = Wpf.Ui.Controls.FluentWindow;
using Button = System.Windows.Controls.Button;
using RadioButton = System.Windows.Controls.RadioButton;
using TextBlock = System.Windows.Controls.TextBlock;

namespace Hub;

public partial class MainWindow : FluentWindow
{
    private readonly CatalogModel model = new();
    private CancellationTokenSource? active;
    private Inventory? report;
    private string? last;
    private RadioButton current = null!;

    public MainWindow()
    {
        InitializeComponent();
        Table.SetBinding(ItemsControl.ItemsSourceProperty, new Binding(nameof(model.Items)) { Source = model });
        Run.Updated += RuntimeChanged;
        Activated += (_, _) => { if (Home.IsVisible) Home.ReloadRecent(); };
        HomeNav.IsChecked = true;
        Closed += (_, _) => { active?.Cancel(); Flows.Leave(); Backups.Leave(); };
        Closing += (_, e) =>
        {
            if (PackageSheet.IsVisible)
            {
                PackageSheet.Close();
                if (PackageSheet.IsVisible) { e.Cancel = true; return; }
            }
            if (!WorkspaceView.Running && !WorkspaceView.Checking)
            {
                if (Run.Active)
                {
                    e.Cancel = true;
                    _ = StopAndClose();
                }
                return;
            }
            e.Cancel = true;
            if (WorkspaceView.ClosingAfterStop) return;
            if (WorkspaceView.CanSuspend)
            {
                if (MessageBox.Show(this, "停止当前任务并保留下载进度？下次打开后可在下载中心继续。", "关闭 ComfyUI Hub",
                    MessageBoxButton.OKCancel, MessageBoxImage.Information, MessageBoxResult.Cancel) == MessageBoxResult.OK)
                    WorkspaceView.StopForExit();
            }
            else MessageBox.Show(this, "工作区操作正在进行，完成后可关闭窗口。", "ComfyUI Hub");
        };
    }

    private bool changingPage;
    private bool logOpened;
    private bool stopping;
    private static Visibility ShowIf(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    internal async Task LoadLibrary(string? fixture = null)
    {
        await WorkspaceView.Enter(fixture);
        if (WorkspaceView.CurrentPath is { } root && report?.Root != root) await Scan(root, false);
    }

    private void Choose(object sender, RoutedEventArgs e) => GoTo(WorkNav);
    private void NewFromHome(object sender, RoutedEventArgs e) => GoTo(InstallNav);
    private void ChooseLocalProject(object sender, RoutedEventArgs e) => Home.ChooseProject();
    private void WorkClicked(object sender, RoutedEventArgs e) => GoTo(WorkNav);
    private void ReturnToPlugins(object sender, RoutedEventArgs e) { if (current == VersionNav) GoTo(PluginNav); }
    private void ReturnToPackages(object sender, RoutedEventArgs e)
    {
        if (current == PlanNav || Checks.IsVisible) GoTo(PackageNav);
    }
    private void ReturnFromSubpage(object sender, RoutedEventArgs e)
    {
        if (current == VersionNav) GoTo(PluginNav);
        else if (current == PlanNav || Checks.IsVisible) GoTo(PackageNav);
    }
    private void CopyCurrent(object sender, RoutedEventArgs e) => WorkspaceView.AddWorkspace(sender, e);
    private void QuickSnapshot(object sender, RoutedEventArgs e)
    {
        GoTo(SnapshotNav);
        Backups.OpenComposer();
    }
    private void VerifyWorkspace(object sender, RoutedEventArgs e) => WorkspaceView.TriggerVerify();
    private void OpenAbout(object sender, RoutedEventArgs e)
    {
        GoTo(SettingsNav);
        WorkspaceView.Settings.AboutTab.IsChecked = true;
    }
    private void WorkFolder(object sender, RoutedEventArgs e) => WorkspaceView.OpenPath((string)((FrameworkElement)sender).Tag);
    private async void WorkLaunch(object sender, RoutedEventArgs e) => await StartSelected();
    private void InspectEnvironment(object sender, RoutedEventArgs e) { if (report != null) GoTo(IssueNav); }
    private void ShowPlan(object sender, RoutedEventArgs e) { if (report != null) GoTo(PlanNav); }
    private void MoreWork(object sender, RoutedEventArgs e)
    {
        var button = (FrameworkElement)sender;
        var menu = button.ContextMenu!;
        menu.PlacementTarget = button;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        MenuCopy.IsEnabled = WorkspaceView.NewWorkspace.IsEnabled;
        MenuSnapshot.IsEnabled = WorkspaceView.NewWorkspace.IsEnabled;
        MenuVerify.IsEnabled = WorkspaceView.Verify.IsEnabled;
        MenuRescan.IsEnabled = Refresh.IsEnabled;
        MenuCheckDeps.IsEnabled = MenuShowPlan.IsEnabled = report != null;
        menu.IsOpen = true;
    }
    internal void ShowHistory()
    {
        GoTo(WorkNav);
        WorkspaceView.Dispatcher.InvokeAsync(() => { WorkspaceView.History.BringIntoView(); WorkspaceView.History.Focus(); });
    }
    internal void OpenWorkflows() => GoTo(WorkflowNav);
    internal void OpenWorkflow(string path) => GoTo(WorkflowNav, path);
    private void ShowWorkflows(object sender, RoutedEventArgs e) => OpenWorkflows();

    internal Plugin[]? PluginsFor(WorkspaceItem workspace) =>
        report != null && report.Root.Equals(workspace.Active.Path, StringComparison.OrdinalIgnoreCase)
            ? report.Data.Plugins : null;

    internal void ShowSource(WorkflowFinding item)
    {
        GoTo(VersionNav);
        var page = WorkspaceView.VersionPage;
        if (item.Component != null) page.SelectComponent(item.Component);
        else if (item.Search != null) page.OpenCandidate(item.Search);
    }

    private void SwitchWorkspace(object sender, SelectionChangedEventArgs e)
    {
        if (!changingPage && CurrentWorkspace.SelectedItem is WorkspaceItem item) WorkspaceView.SelectWorkspace(item.Id);
    }

    internal void InvalidateWorkspace(string? root, bool force = false)
    {
        bool changed = last != root || force;
        if (changed)
        {
            active?.Cancel();
            last = root;
            report = null;
            model.Items = [];
            Status.Visibility = Visibility.Collapsed;
            Refresh.IsEnabled = root != null;
            if (root != null) _ = RefreshSelection(root);
            if (current == WorkflowNav) Flows.Read(WorkspaceView);
        }
        SyncWorkspace();
    }

    private void SyncWorkspace()
    {
        if (WorkspaceView == null || current == null) return;
        changingPage = true;
        CurrentWorkspace.ItemsSource = WorkspaceView.CurrentCatalog.Workspaces;
        CurrentWorkspace.SelectedItem = WorkspaceView.Item;
        CurrentWorkspace.IsEnabled = !WorkspaceView.Running && !WorkspaceView.Checking;
        changingPage = false;
        bool available = WorkspaceView.Item != null;
        var inWorkspace = WorkNav.IsChecked == true && available;
        Sections.Visibility = WorkTop.Visibility = CurrentWorkspace.Visibility = Divider.Visibility = ShowIf(inWorkspace);
        bool ownRunning = Run.Active && WorkspaceView.Item != null && WorkspaceView.IsServing(WorkspaceView.Item.Id);
        WorkState.Text = Run.Active ? (ownRunning ? Run.Phase : $"其他工作区 · {Run.Phase}") : "未启动";
        WorkStateDot.Fill = ownRunning && Run.Ready ? new SolidColorBrush(Color.FromRgb(18, 138, 87)) :
            Run.Active ? new SolidColorBrush(Color.FromRgb(166, 102, 0)) : new SolidColorBrush(Color.FromRgb(122, 143, 166));
        WorkStateBadge.Background = ownRunning && Run.Ready ? new SolidColorBrush(Color.FromRgb(226, 246, 238)) :
            Run.Active ? new SolidColorBrush(Color.FromRgb(255, 242, 221)) : new SolidColorBrush(Color.FromRgb(234, 240, 247));
        WorkState.Foreground = ownRunning && Run.Ready ? new SolidColorBrush(Color.FromRgb(7, 106, 81)) :
            Run.Active ? new SolidColorBrush(Color.FromRgb(147, 82, 0)) : new SolidColorBrush(Color.FromRgb(69, 93, 117));
        WorkStart.Content = Run.Active ? "运行日志" : "启动 ComfyUI";
        WorkStart.IsEnabled = Run.Active || WorkspaceView.LaunchButton.IsEnabled;
        PageTitle.Foreground = inWorkspace ? Brushes.SlateGray : Foreground;
        PageTitle.FontWeight = inWorkspace ? FontWeights.Normal : FontWeights.SemiBold;
        PageTitle.FontSize = inWorkspace ? 22 : 25;
        Refresh.Visibility = Visibility.Collapsed;
        foreach (var tab in new[] { PluginNav, PackageNav, PlanNav, IssueNav })
            tab.IsEnabled = report != null;
        VersionNav.IsEnabled = WorkflowNav.IsEnabled = SnapshotNav.IsEnabled = available;
        if (current == SnapshotNav) Backups.BindWorkspace(WorkspaceView);
        if (current == WorkflowNav) Flows.UpdateButtons();
        PackageAction.IsEnabled = available && WorkspaceView.CanChangePackage;
        InstallPackage.IsEnabled = available && WorkspaceView.Item is { } target && !WorkspaceView.IsServing(target.Id)
            && !WorkspaceView.Running && !WorkspaceView.Checking;
        UpdateKeep();
        Home.Render(WorkspaceView, report);
        if (WorkNav.IsChecked == true && !available && current != WorkNav) GoTo(WorkNav);
    }

    private async Task RefreshSelection(string root)
    {
        await Task.Delay(200);
        if (last == root && report == null && !WorkspaceView.Running && IsLoaded)
            await Scan(root, false);
    }

    private async void Rescan(object sender, RoutedEventArgs e)
    {
        if (last != null) await Scan(last);
    }

    private async void KeyPressed(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && Home.IsVisible && Home.ProjectPane.IsVisible)
        { Home.CancelProject(); e.Handled = true; return; }
        if (PackageSheet.IsVisible)
        {
            if (e.Key == Key.Escape) { PackageSheet.Close(); e.Handled = true; }
            return;
        }
        if (Removal.IsVisible)
        {
            if (e.Key == Key.Escape) { Removal.Close(); e.Handled = true; }
            return;
        }
        if (Trial.IsVisible)
        {
            if (e.Key == Key.Escape) { Trial.TryClose(); e.Handled = true; }
            return;
        }
        if (e.Key == Key.F5 && current == SnapshotNav) { Backups.Recheck(); e.Handled = true; return; }
        if (e.Key == Key.F5 && current == WorkflowNav) { Flows.Read(WorkspaceView); e.Handled = true; return; }
        if (e.Key == Key.F5 && Home.IsVisible) Home.ReloadRecent();
        if (e.Key == Key.F5 && last != null && active == null) await Scan(last);
        if (e.Key == Key.Escape && active != null) active.Cancel();
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        if (e.Key == Key.O) { Choose(sender, e); e.Handled = true; }
        if (e.Key == Key.F && (current == PlanNav || Catalog.IsVisible || logOpened))
        {
            TextBox field = logOpened ? Run.Filter : current == PlanNav ? PickSearch : Search;
            field.Focus();
            field.SelectAll();
            e.Handled = true;
        }
    }

    private void Notify(string message, bool error = true)
    {
        Status.Visibility = Visibility.Visible;
        Status.Foreground = error ? Brushes.Firebrick : Brushes.SteelBlue;
        Status.Text = message + (error && report != null ? " 当前仍显示上次成功的盘点。" : "");
    }

    internal async Task Scan(string path, bool openHome = true)
    {
        if (active != null || WorkspaceView.Running) return;
        using var cancel = new CancellationTokenSource();
        active = cancel;
        Refresh.IsEnabled = false;
        Busy.Visibility = Visibility.Visible;
        if (openHome) Notify("正在读取本地声明与版本记录…", false);
        try
        {
            var result = await Ipc.Scan(path, cancel.Token);
            cancel.Token.ThrowIfCancellationRequested();
            if (!string.Equals(result.Root, WorkspaceView.CurrentPath, StringComparison.OrdinalIgnoreCase)) return;
            report = result;
            last = result.Root;
            SyncWorkspace();
            if (Home.IsVisible) Home.ReloadRecent();
            ResetPlan(result);
            if (Catalog.Visibility == Visibility.Visible) BuildColumns();
            Status.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException)
        {
            if (last == path) Notify("已取消盘点。", false);
        }
        catch (Exception ex) { Notify("盘点失败　" + ex.Message); }
        finally
        {
            active = null;
            Busy.Visibility = Visibility.Collapsed;
            Refresh.IsEnabled = last != null;
            SyncWorkspace();
            if (last is { } next && next != path && report == null) _ = RefreshSelection(next);
        }
    }

    private async Task StopAndClose()
    {
        if (stopping) return;
        stopping = true;
        try { if (await Run.StopWithConfirmation("退出 Hub 并停止 ComfyUI")) Close(); }
        finally { stopping = false; }
    }

    internal async Task StartSelected()
    {
        if (Run.Active) { ShowLog(); return; }
        if (WorkspaceView.Item is not { } item || WorkspaceView.ActiveRuntime is not { } runtime ||
            WorkspaceView.Running || WorkspaceView.Checking) return;
        var profile = Home.SelectedProfile;
        var settings = WorkspaceView.Settings.Saved;
        if (WorkspaceView.RuntimeProblem(item) != null || profile.Problem(runtime, item.Active) != null)
        {
            Notify(WorkspaceView.RuntimeProblem(item) ?? profile.Problem(runtime, item.Active)!);
            return;
        }
        if (MessageBox.Show(this, $"启动「{item.Name}」 · ComfyUI {runtime.Core} · {profile.Name}？\n会执行此工作区的插件，请确认来源可信。",
                "启动 ComfyUI", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        ShowLog();
        await Run.Start(WorkspaceView, item, runtime, profile, settings);
    }

    internal void ShowLog()
    {
        if (HomeNav.IsChecked != true) HomeNav.IsChecked = true;
        logOpened = true;
        PageTitle.Text = "运行日志";
        BackHome.Visibility = Run.Visibility = Visibility.Visible;
        Home.Visibility = Browse.Visibility = Refresh.Visibility = Visibility.Collapsed;
    }

    private void OpenLog(object sender, RoutedEventArgs e) => ShowLog();
    private void BackToHome(object sender, RoutedEventArgs e) => GoTo(HomeNav);
    private void RuntimeChanged()
    {
        RunningLink.Visibility = ShowIf(Run.HasSession);
        RunningLabel.Text = Run.DisplayName;
        RunningStatus.Text = Run.Phase;
        RunningDot.Fill = Run.Ready ? Brushes.SeaGreen : Run.Active ? Brushes.DarkOrange : Brushes.SlateGray;
        WorkspaceView.Render();
        if (current == WorkflowNav) Flows.ServiceChanged();
    }

    private void UpgradePackage(object sender, RoutedEventArgs e) => WorkspaceView.ChangePackage(sender, e);
    private void AddPackage(object sender, RoutedEventArgs e) => PackageSheet.Open();
    private void SetPackage(object sender, RoutedEventArgs e)
    {
        if (Table.SelectedItem is Package p) PackageSheet.Open(p.Name + "==");
    }
    private void ForgetPackage(object sender, RoutedEventArgs e)
    {
        if (Table.SelectedItem is Package p) PackageSheet.Open(p.Name, true);
    }

    private void Column(string title, string field, double width)
    {
        var style = new Style(typeof(TextBlock));
        style.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
        style.Setters.Add(new Setter(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center));
        style.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(6, 0, 6, 0)));
        style.Setters.Add(new Setter(FrameworkElement.ToolTipProperty, new Binding(field)));
        Table.Columns.Add(new DataGridTextColumn { Header = title, Binding = new Binding(field), ElementStyle = style,
            Width = new DataGridLength(width, DataGridLengthUnitType.Star), MinWidth = 90 });
    }

    private void Navigate(object sender, RoutedEventArgs e)
    {
        if (!changingPage) GoTo((RadioButton)sender);
    }

    internal void GoTo(RadioButton page, string? workflowPath = null)
    {
        if (changingPage || WorkspaceView == null) return;
        changingPage = true;
        bool work = page.GroupName is "workspace" or "checks" || page == WorkNav;
        if (work && WorkspaceView.Item == null) page = WorkNav;
        if (page == OverviewNav) page = WorkNav;
        var top = work ? WorkNav : page;
        top.IsChecked = true;
        bool checks = page == IssueNav || page.GroupName == "checks";
        if (work)
        {
            (checks || page == PlanNav ? PackageNav : page == WorkNav ? OverviewNav :
                page == VersionNav ? PluginNav : page).IsChecked = true;
            if (checks)
            {
                if (page == IssueNav) page = ProblemsNav;
                page.IsChecked = true;
                if (page == ProblemsNav) page = IssueNav;
            }
        }
        changingPage = false;
        if (current == SettingsNav && page != SettingsNav) WorkspaceView.Settings.EndInstallNetwork();
        if (current == WorkflowNav && page != WorkflowNav) Flows.Leave();
        if (current == SnapshotNav && page != SnapshotNav) Backups.Leave();
        if (page != HomeNav && Home.ProjectPane.IsVisible) Home.CancelProject();
        current = page;
        logOpened = false;
        PageTitle.Text = top.Content.ToString();
        bool home = page == HomeNav;
        bool list = work && page != WorkNav && page != VersionNav && page != WorkflowNav && page != PlanNav && page != SnapshotNav;
        bool body = page == WorkNav || page == InstallNav || page == SettingsNav || page == QueueNav || page == VersionNav;
        Home.Visibility = Browse.Visibility = ShowIf(home);
        BackHome.Visibility = Run.Visibility = Visibility.Collapsed;
        Sections.Visibility = ShowIf(work && WorkspaceView.Item != null);
        bool subpage = work && (page == VersionNav || page == PlanNav || checks);
        SubpageBar.Visibility = ShowIf(subpage);
        if (subpage)
        {
            SubpageBack.Content = page == VersionNav ? "返回插件列表" : "返回 Python 包";
            SubpageTitle.Text = page == VersionNav ? "版本与来源管理" : page == PlanNav ? "预览依赖精简清单" : "环境与依赖诊断";
        }
        Checks.Visibility = ShowIf(checks);
        Backups.Visibility = ShowIf(page == SnapshotNav);
        Planner.Visibility = ShowIf(page == PlanNav);
        Flows.Visibility = ShowIf(page == WorkflowNav);
        if (page == WorkflowNav) Flows.Read(WorkspaceView, workflowPath, explicitOpen: workflowPath != null);
        WorkspaceView.Visibility = ShowIf(body);
        if (body) WorkspaceView.SetMode(page == InstallNav, page == QueueNav, page == VersionNav, page == SettingsNav);
        CheckFlow.Visibility = ShowIf(page == IssueNav);
        PluginActions.Visibility = ShowIf(page == PluginNav);
        InstallPackage.Visibility = PackageAction.Visibility = PackageCheck.Visibility = ShowIf(page == PackageNav);
        Catalog.Visibility = ShowIf(list);
        SyncWorkspace();
        if (home) Home.ReloadRecent();
        if (list && report != null) BuildColumns();
        if (report == null && last is { } root && active == null && !WorkspaceView.Running) _ = RefreshSelection(root);
    }

    private void BuildColumns()
    {
        Table.Columns.Clear();
        if (current == PluginNav)
        {
            Column("插件", "Name", 2.8); Column("来源", "Source", 1.5);
            Column("修订 / 版本", "DisplayVersion", 1.5); Column("依赖声明", "Summary", 2.2);
            Explanation.Text = "选中插件可查看依赖、预览卸载或设置保护。进入版本与来源可管理仓库和版本。";
        }
        else if (current == EntryNav)
        {
            Column("程序", "Name", 1.4); Column("检查结果", "Status", 1.4); Column("解释器路径", "Target", 4);
            Explanation.Text = "仅检查 Scripts 中不超过 2 MiB 的标准 EXE 入口。其他路径不一定失效，盘点不会执行或修复它们。";
        }
        else if (current == NoteNav)
        {
            Column("需人工核对的声明和文件", ".", 1);
            Explanation.Text = "静态盘点不会执行安装脚本、拉取远程仓库或加载自定义节点。以下内容需要进一步确认。";
        }
        else
        {
            Column("工具包", "Name", 2.1); Column("安装版本", "DisplayVersion", 1.35);
            Column("状态", "Status", 1.5); Column("依赖方", "UsedBy", 3.1);
            Explanation.Text = current == IssueNav
                ? "只检查本体和已装插件声明的 Python 包。工作流缺少的节点和选项请单独检查。"
                : "选中包可查看依赖来源、指定版本或设置保护。";
        }
        Search.Clear();
        RefreshRows();
    }

    private void Filter(object sender, TextChangedEventArgs e)
    {
        if (report != null && current != HomeNav) RefreshRows();
    }

    private void RefreshRows()
    {
        if (report == null) return;
        var data = report.Data;
        string term = Search.Text.Trim();
        bool Has(string text) => text.Contains(term, StringComparison.OrdinalIgnoreCase);
        IEnumerable<object> rows;
        if (current == PluginNav)
            rows = data.Plugins.Where(p => Has(p.Name) || Has(p.Source) || Has(p.Repository) || p.Requires.Any(Has));
        else if (current == EntryNav)
            rows = report.Launchers.Where(x => Has(x.Name) || Has(x.Target) || Has(x.Status)).OrderByDescending(x => x.Status == "指向其他路径");
        else if (current == NoteNav)
            rows = data.Notes.Where(Has);
        else
            rows = data.Packages.Where(p => (current != IssueNav || p.Problem) &&
                    (Has(p.Name) || Has(p.Status) || Has(p.UsedBy) || p.Paths.Any(Has)))
                .OrderByDescending(p => p.Status == "版本冲突").ThenByDescending(p => p.Problem);
        model.Items = rows.ToArray();
        Count.Text = model.Items.Length + " 项";
        Empty.Text = current == IssueNav && term.Length == 0 ? "已安装的本体和插件未发现包依赖问题" : "没有符合条件的记录";
        Empty.Visibility = model.Items.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Table.SelectedIndex = model.Items.Length == 0 ? -1 : 0;
        if (Table.SelectedItem != null) Table.ScrollIntoView(Table.SelectedItem);
        ShowDetails();
    }

    private void FindPlugin(object sender, RoutedEventArgs e)
    {
        VersionNav.IsChecked = true;
        WorkspaceView.VersionPage.OpenImport();
    }

    private void PluginVersions(object sender, RoutedEventArgs e)
    {
        string? name = (Table.SelectedItem as Plugin)?.Name;
        VersionNav.IsChecked = true;
        WorkspaceView.VersionPage.SelectComponent(name);
    }

    private void Trace(object sender, RoutedEventArgs e)
    {
        if (Table.SelectedItem is Plugin plugin)
        {
            PackageNav.IsChecked = true;
            Search.Text = plugin.Name;
        }
    }

    private void RowSelected(object sender, SelectionChangedEventArgs e) => ShowDetails();

    private string? SelectedKey => Table.SelectedItem switch
    {
        Plugin p when WorkspaceView.Item?.Active.Sources.ContainsKey(p.Name) == true => "plugin:" + p.Name,
        Package p when p.Version.Length > 0 => "package:" + p.Name,
        _ => null
    };

    private void UpdateKeep()
    {
        string? key = SelectedKey;
        KeepItem.Visibility = ShowIf(key != null);
        RemovePlugin.Visibility = ShowIf(key?.StartsWith("plugin:", StringComparison.Ordinal) == true);
        var package = current == PackageNav ? Table.SelectedItem as Package : null;
        ChangeVersion.Visibility = ShowIf(package != null);
        ChangeVersion.IsEnabled = InstallPackage.IsEnabled;
        RemovePackage.Visibility = ShowIf(package != null && WorkspaceView.Item?.Active.Requested?.ContainsKey(package.Name) == true);
        bool locked = key != null && WorkspaceView.Item?.Protected?.Contains(key) == true;
        RemovePackage.IsEnabled = !locked && InstallPackage.IsEnabled;
        RemovePackage.ToolTip = locked ? "先取消保护，再预览将移出的包。" : "保留其他插件仍需的依赖";
        ToolTipService.SetShowOnDisabled(RemovePackage, true);
        if (key == null || WorkspaceView.Item is not { } item) return;
        KeepItem.Content = item.Protected?.Contains(key) == true ? "取消保护" : "标记保护";
        KeepItem.ToolTip = "在此工作区保留该项。保护标记与版本锁定相互独立。";
        KeepItem.IsEnabled = !WorkspaceView.Running && !WorkspaceView.Checking && !WorkspaceView.IsServing(item.Id);
        RemovePlugin.IsEnabled = KeepItem.IsEnabled;
    }

    private async void ForgetPlugin(object sender, RoutedEventArgs e)
    {
        if (Table.SelectedItem is Plugin p) await Removal.Preview(null, p.Name);
    }

    private async void KeepSelected(object sender, RoutedEventArgs e)
    {
        if (SelectedKey is not { } key || WorkspaceView.Item is not { } item) return;
        bool protect = item.Protected?.Contains(key) != true;
        if (!await WorkspaceView.Apply(WorkspaceView.ForCurrent("protect") with { Component = key, Locked = protect },
            protect ? "已设置保护。" : "已取消保护。")) Notify(WorkspaceView.LastMessage);
        ShowDetails();
    }

    private void ShowDetails()
    {
        if (Details == null) return;
        UpdateKeep();
        Related.Visibility = Visibility.Collapsed;
        switch (Table.SelectedItem)
        {
            case Plugin p:
                Related.Visibility = p.Enabled ? Visibility.Visible : Visibility.Collapsed;
                DetailTitle.Text = p.Name;
                Details.Text = string.Join("\n", new[] {
                    $"来源　{p.Source}　　{(p.Repository.Length == 0 ? "未识别公开仓库" : p.Repository)}",
                    $"提交　{(p.Revision == "" ? "未知" : p.Revision)}",
                    $"项目声明版本　{(p.Version == "" ? "未知" : p.Version)}　　{p.Summary}",
                    $"当前平台直接要求　{(p.Requires.Length == 0 ? "未读到" : string.Join("、", p.Requires))}" });
                if (WorkspaceView.Item?.Active.WorkflowOrigins?.GetValueOrDefault(p.Name) is { } origin)
                {
                    string files = origin.Files is { Length: > 0 } list ?
                        string.Join("、", list.Select(f => f.File)) : origin.File;
                    Details.Text = $"由 {files} 补齐，移出时重新检查引用。\n" + Details.Text;
                }
                break;
            case Package p:
                DetailTitle.Text = p.Name + "    ·    " + string.Join(" / ", p.Flags);
                var paths = p.Paths.OrderByDescending(s => s.Contains(Search.Text.Trim(), StringComparison.OrdinalIgnoreCase));
                string note = "";
                if (p.Name.StartsWith("opencv-") && p.Version == "" && report != null)
                {
                    var variants = report.Data.Packages.Where(other => other.Name.StartsWith("opencv-") && other.Version != "")
                        .Select(other => other.Name + " " + other.Version).ToArray();
                    if (variants.Length > 0)
                        note = "已发现其他 OpenCV 发行包　" + string.Join("、", variants) + "\n" +
                               "未匹配指定发行名。是否可导入 cv2 仍需运行验证，请勿据此重复安装。\n";
                }
                Details.Text = $"已安装　{p.DisplayVersion}　　依赖方　{p.Owners.Length}\n" + note +
                    (p.Conflict.Length == 0 ? "" : "互斥要求\n" + string.Join("\n", p.Conflict) + "\n") +
                    $"有效约束　{(p.Constraint.Length == 0 ? "未限定" : p.Constraint)}\n" +
                    (p.Paths.Length > 0 ? string.Join("\n", paths) : "没有找到适用的声明，不能据此确定可以卸载。");
                break;
            case Launcher entry:
                DetailTitle.Text = entry.Name;
                Details.Text = entry.Status + "\n" + entry.Target;
                break;
            case string explanation:
                DetailTitle.Text = "检查说明";
                Details.Text = explanation;
                break;
            case null when current == IssueNav && Search.Text.Length == 0 && report != null:
                DetailTitle.Text = "检查范围";
                Details.Text = $"已盘点 {report.Data.Plugins.Count(p => p.Enabled)} 个启用的插件和 {report.Installed} 个 Python 包。\n" +
                    "未安装的工作流节点、画布控件和调度器选项需要单独核对。点击「检查工作流」并选择 JSON。";
                break;
            default:
                DetailTitle.Text = "详情";
                Details.Clear();
                break;
        }
        Details.ScrollToHome();
    }
}

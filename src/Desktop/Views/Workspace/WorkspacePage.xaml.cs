using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace Hub;

public partial class WorkspacePage : UserControl
{
    internal static string AppRoot => Path.GetDirectoryName(Environment.ProcessPath!)!;
    private string? parent;
    internal string? ReadError { get; private set; }
    internal RuntimeGroup? ActiveRuntime => Item is { } w ? catalog.Groups.Single(g => g.Id == w.Active.Group) : null;
    internal bool IsServing(string id) => Window.GetWindow(this) is MainWindow main && main.Run.Owns(id);
    internal bool CanChangePackage => Item is { } w && w.Active.Packages.Count > 0 && !IsServing(w.Id) && !Running;
    private static Visibility When(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
    internal string? CurrentPath => Item?.Active.Path;
    internal string? CurrentName => Item?.Name;
    internal Catalog CurrentCatalog => catalog;
    internal string Library => parent!;
    internal ResumeHistory Recents { get; private set; } = new();
    internal bool Previewing { get; set; }
    internal bool Checking => VersionPage.Busy || Previewing;
    internal string LastMessage => State.Text;
    internal void CancelTransfer() => CancelJob(this, new());
    private Catalog catalog = new([], []);
    private bool populating;
    internal bool Running { get; private set; }
    private RuntimeGroup? Group => Groups.SelectedItem as RuntimeGroup;
    internal WorkspaceItem? Item => Workspaces.SelectedItem as WorkspaceItem;
    private Revision? Version => History.SelectedItem as Revision;
    private WorkspaceItem? historyOwner;
    private Window Owner => Window.GetWindow(this);

    public WorkspacePage()
    {
        InitializeComponent();
        wheelLock = InitializeInstaller();
        VersionPage.Host = this;
        Render();
    }

    internal async Task Enter(string? fixture = null)
    {
        if (Running) return;
        if (parent == null || fixture != null)
        {
            parent = fixture ?? AppRoot;
            Recents = new(parent);
            Settings.Load(parent);
            if (hardware == null && !detecting) Detection = Detect();
            await Load();
            OpenQueue();
        }
        Render();
    }

    internal void Message(string text, bool warning = false)
    {
        State.Visibility = When(text.Length > 0);
        State.Text = text;
        State.ToolTip = text;
        State.Foreground = warning ? Brushes.Firebrick : Brushes.DarkSlateGray;
    }

    internal void Render()
    {
        if (populating || GroupInfo == null) return;
        var selected = Group;
        var ws = Item;
        bool idle = !Running && !Checking;
        bool live = ws != null && IsServing(ws.Id);
        bool edit = idle && !live;
        Overview.Visibility = When(!installing);
        Installer.Visibility = When(installing);
        InstallBar.Visibility = When(installing && InstallTab.IsChecked == true);
        WelcomeTemplates.Visibility = FirstHint.Visibility = When(ws == null);
        FolderRow.Visibility = When(ws == null && !installing && WorkspaceBody.Visibility == Visibility.Visible);
        WorkspacesCard.Visibility = Details.Visibility = When(ws != null);
        Reload.IsEnabled = parent != null && idle;
        AddToQueue.IsEnabled = hardware != null && parent != null && !detecting && !closing && ReadError == null;
        NewGroup.IsEnabled = AddToQueue.IsEnabled && idle && !draining;
        VersionPage.IsEnabled = !Running;
        Workspaces.IsEnabled = idle;
        NewWorkspace.IsEnabled = edit;
        if (VersionPage.IsVisible) VersionPage.RefreshState();
        if (installing) ShowInstalled();
        if (ws != null && ActiveRuntime is { } current)
        {
            var sources = ws.Active.Sources.Keys.Where(x => x != "ComfyUI").Order().ToArray();
            bool gguf = sources.Contains("ComfyUI-GGUF"), scripts = sources.Contains("ComfyUI-Custom-Scripts");
            if (gguf) Gguf.IsChecked = false;
            if (scripts) CustomScripts.IsChecked = false;
            FastPlugins.Visibility = When(!gguf || !scripts);
            Gguf.IsEnabled = edit && !gguf;
            CustomScripts.IsEnabled = edit && !scripts;
            InstallPlugins.IsEnabled = edit && (!gguf || !scripts);
            ActiveInfo.Text = $"Python {current.Python}    ·    PyTorch {current.Torch}    ·    {sources.Length} 个插件    ·    " +
                $"{current.Packages.Count + ws.Active.Packages.Count} 个 Python 包";
            string? issue = RuntimeProblem(ws);
            LocalInfo.Text = (issue ?? (live ? "服务占用中。停止后可修改。 " : "")) +
                (issue == null ? (sources.Length > 0 ? string.Join("、", sources.Take(5)) +
                    (sources.Length > 5 ? $" 等 {sources.Length} 个插件" : "") : "未安装第三方插件") : "");
            LocalInfo.ToolTip = string.Join("\n", sources);
            LaunchButton.IsEnabled = idle && issue == null;
            LaunchButton.Content = live ? "运行日志" : "启动 ComfyUI";
            Groups.IsEnabled = Switch.IsEnabled = Verify.IsEnabled = edit;
            ShowPackages.IsEnabled = selected != null;
            Switch.IsEnabled = edit && selected != null && ws.Active.Group != selected.Id;
            GroupInfo.Text = selected == null ? "" : $"{selected.Packages.Count} 个共享包   ·   {Package.FormatSize(selected.SharedBytes)}   ·   " +
                $"{catalog.Workspaces.Count(w => w.Active.Group == selected.Id)} 个工作区选用。切换只影响当前工作区。";
        }
        if (!ReferenceEquals(historyOwner, ws))
        {
            historyOwner = ws;
            // Core choices are launch combinations. One entry per actual workspace revision.
            History.ItemsSource = ws?.Versions.GroupBy(v => v.Declaration)
                .Select(g => g.FirstOrDefault(v => v.Id == ws.Current) ?? g.First()).ToArray();
            History.SelectedItem = ws?.Active;
        }
        VersionDetails();
        if (Window.GetWindow(this) is MainWindow window) window.InvalidateWorkspace(ws?.Active.Path);
    }

    private void SelectRuntime()
    {
        var current = ActiveRuntime;
        // Switching Python never silently changes the chosen ComfyUI release or brings in
        // plugins inherited from another legacy workspace.
        Groups.ItemsSource = current == null ? Array.Empty<RuntimeGroup>() :
            catalog.Groups.Where(g => g.Id == current.Id || !g.Variant && g.Plan.Plugins.Length == 0)
                .OrderByDescending(g => g.Id == current.Id)
                .ThenByDescending(g => g.Core == current.Core)
                .DistinctBy(g => (g.PythonId, g.TorchId, g.AddonsId, Plugins: string.Join(",", g.Plan.Plugins))).ToArray();
        Groups.SelectedItem = current;
        Gguf.IsChecked = CustomScripts.IsChecked = false;
    }

    private string Describe(Revision rev)
    {
        var g = catalog.Groups.Single(x => x.Id == rev.Group);
        return $"Python {g.Python}   ·   PyTorch {g.Torch}   ·   {g.Source}";
    }

    private static string Versions(Revision rev) =>
        string.Join("、", rev.Packages.Select(x => $"{x.Key} {x.Value}").DefaultIfEmpty("无额外包"));

    private static string PluginNames(PlanOptions plan) => string.Join("、", plan.Plugins.DefaultIfEmpty("无"));

    private void ViewShared(object sender, RoutedEventArgs e)
    {
        if (Group is not { } group) return;
        var panel = new DockPanel { Margin = new Thickness(20) };
        var heading = new TextBlock
        {
            Text = $"Python {group.Python}   #{group.PythonId[..8]}     PyTorch {group.Torch}   #{group.TorchId[..8]}\n" +
                   "同版本依赖由 Hub 自动复用。私有依赖请查看「Python 包」。",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12)
        };
        DockPanel.SetDock(heading, Dock.Top);
        panel.Children.Add(heading);
        var table = new DataGrid
        {
            IsReadOnly = true, AutoGenerateColumns = false, CanUserAddRows = false,
            ItemsSource = group.Packages.OrderBy(x => x.Key).ToArray(),
            HeadersVisibility = DataGridHeadersVisibility.Column
        };
        table.Columns.Add(new DataGridTextColumn { Header = "共享包", Binding = new System.Windows.Data.Binding("Key"),
            Width = new DataGridLength(2, DataGridLengthUnitType.Star) });
        table.Columns.Add(new DataGridTextColumn { Header = "锁定版本", Binding = new System.Windows.Data.Binding("Value"),
            Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        panel.Children.Add(table);
        new Window { Title = "共享依赖", Owner = Owner, Content = panel, Width = 580, Height = 560,
            WindowStartupLocation = WindowStartupLocation.CenterOwner }.ShowDialog();
    }

    private void Changed(object sender, SelectionChangedEventArgs e)
    {
        if (populating) return;
        if (sender == Workspaces)
        {
            populating = true;
            SelectRuntime();
            populating = false;
        }
        Render();
    }
    private void ShowVersion(object sender, SelectionChangedEventArgs e)
    {
        if (!populating && VersionInfo != null) VersionDetails();
    }
    private void VersionDetails()
    {
        var revision = Version;
        Restore.IsEnabled = revision != null && revision.Id != Item?.Current && !Running && Item != null && !IsServing(Item.Id);
        VersionInfo.Text = revision == null ? "" : $"{Describe(revision)}\n{Versions(revision)}";
    }

    private async void Refresh(object sender, RoutedEventArgs e)
    {
        if (await Load()) OpenQueue();
    }
    private async Task<bool> Load()
    {
        Location.Text = "我的工作区";
        Location.ToolTip = Path.Combine(parent!, "ComfyUI-HubData");
        return await Apply(new(parent!, "list"), "管理库已刷新");
    }

    internal Task<bool> Apply(WorkspaceRequest request, string success)
    {
        if (Checking) { Message("正在检查版本，请稍后再试。"); return Task.FromResult(false); }
        return QueueStore.Supports(request.Action) ? Submit(request, success, false) : Execute(request, success);
    }

    internal void SelectWorkspace(string? id)
    {
        if (Running || Checking) return;
        if (catalog.Workspaces.FirstOrDefault(x => x.Id == id) is not { } selected) return;
        Workspaces.SelectedItem = selected;
        if (Group?.Id != selected.Active.Group) Groups.SelectedItem = ActiveRuntime;
    }

    private async Task<bool> Execute(WorkspaceRequest request, string success)
    {
        if (Running) return false;
        if (request.Workspace != null && IsServing(request.Workspace) && request.Action != "verify")
        {
            Message("此工作区正在运行，请先停止服务再更改文件或版本。", true);
            return false;
        }
        var oldSpace = Item?.Id ?? Recents.BrowserWorkspace ?? Settings.Saved.Workspace;
        Running = true;
        var transfer = QueueStore.Supports(request.Action);
        Commands.IsEnabled = InstallBar.IsEnabled = transfer;
        Render();
        RenderQueue();
        if (!transfer && !Retry.IsVisible) Job.Visibility = Visibility.Collapsed;
        Progress.Visibility = Visibility.Visible;
        Message(request.Action == "list" ? "正在读取记录…" : "正在准备并核对文件，请稍候。首次构建可能需要几分钟。");
        try
        {
            if (transfer) request = BeginJob(request, success);
            var result = await Ipc.Work(request, ProgressFor(request));
            populating = true;
            catalog = result;
            ReadError = null;
            Workspaces.ItemsSource = result.Workspaces;
            bool created = request.Action is "install" or "create" or "clone" or "slim" or "snapshot-copy";
            Workspaces.SelectedItem = created ?
                result.Workspaces.FirstOrDefault(w => string.Equals(w.Name, request.Name, StringComparison.OrdinalIgnoreCase)) :
                result.Workspaces.FirstOrDefault(w => w.Id == (request.Action == "trial" ? oldSpace : request.Workspace ?? oldSpace)) ??
                result.Workspaces.FirstOrDefault();
            SelectRuntime();
            Location.Text = $"我的工作区   ·   {result.Workspaces.Length} 个";
            if (transfer) EndJob(true);
            if (request.Action == "bind" && Owner is MainWindow window) window.InvalidateWorkspace(CurrentPath, true);
            Message(request.Action == "list" || transfer ? "" : success);
            if (created && Item != null)
            {
                try
                {
                    var files = new WorkspaceFiles(Library, Item);
                    foreach (var kind in new[] { "input", "output", "logs", "workflows" }) files.Folder(kind);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                { Message("工作区已创建，初始化文件目录失败。" + ex.Message, true); }
            }
            return true;
        }
        catch (Exception ex)
        {
            if (request.Action == "list")
            {
                populating = true;
                ReadError = ex.Message;
                catalog = new([], []);
                Groups.ItemsSource = Workspaces.ItemsSource = null;
                Reload.IsEnabled = true;
            }
            if (transfer) EndJob(false);
            Message(ex.Message, true);
            return false;
        }
        finally
        {
            Running = populating = false;
            Commands.IsEnabled = InstallBar.IsEnabled = true;
            RenderQueue();
            Progress.Visibility = Visibility.Collapsed;
            Render();
        }
    }

    internal bool Confirm(string message) => MessageBox.Show(Owner,
        message + "\n\n请只运行可信插件。验证会执行目标 Python 和 Torch，版本保存在软件目录下。",
        "ComfyUI Hub · 确认操作", MessageBoxButton.OKCancel, MessageBoxImage.Information,
        MessageBoxResult.Cancel) == MessageBoxResult.OK;

    internal string? Prompt(string title, string help)
    {
        var input = new TextBox { MaxLength = 60, Margin = new Thickness(0, 14, 0, 16) };
        var confirm = new Button { Content = "创建", IsDefault = true, MinWidth = 90 };
        var cancel = new Button { Content = "取消", IsCancel = true, MinWidth = 90, Margin = new Thickness(10,0,0,0) };
        var form = new Window
        {
            Title = title, Width = 480, SizeToContent = SizeToContent.Height, Owner = Owner,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            Background = Brushes.White, Foreground = Brushes.Black, ShowInTaskbar = false,
            Content = new StackPanel
            {
                Margin = new Thickness(22),
                Children =
                {
                    new TextBlock { Text = help, TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = "名称", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 15, 0, 0) },
                    input,
                    new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                                     Children = { confirm, cancel } }
                }
            }
        };
        confirm.Click += (_, _) => { if (!string.IsNullOrWhiteSpace(input.Text)) form.DialogResult = true; };
        form.Loaded += (_, _) => input.Focus();
        return form.ShowDialog() == true ? input.Text.Trim() : null;
    }

    private PlanOptions Chosen
    {
        get
        {
            var plugins = new List<string>();
            if (Gguf.IsChecked == true) plugins.Add("ComfyUI-GGUF");
            if (CustomScripts.IsChecked == true) plugins.Add("ComfyUI-Custom-Scripts");
            return new(plugins.ToArray(), [], true);
        }
    }
    private string Summary => Chosen.Plugins.Length == 0 ? "未选额外插件。" : "将安装 " + PluginNames(Chosen) + "。";

    private async void AddGroup(object sender, RoutedEventArgs e) => await PrepareInstall(false);
    private async void EnqueueInstall(object sender, RoutedEventArgs e) => await PrepareInstall(true);

    private async Task PrepareInstall(bool onlyQueue)
    {
        if (parent == null || hardware == null || Device.SelectedValue is not string device) return;
        bool common = TemplateChoice.SelectedIndex == 1;
        var template = common ? "常用工作区" : "纯净工作区";
        var plugins = common ? new[] { "ComfyUI-Custom-Scripts", "ComfyUI-GGUF" } : [];
        var warning = hardware.Incompatible(device);
        var name = Prompt(onlyQueue ? "添加安装任务" : "复制" + template,
            $"新建可编辑副本，保留只读模板。\nPython {PythonChoice.Text}   ·   PyTorch {TorchChoice.Text}   ·   {HardwareReport.Label(device)}\n" +
            (common ? "插件   Custom Scripts、GGUF\n" : "不安装第三方插件。\n") +
            (warning == null ? "" : warning + " 继续安装可能无法启动。\n") +
            Estimate.Text + "\n验证时将运行受管 Python 和 PyTorch。");
        if (name == null) return;
        if (name is "纯净工作区" or "常用工作区" || catalog.Workspaces.Any(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        { Message("名称已使用，请为副本选择新的名称。", true); return; }
        await Submit(new(parent, "install", name, device, new(plugins, [], true), Python: PythonChoice.Text,
            Torch: TorchChoice.Text, Template: common ? "common" : "clean"), $"已从{template}创建「{name}」。请在共享模型库中准备模型。", onlyQueue);
    }

    internal async void AddWorkspace(object sender, RoutedEventArgs e)
    {
        if (Item == null || Running || Checking || IsServing(Item.Id)) return;
        var name = Prompt("复制工作区", $"复制「{Item.Name}」的插件、独立依赖、工作流和界面设置。沿用同版本 Python 和 PyTorch。\n输入、输出和快照历史保持独立。验证时会运行 Python 和 PyTorch。");
        if (name != null) await Apply(ForCurrent("clone") with { Name = name }, "副本已创建并核验，可独立修改。");
    }

    private async void InstallSelected(object sender, RoutedEventArgs e)
    {
        if (Item == null || parent == null) return;
        if (Chosen.Plugins.Length == 0) { Message("请先勾选要安装的插件。", true); return; }
        if (Confirm($"仅向「{Item.Name}」添加插件。{Summary} 插件会在下次启动时运行。"))
            await Apply(ForCurrent("plugins") with { Plan = Chosen }, "插件已安装，原版本保留在历史中。");
    }

    internal async void Launch(object sender, RoutedEventArgs e) => await ((MainWindow)Owner).StartSelected();
    private void Backup(object sender, RoutedEventArgs e) => ((MainWindow)Owner).GoTo(((MainWindow)Owner).SnapshotNav);
    private void CheckInstalled(object sender, RoutedEventArgs e) => ((MainWindow)Owner).GoTo(((MainWindow)Owner).IssueNav);

    private void ViewLog(object sender, RoutedEventArgs e)
    {
        var window = (MainWindow)Owner;
        if (Item != null && window.Run.WorkspaceId == Item.Id) window.ShowLog();
        else OpenPath("logs");
    }

    internal WorkspaceRequest ForCurrent(string action, string? wheel = null, string? version = null) =>
        new(parent!, action, Workspace: Item!.Id, Expected: Item.Current, Group: Group?.Id, Wheel: wheel, Version: version);

    internal async void ChangePackage(object sender, RoutedEventArgs e)
    {
        var file = new OpenFileDialog { Title = "选择私有包的新版本", Filter = "纯 Python 安装包|*.whl" };
        if (file.ShowDialog(Owner) != true || Item == null) return;
        if (Confirm($"仅更新「{Item.Name}」中的私有包，使用 {file.SafeFileName}。验证过程会加载环境中的代码，请确认文件来源可信。当前版本仍可回退。"))
            await Apply(ForCurrent("upgrade", file.FileName), "私有包已切换，旧版本保留在历史中。");
    }

    private async void SwitchGroup(object sender, RoutedEventArgs e)
    {
        if (Item == null || Group == null) return;
        if (Confirm($"仅将「{Item.Name}」切换至「{Group.Label}」。保留当前本体和插件源码。"
            + "按目标 Python 核对依赖，必要时会下载新包。先前的环境会保留为快照。"))
            await Apply(ForCurrent("switch"), "运行环境已切换，其他工作区保持原版本。");
    }

    private async void RestoreVersion(object sender, RoutedEventArgs e)
    {
        if (Item == null || Version == null) return;
        if (Confirm($"将「{Item.Name}」切换至 {Describe(Version)}。\n私有包  {Versions(Version)}"))
            await Apply(ForCurrent("rollback", version: Version.Id), "版本已验证并切换。");
    }

    internal void TriggerVerify() => VerifyCurrent(this, new());

    private async void VerifyCurrent(object sender, RoutedEventArgs e)
    {
        if (Item != null && Confirm($"验证「{Item.Name}」的文件、包版本和加载路径。"))
            await Apply(ForCurrent("verify"), "已核对共享文件、私有版本、解释器路径及 Torch 实际导入位置。");
    }

    private void OpenDirectory(object sender, RoutedEventArgs e) => OpenPath((string)((FrameworkElement)sender).Tag);

    internal void OpenPath(string key)
    {
        if (parent == null) return;
        try
        {
            string path = key switch
            {
                "root" => Scanner.CheckedPath(parent),
                "models" => WorkspaceFiles.SharedModels(parent),
                "version" when Item != null => Scanner.CheckedPath(Item.Active.Path),
                _ when Item != null => new WorkspaceFiles(parent, Item).Folder(key),
                _ => throw new InvalidOperationException("请先选择工作区。")
            };
            Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = false, ArgumentList = { path } });
        }
        catch (Exception ex)
        {
            MessageBox.Show(Owner, ex.Message, "无法打开目录", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}

using Microsoft.Win32;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Hub;

public partial class VersionPanel : UserControl
{
    private const string Core = "ComfyUI";
    private record Entry(string Name, SourcePin Pin)
    {
        public string Title => $"{(Name == Core ? "ComfyUI 本体" : Name)}    ·    {Pin.Label}";
    }
    internal WorkspacePage Host { get; set; } = null!;
    private WorkspaceItem? current;
    private bool populating;
    internal bool Busy { get; private set; }
    private ChangeReview? review;
    private string? queryControl;
    private string? local;
    private Entry? Selected => Components.SelectedItem as Entry;
    private bool Importing => ImportTab.IsChecked == true;
    private bool Locked => current?.Locked?.Contains(Selected?.Name ?? "") == true;
    private string Component => Importing ? PluginName.Text.Trim() : Selected?.Name ?? "";
    private string? Repository => Importing ? Address.Text.Trim() :
        current?.Bindings?.GetValueOrDefault(Component) ?? Selected?.Pin.Repo;
    private string? Local => Importing && local == Address.Text ? local : null;
    private Window Owner => Window.GetWindow(this);

    public VersionPanel()
    {
        InitializeComponent();
        InstalledTab.IsChecked = true;
    }

    private void GoToInstall(object sender, RoutedEventArgs e) => ((MainWindow)Owner).InstallNav.IsChecked = true;

    private void Report(string text, bool warning = false)
    {
        Notice.Text = text;
        Notice.ToolTip = text;
        Notice.Foreground = warning ? Brushes.Firebrick : Brushes.DarkSlateGray;
        Notice.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    internal void RefreshState()
    {
        if (populating || Busy || Host == null) return;
        var next = Host.Item;
        Blank.Visibility = next == null ? Visibility.Visible : Visibility.Collapsed;
        Body.Visibility = next != null ? Visibility.Visible : Visibility.Collapsed;
        if (ReferenceEquals(current, next)) return;
        var previousName = Selected?.Name;
        current = next;
        if (current == null) return;
        populating = true;
        var rows = current.Active.Sources.OrderBy(x => x.Key != Core).ThenBy(x => x.Key)
            .Select(p => new Entry(p.Key, p.Value)).ToArray();
        Components.ItemsSource = rows;
        Components.SelectedItem = rows.FirstOrDefault(x => x.Name == previousName) ?? rows.FirstOrDefault();
        populating = false;
        SwitchView();
        Report("");
    }

    internal void SelectComponent(string? name)
    {
        RefreshState();
        if (current == null || Busy) return;
        var row = Components.Items.OfType<Entry>().FirstOrDefault(x => x.Name == name);
        if (row == null && name != null)
        {
            string source = Path.Combine(current.Active.Path, Core, "custom_nodes", name);
            if (Directory.Exists(source) || File.Exists(source))
            {
                OpenImport();
                UseLocal(source);
                Report("此插件还未登记。先预览本地文件，导入后即可关联上游。");
                return;
            }
        }
        InstalledTab.IsChecked = true;
        if (row != null) Components.SelectedItem = row;
    }

    internal async Task ReviewCore(string label)
    {
        SelectComponent(Core);
        if (current == null || Busy) return;
        if (Locked) { Report("请先解锁当前本体版本。", true); return; }
        Options.ItemsSource = new[] { new ReleaseOption(label, "", "", "本机版本") };
        Options.SelectedIndex = 0;
        await PreviewTarget();
    }

    internal void OpenImport()
    {
        RefreshState();
        if (Busy) return;
        ImportTab.IsChecked = true;
        SearchTerm.Focus();
    }

    internal void OpenCandidate(string term)
    {
        OpenImport();
        if (Busy || current == null) return;
        local = null;
        Results.ItemsSource = null;
        Results.Visibility = Visibility.Collapsed;
        Address.Clear();
        PluginName.Clear();
        SearchTerm.Text = term;
        ResetTarget();
        Report($"工作流提示「{term}」。请搜索并核对作者、仓库和节点，再选择版本预览依赖。");
    }

    private void TabSelected(object sender, RoutedEventArgs e)
    {
        if (!populating && current != null) SwitchView();
    }

    private void PickComponent(object sender, SelectionChangedEventArgs e)
    {
        if (!populating && current != null) SwitchView();
    }

    private void SwitchView()
    {
        InstalledCard.Visibility = InstalledTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ImportCard.Visibility = Importing ? Visibility.Visible : Visibility.Collapsed;
        Scroll.ScrollToTop();
        if (Selected is { } row && current != null)
        {
            var group = Host.CurrentCatalog.Groups.Single(x => x.Id == current.Active.Group);
            var source = row.Pin;
            string upstream = current.Bindings?.GetValueOrDefault(row.Name) ?? source.Repo;
            var consumers = Host.CurrentCatalog.Workspaces.Where(w => w.Active.Sources.TryGetValue(row.Name, out var s)
                && s.Digest == source.Digest).Select(w => w.Name);
            SourceInfo.Text = $"{source.Kind}    ·    {(source.Repo == "" ? "本地文件" : source.Repo)}" +
                (source.Commit.Length >= 10 ? $"    ·    {source.Commit[..10]}" : "");
            SourceInfo.ToolTip = source.Commit + "\n" + source.Digest;
            InstalledInfo.Text = $"Python {group.Python}   ·   PyTorch {group.Torch}   ·   使用此版本的工作区    {string.Join("、", consumers)}";
            if (current.Protected?.Contains("plugin:" + row.Name) == true) InstalledInfo.Text += "    ·    已标记保护";
            TogglePin.Content = Locked ? "解锁版本" : "锁定版本";
            BindingBox.Visibility = row.Name == Core ? Visibility.Collapsed : Visibility.Visible;
            BindingAddress.Text = upstream;
            BindingAddress.IsEnabled = Link.IsEnabled = !Locked;
            Unlink.Visibility = current.Bindings?.ContainsKey(row.Name) == true ? Visibility.Visible : Visibility.Collapsed;
            Unlink.IsEnabled = !Locked;
        }
        ResetTarget();
        Report("");
    }

    private void ResetTarget()
    {
        if (Options == null) return;
        ClearPreview();
        Options.ItemsSource = null;
        bool file = Local != null;
        bool enabled = Importing || !Locked;
        Check.Visibility = Options.Visibility = file ? Visibility.Collapsed : Visibility.Visible;
        Check.IsEnabled = !string.IsNullOrWhiteSpace(Repository) && Component != "" && !file;
        ReviewButton.IsEnabled = file && enabled && Component != "";
        TargetTitle.Text = file ? "预览本地插件" : "选择目标版本";
        Hint.Text = file ? "仅复制当前选择的插件。原目录和文件会留在原处。" :
            !enabled ? "版本已锁定。可以检查更新，解锁后才能应用。" :
            string.IsNullOrWhiteSpace(Repository) ? "请先指定公开的 GitHub 仓库。关联仓库只改变更新来源。" :
            Component == Core ? "读取官方正式版，同时检查前端、工作流模板和本体依赖。" :
            "检查仓库标签和最近提交，确认后只更新选中的工作区。";
    }

    private void ClearPreview()
    {
        review = null;
        Approval.Visibility = Visibility.Collapsed;
        Changes.IsExpanded = false;
    }

    private void OptionChanged(object sender, SelectionChangedEventArgs e)
    {
        ClearPreview();
        ReviewButton.IsEnabled = (Importing || !Locked) && (Local != null || Options.SelectedItem != null);
        if (!Importing && Options.SelectedItem is ReleaseOption target && Selected is { } row)
        {
            bool same = Component == Core ? target.Label == row.Pin.Label : target.Commit == row.Pin.Commit && Repository == row.Pin.Repo;
            ReviewButton.IsEnabled = !Locked && !same;
            Hint.Text = same ? "该版本正在使用。" : Locked ? "请先解锁版本。" :
                $"当前 {row.Pin.Label}    →    目标 {target.Label}    ·    变更仅应用于「{current?.Name}」";
        }
    }

    private WorkspaceRequest Request(string action) => Host.ForCurrent(action) with
    {
        Component = Component, Repo = Local == null ? Repository : null
    };

    private async Task<QueryResult?> Query(WorkspaceRequest request, string message)
    {
        if (Busy || Host.Running) return null;
        Busy = true;
        Host.Render();
        Host.RenderQueue();
        Scroll.IsEnabled = VersionTabs.IsEnabled = false;
        CancelQuery.IsEnabled = true;
        Inspecting.Visibility = CancelQuery.Visibility = Visibility.Visible;
        Report(message);
        try
        {
            var config = Host.SaveSettings() with { Task = Guid.NewGuid().ToString("N") };
            queryControl = Path.Combine(Host.Library, "ComfyUI-HubData", ".task-" + config.Task);
            var data = await Ipc.Work(request with { Network = config },
                t => Report($"{t.Stage}   {t.Item}   {t.Source}" + (t.Size > 0 ? $"    {100d * t.Offset / t.Size:F1}%" : "")));
            if (!CancelQuery.IsEnabled) { Report("查询已取消。"); return null; }
            Report(data.Result?.Warning ?? "", !string.IsNullOrEmpty(data.Result?.Warning));
            return data.Result;
        }
        catch (Exception ex) { Report(ex.Message, true); return null; }
        finally
        {
            try { if (queryControl != null) File.Delete(queryControl); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            queryControl = null;
            Inspecting.Visibility = CancelQuery.Visibility = Visibility.Collapsed;
            Scroll.IsEnabled = VersionTabs.IsEnabled = true;
            Busy = false;
            Host.Render();
            Host.RenderQueue();
        }
    }

    private void CancelPreview(object sender, RoutedEventArgs e)
    {
        if (queryControl == null) return;
        try
        {
            WorkspacePage.PublishCommand(queryControl, "cancel");
            CancelQuery.IsEnabled = false;
            Report("正在取消查询…");
        }
        catch (Exception ex) { Report(ex.Message, true); }
    }

    private async void CheckVersions(object sender, RoutedEventArgs e) => await LoadOptions();

    internal async Task LoadOptions()
    {
        if (Busy || current == null || Local != null) return;
        ResetTarget();
        var response = await Query(Request("releases"), "正在读取 GitHub 版本列表…");
        if (response?.Options is not { Length: > 0 } items) return;
        Options.ItemsSource = items;
        Options.SelectedIndex = 0;
        if (string.IsNullOrEmpty(response.Warning))
        {
            string latest = items[0].Label;
            string state = Importing ? "选择提交后可预览" : !ReviewButton.IsEnabled && !Locked ? "当前已是最新列出的版本" : $"最新列出的版本 {latest}";
            Report($"共 {items.Length} 个版本    ·    {state}");
        }
    }

    private async void InspectChange(object sender, RoutedEventArgs e) => await PreviewTarget();

    internal async Task PreviewTarget()
    {
        if (current == null) return;
        ClearPreview();
        var target = Options.SelectedItem as ReleaseOption;
        var response = await Query(Request("review") with { Local = Local,
            Ref = Component == Core ? target?.Label : target?.Commit }, "正在准备源码，核对文件和依赖…");
        await ShowReview(response);
    }

    internal async Task ReviewPlugin(RepositoryItem row)
    {
        RefreshState();
        if (current == null || Busy) return;
        if (current.Active.Sources.ContainsKey(row.Name))
            SelectComponent(row.Name);
        else
        {
            OpenImport();
            local = null;
            Address.Text = row.Origin.Contains('/') ? "https://github.com/" + row.Origin : "";
            PluginName.Text = row.Name;
        }
        ClearPreview();
        var response = await Query(Host.ForCurrent("review") with { Component = row.Name, Artifact = row.Key },
            "正在核对仓库文件和工作区依赖…");
        await ShowReview(response);
    }

    private async Task ShowReview(QueryResult? response)
    {
        if (response?.Review is not { } plan) return;
        review = plan;
        Approval.Visibility = Visibility.Visible;
        DiffTitle.Text = $"{plan.Component}    {plan.Original?.Label ?? "新安装"}  →  {plan.Source.Label}";
        string download = plan.DownloadBytes > 0 ? $"   ·   约需下载 {Package.FormatSize(plan.DownloadBytes)}" : "";
        Delta.Text = $"新增 {plan.Added}   ·   修改 {plan.Changed}   ·   移除 {plan.Removed}   ·   工具包 {plan.Packages.Length} 项{download}";
        Risk.Text = (plan.Suggestion.Length > 0 ? $"发现候选仓库 {plan.Suggestion}。导入后可自行关联。\n" : "") +
            (plan.Warning == "" ? "" : plan.Warning + "\n") +
            "确认后保留升级前快照，在新版本中验证依赖。原文件及其他工作区保持原样。";
        DiffList.Text = string.Join("\n", new[] { "来源    " + (plan.Source.Repo == "" ? "本地副本" : plan.Source.Repo),
            "提交    " + (plan.Source.Commit == "" ? "无" : plan.Source.Commit), "归档摘要    " + plan.Source.Digest,
            "", "需要下载或更换的工具包" }.Concat(plan.Packages.DefaultIfEmpty("可复用现有依赖"))
            .Concat(["", "文件变化（每类最多 30 项）"]).Concat(plan.Files));
        await Dispatcher.InvokeAsync(() => Scroll.ScrollToEnd(), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private async void ApplyChange(object sender, RoutedEventArgs e) => await ConfirmChange(false);
    private async void QueueChange(object sender, RoutedEventArgs e) => await ConfirmChange(true);

    private async Task ConfirmChange(bool queue)
    {
        if (current == null || review is not { } change) return;
        string origin = change.Source.Repo != "" ? change.Source.Repo : "已预览的本地文件";
        string action = queue ? "加入下载队列，执行时将自动创建快照" : "创建快照并应用";
        if (!Host.Confirm($"为「{current.Name}」{action}？\n{DiffTitle.Text}\n来源    {origin}\n{Delta.Text}\n" +
            $"{Risk.Text}\n下载的插件在启动时会运行。请先停止此工作区的服务。")) return;
        await CommitReview(change, queue);
    }

    internal ChangeReview? Pending => review;

    internal async Task<bool> CommitReview(ChangeReview change, bool queue = false)
    {
        var request = Host.ForCurrent("change") with
        {
            Name = $"{change.Component} · {change.Source.Label}", Review = change.Id
        };
        if (queue)
        {
            if (!await Host.Submit(request, "新版本和更新前快照已保存。", true)) return false;
            ClearPreview();
            ((MainWindow)Owner).QueueNav.IsChecked = true;
            return true;
        }
        bool ok = await Host.Apply(request, "新版本和更新前快照已保存。启动后请核对节点。");
        if (ok)
        {
            SelectComponent(change.Component);
            if (change.Suggestion.Length > 0 && change.Source.Kind == "手动导入")
            {
                BindingAddress.Text = change.Suggestion;
                Report("已填入检测到的仓库地址。点击「关联仓库」后才会用它检查版本。");
            }
        }
        return ok;
    }

    private async void LockComponent(object sender, RoutedEventArgs e)
    {
        if (Selected == null) return;
        await Host.Apply(Host.ForCurrent("lock") with { Component = Component, Locked = !Locked },
            Locked ? "可再次更换该组件的版本。" : "版本已锁定，更新来源也将保持不变。");
    }

    private async void BindRepo(object sender, RoutedEventArgs e)
    {
        string repo = BindingAddress.Text.Trim();
        if (repo == "") { Report("请输入 GitHub 仓库地址。", true); return; }
        if (MessageBox.Show(Owner, $"将「{Component}」的更新来源设为 {repo}？\n保留当前文件和版本，不会立即替换。",
            "关联仓库", MessageBoxButton.OKCancel) == MessageBoxResult.OK)
            await Host.Apply(Host.ForCurrent("bind") with { Component = Component, Repo = repo },
                "已保存更新来源，可检查上游版本。");
    }

    private async void UnbindRepo(object sender, RoutedEventArgs e) =>
        await Host.Apply(Host.ForCurrent("bind") with { Component = Component, Repo = "" }, "已取消自定义关联。");

    private async void SearchRegistry(object sender, RoutedEventArgs e) => await SearchNodes();
    private async void SearchKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; await SearchNodes(); }
    }
    internal async Task SearchNodes()
    {
        if (Busy || current == null) return;
        Results.Visibility = Visibility.Collapsed;
        Results.ItemsSource = null;
        Address.Clear();
        PluginName.Clear();
        var response = await Query(new(Host.Library, "search", SearchTerm.Text.Trim()), "正在查询 Comfy Registry…");
        if (response == null) return;
        if (response.Matches is not { Length: > 0 } matches) { Report("没有找到含公开 GitHub 仓库的匹配插件。"); return; }
        Results.ItemsSource = matches;
        Results.Visibility = Visibility.Visible;
        Results.SelectedIndex = 0;
        Report($"找到 {matches.Length} 项，选择后请核对发布仓库。版本来源为对应的 GitHub 仓库。");
    }

    private void ChooseResult(object sender, SelectionChangedEventArgs e)
    {
        if (Results.SelectedItem is not MatchInfo row) return;
        local = null;
        Address.Text = "https://github.com/" + row.Repo;
        PluginName.Text = row.Name;
    }

    private void AddressChanged(object sender, TextChangedEventArgs e)
    {
        if (PluginName == null || populating || !Importing) return;
        if (Address.Text != local)
        {
            local = null;
            var repo = Address.Text.Trim().TrimEnd('/');
            string name = repo.Split('/').Last();
            if (name.EndsWith(".git")) name = name[..^4];
            PluginName.Text = name;
        }
        ResetTarget();
    }
    private void NameChanged(object sender, TextChangedEventArgs e)
    {
        if (current != null && Importing) ResetTarget();
    }
    internal void UseLocal(string path)
    {
        local = path;
        Address.Text = path;
        string name = Path.GetFileName(path);
        if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) name = Path.GetFileNameWithoutExtension(name);
        PluginName.Text = name;
        ResetTarget();
    }
    private void PickFolder(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "选择要复制的插件目录" };
        if (picker.ShowDialog(Owner) == true) UseLocal(picker.FolderName);
    }
    private void PickFile(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Title = "从本机导入", Filter = "插件 ZIP 或单脚本|*.zip;*.py" };
        if (picker.ShowDialog(Owner) == true) UseLocal(picker.FileName);
    }

}

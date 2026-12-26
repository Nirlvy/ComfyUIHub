using Microsoft.Win32;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace Hub;

public partial class ResourcePanel : UserControl
{
    private MainWindow Main => (MainWindow)Window.GetWindow(this);
    private WorkspacePage Host => Main.WorkspaceView;
    private Catalog? catalog;
    private RepositoryInfo? inventory;
    private RepositoryItem? Row => Grid.SelectedItem as RepositoryItem;
    private bool selecting, listing;
    private static bool IsRuntime(RepositoryItem row) => row.Kind == "runtime" ||
        row.Kind == "package" && row.Name is "torch" or "torchvision" or "torchaudio";
    private static bool IsCorePackage(RepositoryItem row) => row.Kind == "package" &&
        (row.Name is "comfyui-frontend-package" or "comfyui-embedded-docs" ||
         row.Name.StartsWith("comfyui-workflow-templates", StringComparison.Ordinal));
    private string inferred = "";
    private static Visibility Show(bool on) => on ? Visibility.Visible : Visibility.Collapsed;
    internal Task Loading { get; private set; } = Task.CompletedTask;

    public ResourcePanel()
    {
        InitializeComponent();
        Kind.SelectedIndex = 0;
    }

    internal void Read(Catalog data)
    {
        if (ReferenceEquals(catalog, data))
        {
            UpdateButtons();
            return;
        }
        catalog = data;
        inventory = null;
        selecting = true;
        Target.ItemsSource = data.Workspaces;
        Target.SelectedItem = Host.Item;
        selecting = false;
        Loading = Load(data);
    }

    private void Notice(string text)
    {
        Error.Text = text;
        Error.Visibility = Show(!string.IsNullOrEmpty(text));
    }

    private async Task Load(Catalog data)
    {
        Notice("");
        Render();
        Summary.Text = "正在核对工作区、历史版本和快照的引用…";
        try
        {
            var result = await Ipc.Work(new WorkspaceRequest(Host.Library, "resources"));
            if (!ReferenceEquals(catalog, data)) return;
            inventory = result.Result?.Repository ?? throw new InvalidDataException("未收到资源仓库记录。");
            Render();
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(catalog, data)) { Summary.Text = ""; Notice(ex.Message); }
        }
    }

    private void KindChanged(object sender, RoutedEventArgs e)
    {
        if (Add == null || Grid == null) return;
        Acquire.Visibility = Visibility.Collapsed;
        Unused.Visibility = Show(Kind.SelectedIndex != 0);
        Unused.IsChecked = false;
        Add.Content = Kind.SelectedIndex switch { 0 => "下载本体", 1 => "添加插件", _ => "按包名安装" };
        Filter.Clear();
        Render();
    }

    private void Changed(object sender, RoutedEventArgs e) => Render();

    private void Render()
    {
        if (Kind.SelectedIndex < 0 || Grid == null) return;
        var text = Filter.Text.Trim();
        bool Match(RepositoryItem r) => Kind.SelectedIndex switch
        {
            0 => r.Kind is "runtime" or "core" || r.Name is "sageattention" or "flash-attn" or "xformers",
            1 => r.Kind == "plugin",
            _ => r.Kind == "package"
        };
        var view = (inventory?.Items ?? []).Where(r => Match(r) && (Unused.IsChecked != true || r.Removable) &&
            (text.Length == 0 || $"{r.Name} {r.Version} {r.InUse} {r.Origin} {string.Join(" ", r.History)}"
                .Contains(text, StringComparison.OrdinalIgnoreCase))).ToArray();
        var previous = Row;
        Grid.ItemsSource = view;
        Grid.SelectedItem = view.FirstOrDefault(r => r.Key == previous?.Key && r.Name == previous.Name &&
            r.Version == previous.Version) ?? view.FirstOrDefault();
        Empty.Visibility = Show(view.Length == 0 && inventory != null);
        Summary.Text = $"{view.Length} 项   ·   " + (Kind.SelectedIndex switch
        {
            0 => "本体下载后可在首页选择。切换 Python 或 PyTorch 会保留当前本体。",
            1 => "插件按来源和版本保存。应用时会复制到选定的工作区。",
            _ => "多个工作区可复用同一安装包。有历史引用、快照或保护标记的版本会保留。"
        });
        Recover.Visibility = Show(inventory?.Pending > 0);
        Recover.Content = $"清理 {inventory?.Pending} 个中断任务目录";
        Storage.Visibility = Show(inventory?.Space != null);
        if (inventory?.Space is { } space) RenderStorage(space);
        UpdateButtons();
    }

    private void RenderStorage(RepositorySpace space)
    {
        static string Bytes(long size) => size < 0 ? "未知" : size < 1024 ? $"{size} B" : Package.FormatSize(size);
        Storage.Header = "全库空间估算    ·    " + (space.Reclaimable == 0
            ? "暂无可清理的独立归档" : $"可清理归档约 {Bytes(space.Reclaimable)}");
        StorageBreakdown.Text = $"当前版本私有文件 {Bytes(space.Current)}    ·    历史版本 {Bytes(space.History)}" +
            $"    ·    共享环境 {Bytes(space.Shared)}\n快照归档 {Bytes(space.Snapshots)}    ·    资源归档 {Bytes(space.Archives)}";
        StorageHint.Text = "按管理库记录和归档大小估算，重复引用只计一次。未计入模型、输入输出和软件随附文件。" +
            (space.Shared < 0 ? "现有记录无法单独核算共享层大小。" : "") +
            (space.Reclaimable > 0 ? "\n在「插件」或「Python 包」勾选「仅可移除」，逐项核对后移出。共用归档需移出全部名称才可释放空间。" : "");
    }

    private void Selected(object sender, SelectionChangedEventArgs e)
    {
        AllReferences.IsExpanded = false;
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        if (catalog == null) return;
        bool idle = !Host.Running && !Host.Checking && !listing && Host.ReadError == null;
        var w = Host.Item;
        bool canEdit = idle && w != null && !Host.IsServing(w.Id);
        if (!ReferenceEquals(Target.SelectedItem, w))
        {
            selecting = true;
            Target.SelectedItem = w;
            selecting = false;
        }
        Reload.IsEnabled = !Host.Running && !Host.Checking;
        Add.IsEnabled = Kind.SelectedIndex == 2 ? canEdit : idle;
        Add.ToolTip = Kind.SelectedIndex == 2 && w == null ? "请先创建工作区以确定 Python 和 PyTorch 版本。" : null;
        Acquire.IsEnabled = Recover.IsEnabled = idle;
        Details.Visibility = Show(Row != null);
        if (Row is not { } row) return;
        Title.Text = $"{row.Name}    ·    {row.VersionText}";
        Title.ToolTip = Title.Text;
        Remove.Visibility = Show(row.Removable);
        Remove.IsEnabled = idle;
        Target.Visibility = Show(catalog.Workspaces.Length > 0);
        Target.IsEnabled = idle;
        bool inUse = w != null && row.Current.Contains(w.Name);
        bool runtime = IsRuntime(row);
        Use.Content = w == null ? "创建工作区" : runtime ? "管理运行环境" : IsCorePackage(row) ? "选择本体" :
            inUse ? "已选用" : "预览使用";
        Use.IsEnabled = idle && (w == null || runtime || IsCorePackage(row) || (canEdit && !inUse &&
            (row.Kind == "core" || row.Size > 0 || row.Kind == "package" && row.Key.Length == 0)));
        Location.Text = (row.Origin.Length > 0 ? row.Origin : "共享运行环境") +
            (row.Key.Length == 64 ? "    ·    标识 " + row.Key[..12] : "") +
            (row.Kind == "package" && row.Key.Length == 0 ? "    ·    无独立归档，使用前需重新解析" : "");
        Location.ToolTip = row.Origin + "\n" + row.Key;
        var refs = new List<string>();
        void AddRefs(string kind, string[] entries)
        {
            if (entries.Length > 0) refs.Add(kind + "  " + string.Join("、", entries));
        }
        AddRefs("当前", row.Current);
        AddRefs("已保护", row.Protected);
        AddRefs("历史工作区", row.History);
        if (row.Snapshots.Length > 0) refs.Add("快照\n" + string.Join("\n", row.Snapshots));
        AllReferences.Visibility = Show(refs.Count > 0);
        ReferenceInfo.Text = refs.Count > 0 ?
            $"{row.Current.Length} 个工作区正在使用    ·    {row.History.Length} 个工作区有历史引用    ·    {row.Snapshots.Length} 份快照" +
            (row.Protected.Length > 0 ? $"    ·    {row.Protected.Length} 个工作区已保护" : "") :
            row.Bundled ? "随程序提供，所有工作区均可选用。" : "暂无工作区引用。";
        ReferenceList.Text = string.Join("\n", refs);
    }

    private void ChangeTarget(object sender, SelectionChangedEventArgs e)
    {
        if (selecting || Target.SelectedItem is not WorkspaceItem item) return;
        Host.SelectWorkspace(item.Id);
        UpdateButtons();
    }

    private async void UseSelected(object sender, RoutedEventArgs e)
    {
        if (Row is not { } row) return;
        if (Host.Item == null) { Host.InstallTab.IsChecked = true; return; }
        if (IsRuntime(row)) { Main.GoTo(Main.OverviewNav); return; }
        if (IsCorePackage(row)) { Main.GoTo(Main.HomeNav); return; }
        switch (row.Kind)
        {
            case "core":
                Main.GoTo(Main.VersionNav);
                await Host.VersionPage.ReviewCore(row.Version);
                break;
            case "plugin":
                Main.GoTo(Main.VersionNav);
                await Host.VersionPage.ReviewPlugin(row);
                break;
            case "package":
                Main.PackageSheet.Open($"{row.Name}=={row.Version}", artifact: row.Key == "" ? null : row.Key);
                await Main.PackageSheet.Preview();
                break;
            default: Main.GoTo(Main.OverviewNav); break;
        }
    }

    private async void Refresh(object sender, RoutedEventArgs e)
    {
        if (!await Host.Apply(new(Host.Library, "list"), "仓库已刷新。")) Notice(Host.LastMessage);
    }

    private void Prepare(object sender, RoutedEventArgs e)
    {
        Notice("");
        if (Kind.SelectedIndex == 2) { Main.PackageSheet.Open(); return; }
        bool core = Kind.SelectedIndex == 0;
        Acquire.Visibility = Visibility.Visible;
        CoreFields.Visibility = Show(core);
        PluginFields.Visibility = ImportLocal.Visibility = Show(!core);
        AcquireTitle.Text = core ? "下载 ComfyUI 本体" : "保存插件版本";
        AcquireHint.Text = core ? "输入正式版号，如 v0.49.0。下载源码后，可在首页搭配任意工作区预览使用。" :
            "仅保存归档。应用到工作区之前不会安装依赖或执行插件。";
        if (core) TagInput.Focus(); else Repo.Focus();
    }

    private void Hide(object sender, RoutedEventArgs e) => Acquire.Visibility = Visibility.Collapsed;

    private async void Releases(object sender, RoutedEventArgs e)
    {
        if (listing) return;
        listing = true;
        UpdateButtons();
        Notice("");
        AcquireHint.Text = "正在获取官方版本…";
        try
        {
            var data = await Ipc.Work(new(Host.Library, "core-list", Network: Host.SaveSettings()));
            var versions = (data.Result?.Options ?? []).Select(x => x.Label).Distinct().ToArray();
            TagInput.ItemsSource = versions;
            TagInput.Text = versions.FirstOrDefault(v => inventory?.Items.Any(i => i.Kind == "core" && i.Version == v) != true) ?? "";
            Notice(data.Result?.Warning ?? "");
        }
        catch (Exception ex) { Notice(ex.Message); }
        finally
        {
            listing = false;
            AcquireHint.Text = "选择官方版本或输入正式版号。下载不会切换工作区。";
            UpdateButtons();
        }
    }

    private void RepoChanged(object sender, TextChangedEventArgs e)
    {
        if (NodeName == null) return;
        var next = Repo.Text.Trim().TrimEnd('/').Split('/').Last();
        if (next.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) next = next[..^4];
        if (NodeName.Text.Length == 0 || NodeName.Text == inferred) NodeName.Text = next;
        inferred = next;
    }

    private async void Download(object sender, RoutedEventArgs e)
    {
        bool core = Kind.SelectedIndex == 0;
        string address = Repo.Text.Trim().TrimEnd('/');
        if (core && TagInput.Text.Trim().Length == 0) { Notice("请先选择或输入正式版号。"); return; }
        if (!core && (!System.Text.RegularExpressions.Regex.IsMatch(address,
            @"^(?:https://github\.com/|github\.com/)?[A-Za-z0-9-]+/[A-Za-z0-9_.-]+$") || NodeName.Text.Trim().Length == 0))
        { Notice("请输入无凭据的 GitHub 仓库地址和插件目录名。"); return; }
        if (!core && Commit.Text.Trim().Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(Commit.Text.Trim(), "^[0-9a-f]{40}$"))
        { Notice("请填写 40 位提交号，或留空使用最新提交。"); return; }
        WorkspaceRequest job = core ? new(Host.Library, "core-add", Ref: TagInput.Text.Trim()) :
            new(Host.Library, "plugin-add", Component: NodeName.Text.Trim(), Repo: address, Ref: Commit.Text.Trim());
        Acquire.Visibility = Visibility.Collapsed;
        Main.GoTo(Main.QueueNav);
        await Host.Apply(job, "已存入资源仓库，工作区保持原样。");
    }

    private async void Import(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "选择要存入仓库的插件文件夹" };
        if (picker.ShowDialog(Main) != true) return;
        var name = string.IsNullOrWhiteSpace(NodeName.Text) ? new DirectoryInfo(picker.FolderName).Name : NodeName.Text.Trim();
        if (await Host.Apply(new(Host.Library, "plugin-import", Component: name, Local: picker.FolderName),
                "插件已存入仓库，原文件夹保留。")) Acquire.Visibility = Visibility.Collapsed;
        else Notice(Host.LastMessage);
    }

    private async void Prune(object sender, RoutedEventArgs e)
    {
        if (Row is not { Removable: true } row || MessageBox.Show(Main,
            row.SharedArchive ? $"移除 {row.Name} {row.Version} 的仓库记录？其他插件共用的归档将保留。" :
                $"移除无引用的 {row.Name} {row.Version} 归档？将释放 {row.SizeText}。再次使用需要重新下载或导入。",
            "移出资源仓库", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        if (!await Host.Apply(new(Host.Library, "prune", Ref: row.Key), "已移除未使用的归档。")) Notice(Host.LastMessage);
    }

    private async void Reclaim(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(Main, "清理已中断的安装任务？将再次核对引用，只移除任务记录中的未提交目录。",
            "清理中断任务", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        if (!await Host.Apply(new(Host.Library, "recover"), "已清理中断任务。")) Notice(Host.LastMessage);
    }
}

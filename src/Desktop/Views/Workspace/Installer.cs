using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;

namespace Hub;

public partial class WorkspacePage
{
    private bool installing, detecting, updating;
    private HardwareReport? hardware;
    private readonly Dictionary<string, Dictionary<string, string[]>> builds = [];
    private readonly JsonElement wheelLock;
    internal string? Recommended => hardware?.RecommendedDevice;
    internal HardwareReport? DetectedHardware => hardware;
    internal Task Detection { get; private set; } = Task.CompletedTask;
    private void ViewInstaller(object sender, RoutedEventArgs e)
    {
        ((MainWindow)Owner).GoTo(((MainWindow)Owner).InstallNav);
        InstallTab.IsChecked = true;
    }
    internal void ChooseTemplate(object sender, RoutedEventArgs e)
    {
        TemplateChoice.SelectedIndex = ((FrameworkElement)sender).Tag as string == "common" ? 1 : 0;
        ViewInstaller(sender, e);
        WorkspaceBody.ScrollToHome();
        UpdateBuild();
    }

    private void GoToNetwork(object sender, RoutedEventArgs e)
    {
        ((MainWindow)Owner).GoTo(((MainWindow)Owner).SettingsNav);
        Settings.EditInstallNetwork();
    }

    internal void ReturnFromNetwork()
    {
        ViewInstaller(this, new());
        EditMirror.Focus();
    }

    private void ViewWorkspaces(object sender, RoutedEventArgs e)
    {
        if (sender == ToWork)
        {
            if (completedWorkspace != null) SelectWorkspace(completedWorkspace);
            DismissJob(sender, e);
        }
        ((MainWindow)Owner).GoTo(((MainWindow)Owner).WorkNav);
    }
    internal void ViewVersions(object sender, RoutedEventArgs e) => ((MainWindow)Owner).GoTo(((MainWindow)Owner).VersionNav);

    internal void SetMode(bool install, bool showQueue, bool versions, bool settings)
    {
        bool regular = !showQueue && !versions && !settings;
        WorkspaceBody.Visibility = regular ? Visibility.Visible : Visibility.Collapsed;
        FolderRow.Visibility = regular && !install && Item == null ? Visibility.Visible : Visibility.Collapsed;
        QueuePage.Visibility = showQueue ? Visibility.Visible : Visibility.Collapsed;
        VersionPage.Visibility = versions ? Visibility.Visible : Visibility.Collapsed;
        Settings.Visibility = settings ? Visibility.Visible : Visibility.Collapsed;
        if (showQueue)
        {
            RenderQueue();
            _ = CacheUsage();
        }
        if (versions) VersionPage.RefreshState();
        if (settings) Settings.ShowArgs();
        else Settings.EndInstallNetwork();
        installing = install;
        WorkspaceBody.ScrollToHome();
        if (install && InstallName.Text.Length == 0) SuggestName();
        if (install && hardware == null && !detecting) Detection = Detect();
        Render();
    }

    private void SuggestName()
    {
        var occupied = catalog.Workspaces.Select(x => x.Name)
            .Concat(queue?.Entries.Where(x => x.Request.Action == "install" && x.CanRun)
                .Select(x => x.Request.Name) ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var value = "我的工作区";
        for (int i = 2; occupied.Contains(value); i++) value = $"我的工作区 {i}";
        InstallName.Text = value;
    }

    private void MaintenanceTab(object sender, RoutedEventArgs e)
    {
        Assets.Visibility = sender == AssetsTab ? Visibility.Visible : Visibility.Collapsed;
        Installation.Visibility = sender == InstallTab ? Visibility.Visible : Visibility.Collapsed;
        Render();
    }

    private JsonElement InitializeInstaller()
    {
        Settings.Host = this;
        InstallTab.IsChecked = true;
        TemplateChoice.SelectionChanged += (_, _) => UpdateBuild();
        using var data = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "analysis", "wheels.json")));
        foreach (var py in data.RootElement.EnumerateObject())
            builds.Add(py.Name, py.Value.GetProperty("torch").EnumerateObject().ToDictionary(
                torch => torch.Name, torch => torch.Value.EnumerateObject().Select(device => device.Name).ToArray()));
        PythonChoice.ItemsSource = builds.Keys;
        PythonChoice.SelectionChanged += (_, _) => SelectManually();
        TorchChoice.SelectionChanged += (_, _) => SelectManually();
        Device.SelectionChanged += (_, _) => SelectManually();
        return data.RootElement.Clone();
    }

    private void CheckHardware(object sender, RoutedEventArgs e) => Detection = Detect();

    private async Task Detect()
    {
        if (detecting) return;
        detecting = true;
        Redetect.IsEnabled = NewGroup.IsEnabled = false;
        HardwareTitle.Text = "正在检测硬件…";
        try
        {
            hardware = await Hardware.Detect();
            var card = hardware.Nvidia.FirstOrDefault();
            HardwareTitle.Text = card?.Name ?? hardware.Adapters.FirstOrDefault() ?? "CPU 模式";
            HardwareTitle.ToolTip = string.Join("\n", hardware.Adapters);
            GpuInfo.Text = card == null ? hardware.Warning ?? "未检测到可核验的 NVIDIA 驱动，推荐 CPU 模式。" :
                string.Join("\n", hardware.Nvidia.Select(g =>
                  (hardware.Nvidia.Length > 1 ? g.Name + "   ·   " : "") +
                  $"显存 {g.MemoryMiB / 1024d:F1} GiB   ·   驱动 {g.Driver}   ·   算力 {HardwareReport.Version(g.Compute)}")) +
                  (hardware.Cuda > 0 ? $"   ·   驱动最高支持 CUDA {HardwareReport.Version(hardware.Cuda)}" : "   ·   CUDA 支持未知");
            SystemInfo.Text = hardware.Cpu + (hardware.Ram > 0 ? $"   ·   内存 {hardware.Ram / 1073741824d:F0} GiB" : "");
            UpdateBuild();
        }
        finally
        {
            detecting = false;
            Redetect.IsEnabled = true;
            Render();
        }
    }

    internal void SelectAutomatic(object sender, RoutedEventArgs e) => UpdateBuild();

    private void SelectManually()
    {
        if (updating || hardware == null) return;
        Automatic.IsChecked = false;
        UpdateBuild();
    }

    private void UpdateBuild()
    {
        if (updating || hardware == null) return;
        updating = true;
        try
        {
            bool auto = Automatic.IsChecked == true;
            string recommended = hardware.RecommendedDevice;
            bool legacy = recommended == "cu126";
            string py = legacy ? "3.12.10" : "3.13.17";
            string torch = legacy ? "2.8.0" : "2.9.1";
            Choices.IsEnabled = true;
            var selectedTorch = TorchChoice.SelectedItem as string;
            var selectedDevice = Device.SelectedValue as string;
            if (auto || PythonChoice.SelectedItem == null) PythonChoice.SelectedItem = py;
            var options = builds[(string)PythonChoice.SelectedItem];
            TorchChoice.ItemsSource = options.Keys;
            TorchChoice.SelectedItem = !auto && selectedTorch != null && options.ContainsKey(selectedTorch)
                ? selectedTorch : torch;
            var available = options[(string)TorchChoice.SelectedItem];
            Device.ItemsSource = available.ToDictionary(k => k, HardwareReport.Label);
            var key = !auto && selectedDevice != null && available.Contains(selectedDevice) ? selectedDevice :
                available.Contains(recommended) ? recommended :
                available.Where(k => k != "cpu" && hardware.Incompatible(k) == null).OrderDescending().FirstOrDefault() ?? "cpu";
            Device.SelectedValue = key;
            string? problem = hardware.Incompatible(key);
            Advice.Text = problem != null ? problem + " 建议改用 " + HardwareReport.Label(recommended) + "。" :
                !auto ? $"本次使用 {HardwareReport.Label(key)}。本机推荐 Python {py}  ·  PyTorch {torch}  ·  {HardwareReport.Label(recommended)}" :
                key == "cpu" ? "当前硬件或驱动信息不足以推荐 CUDA。可在上方手动指定版本。" :
                "已按显卡架构和驱动选择版本。CUDA 运行库随 PyTorch 安装，保留现有系统驱动。";
            Advice.Foreground = problem != null ? Brushes.Firebrick : new SolidColorBrush(Color.FromRgb(73,99,123));
            // The 2.8 CPU wheel alone expands to over 2 GiB of static libraries.
            // The staging and shared directories coexist during verification.
            int reserve = (key, TorchChoice.SelectedItem as string) switch
            {
                ("cpu", "2.8.0") => 12,
                ("cpu", _) => 6,
                ("cu130", _) => 15,
                (_, "2.8.0") => 24,
                _ => 20
            };
            string free = "";
            try
            {
                var disk = new DriveInfo(Path.GetPathRoot(parent ?? AppContext.BaseDirectory)!);
                double gib = disk.AvailableFreeSpace / 1073741824d;
                free = $"   ·   {disk.Name[..2]} 可用 {gib:F1} GiB";
                Space.Foreground = gib < reserve ? Brushes.Firebrick : Advice.Foreground;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            Space.Text = $"首次建议预留 {reserve} GiB{free}\n安装将验证 Python 和 PyTorch，模型另行准备。";
        }
        finally { updating = false; }
        EstimateDownload();
    }

    internal NetworkSettings SaveSettings() => Settings.Saved.Downloads;
    internal void RememberWorkspace() => Settings.Remember(Item?.Id);

    private string DataRoot => Path.Combine(parent!, "ComfyUI-HubData");
    private static bool BundledFile(string name) => File.Exists(Path.Combine(AppContext.BaseDirectory, "runtime", name));
    private bool HasPython(RuntimeGroup g) => parent != null && File.Exists(Path.Combine(DataRoot, "python", g.PythonId, "python.exe"));

    internal string PythonSummary
    {
        get
        {
            var installed = catalog.Groups.Where(HasPython).Select(g => g.Python).Distinct().ToArray();
            var included = builds.Keys.Where(x => BundledFile(x.StartsWith("3.12.") ? "python312.zip" : "python.zip")).ToArray();
            return (installed.Length > 0 ? $"工作区 Python 已安装   {string.Join("、", installed)}" :
                catalog.Groups.Length > 0 ? "工作区 Python 文件缺失" : "工作区 Python 未安装") +
                (included.Length > 0 ? $"    ·    已内置 {string.Join(" / ", included)} 安装包" : "    ·    解释器安装包缺失");
        }
    }

    internal string? RuntimeProblem(WorkspaceItem w)
    {
        var g = catalog.Groups.Single(r => r.Id == w.Active.Group);
        if (!HasPython(g)) return "Python 文件缺失，请在环境维护中检查安装。";
        if (!File.Exists(Path.Combine(w.Active.Path, "venv", "Scripts", "python.exe"))) return "工作区解释器缺失，请检查版本或恢复快照。";
        if (!File.Exists(Path.Combine(DataRoot, "torch", g.TorchId, "torch", "__init__.py"))) return "PyTorch 文件缺失，请检查环境。";
        if (!File.Exists(Path.Combine(w.Active.Path, "ComfyUI", "main.py"))) return "本体文件缺失，请恢复快照。";
        return null;
    }

    private void ShowInstalled()
    {
        if (parent == null) return;
        InstalledPython.Text = ReadError == null ? PythonSummary : "安装状态未知，管理库读取失败";
        RuntimeSummary.Text = Item is { } w && ActiveRuntime is { } g ?
            $"「{w.Name}」选用 Python {g.Python}   ·   PyTorch {g.Torch}   ·   " +
            (RuntimeProblem(w) ?? $"{catalog.Workspaces.Count(x => catalog.Groups.Single(r => r.Id == x.Active.Group).PythonId == g.PythonId)} 个工作区使用此 Python。启动前会核验文件与版本。")
            : "Hub 自带的管理用 Python 仅用于安装和检查，不参与工作区运行。";
        Bundled.Text = BundledFile("core.zip") ? "ComfyUI 0.41.0 安装包已内置。模型另行准备。" : "本体需下载。";
        StoragePath.Text = DataRoot;
        OpenStorage.ToolTip = Directory.Exists(DataRoot) ? DataRoot : $"安装时创建数据目录，先打开软件目录 {parent}";
        var settings = Settings.Saved;
        bool official = settings.Mode == "official";
        NetworkSummary.Text = (official ? "仅使用官方源" : "中国大陆镜像优先，官方源回退") +
            (settings.Proxy switch { "" => "   ·   直连", "system" => "   ·   系统代理", _ => "   ·   HTTP 代理" });
        static string First(string[]? list, string fallback) =>
            list is [var url, ..] && Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : fallback;
        SourceNames.Text = official ? "Python 包 · PyPI     PyTorch · 官方" :
            $"Python 包 · {First(settings.PypiMirrors, "清华 TUNA")}     PyTorch · {First(settings.TorchMirrors, "上海交大")}";
        if (AssetsTab.IsChecked == true) Assets.Read(catalog);
        EstimateDownload();
    }

    private void EstimateDownload()
    {
        if (parent == null || Device.SelectedValue is not string device ||
            PythonChoice.SelectedItem is not string python || TorchChoice.SelectedItem is not string torch) return;
        var profile = wheelLock.GetProperty(python);
        var list = profile.GetProperty("base").EnumerateObject().Concat(
            profile.GetProperty("torch").GetProperty(torch).GetProperty(device).EnumerateObject()).ToArray();
        var installed = catalog.Groups.FirstOrDefault(g => !g.Variant && g.Device == device && g.Python == python &&
            g.Source == "ComfyUI 0.41.0" && list.All(x => g.Packages.GetValueOrDefault(x.Name) == x.Value.GetProperty("version").GetString()));
        // bootstrap.prepare stages the base downloads. add_plugins retains template wheels in the repository.
        var needed = installed == null ? list.Select(x => (Package: x, Folder: "downloads")) : [];
        if (TemplateChoice.SelectedIndex == 1)
            needed = needed.Concat(profile.GetProperty("plugins").EnumerateObject().Select(x => (x, "wheels")));
        long total = 0, downloaded = 0;
        foreach (var (item, folder) in needed)
        {
            var value = item.Value;
            long size = value.GetProperty("size").GetInt64();
            var url = new Uri(value.GetProperty("url").GetString()!);
            string file = Path.Combine(DataRoot, folder, value.GetProperty("sha256").GetString()!,
                Uri.UnescapeDataString(Path.GetFileName(url.AbsolutePath)));
            var cache = new FileInfo(file);
            if (cache.Exists && cache.Length == size) downloaded += size;
            else total += size;
        }
        string ready = installed != null ? "复用已安装的运行环境" : HasMatchingPython(python) ? "本机已安装此 Python，需准备所选组合" : "首次安装此组合";
        Estimate.Text = "ComfyUI 0.41.0    ·    " + ready + (downloaded > 0 ? $"    ·    已下载待校验 {Package.FormatSize(downloaded)}" : "") +
            (total > 0 ? $"    ·    预计下载 {Package.FormatSize(total)}" : "    ·    预计下载 0 B，依赖均在本机");
        bool HasMatchingPython(string version) => catalog.Groups.Any(g => g.Python == version && HasPython(g));
    }
}

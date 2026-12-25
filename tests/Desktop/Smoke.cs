#if DEBUG
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Hub;

public partial class WorkspacePage
{
    internal async Task TestDownload(Func<string, Task> capture)
    {
        string fixture = Path.GetFullPath("build/checks/Python312-下载");
        if (!File.Exists(Path.Combine(fixture, "ComfyUI-HubData", "catalog.sqlite")))
            throw new InvalidDataException("Need dedicated 3.12 CPU fixture");
        await Enter(fixture);
        await Detection;
        var count = catalog.Groups.Length;
        if (!catalog.Groups.Any(g => g.Python == "3.12.10" && g.Torch == "2.8.0+cpu"))
            throw new InvalidDataException("Missing runtime");
        PythonChoice.SelectedItem = "3.12.10";
        TorchChoice.SelectedItem = "2.8.0";
        Device.SelectedValue = "cpu";
        Gguf.IsChecked = true;
        if (Automatic.IsChecked == true || Device.Text != "CPU" || PythonChoice.Text != "3.12.10")
            throw new InvalidOperationException("Manual selection failed");
        Settings.Proxy.SelectedIndex = 2;
        Settings.ProxyAddress.Text = "http://127.0.0.1:7890";
        Settings.Save(this, new());
        Settings.Proxy.SelectedIndex = 0;
        Settings.Load(fixture);
        if (Settings.Proxy.SelectedIndex != 2 || Settings.ProxyAddress.Visibility != Visibility.Visible) throw new InvalidOperationException("Proxy settings");
        Settings.Proxy.SelectedIndex = 0;
        Settings.Save(this, new());
        var install = new WorkspaceRequest(fixture, "install", "下载测试 " + DateTime.Now.Ticks, Device.SelectedValue as string,
            Chosen, Share: true, Python: PythonChoice.Text, Torch: TorchChoice.Text);
        string success = "安装完成。前往「工作区」即可启动。";
        var task = Apply(install, success);
        while (!task.IsCompleted && !Pause.IsEnabled) await Task.Delay(10);
        if (task.IsCompleted) throw new InvalidOperationException("No transfer messages " + State.Text);
        PauseJob(this, new RoutedEventArgs());
        await capture("download-paused");
        CancelJob(this, new RoutedEventArgs());
        if (await task || !Retry.IsVisible || retryRequest == null)
            throw new InvalidOperationException("Expected cancellation");
        if ((await Ipc.Work(new(fixture, "list"))).Groups.Length != count)
            throw new InvalidDataException("Cancelled installation leaked");
        var retry = Apply(retryRequest, successMessage);
        while (!retry.IsCompleted && !Pause.IsEnabled) await Task.Delay(10);
        await capture("download");
        if (!await retry || catalog.Groups.Length != count + 1 || !ToWork.IsVisible)
            throw new InvalidOperationException("Retry failed " + State.Text);
        await capture("installed");
    }
}

public partial class MainWindow
{
    internal async Task TestDownload()
    {
        Opacity = 0;
        ShowInTaskbar = false;
        Show();
        await WorkspaceView.Enter(Path.GetFullPath("build/checks/Python312-下载"));
        InstallNav.IsChecked = true;
        await WorkspaceView.TestDownload(async file =>
        {
            await Dispatcher.InvokeAsync(() => {}, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            SaveFrame((FrameworkElement)Content, file);
        });
        Close();
    }

    private static void SaveFrame(FrameworkElement panel, string file)
    {
        panel.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)panel.ActualWidth, (int)panel.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(panel);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        Directory.CreateDirectory("build/screenshots");
        using var output = File.Create(Path.Combine("build/screenshots", file + ".png"));
        encoder.Save(output);
    }
    internal async Task Smoke(string directory)
    {
        Opacity = 0;
        ShowInTaskbar = false;
        Show();
        var panel = (FrameworkElement)Content;
        void Check(bool valid, string title)
        {
            if (!valid) throw new InvalidOperationException(title);
        }
        async Task Capture(string file)
        {
            await Task.Delay(450);
            await Dispatcher.InvokeAsync(() => {}, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            SaveFrame(panel, file);
        }
        await WorkspaceView.Enter();
        Check(WorkspaceView.Location.ToolTip?.ToString() == Path.Combine(WorkspacePage.AppRoot, "ComfyUI-HubData"),
              "App-local storage");
        var blank = Directory.CreateDirectory("build/checks/空白库").FullName;
        await WorkspaceView.Enter(blank);
        await WorkspaceView.Detection;
        Check(WorkspaceView.Item == null && Home.Welcome.Visibility == Visibility.Visible, "Empty installation");
        await Capture("welcome");
        WorkNav.IsChecked = true;
        await Capture("empty-workspaces");
        Check(WorkspaceView.FirstHint.IsVisible, $"Template landing {current.Name} {WorkspaceView.Visibility} / {WorkspaceView.Overview.Visibility} / {WorkspaceView.FirstHint.Visibility} {WorkspaceView.Item?.Name} {WorkspaceView.State.Text}");
        InstallNav.IsChecked = true;
        await WorkspaceView.Detection;
        Check(WorkspaceView.Automatic.IsChecked == true && WorkspaceView.NewGroup.IsEnabled &&
            WorkspaceView.Settings.Mirror.SelectedIndex == 0 && WorkspaceView.Device.SelectedIndex >= 0, "Missing recommendation");
        Check(Hardware.Parse("", 0, [], "", "").RecommendedDevice == "cpu", "CPU fallback");
        Check(Hardware.Parse("", 0, [], "GPU, 12288, 560, 8.6", "CUDA Version: 12.6").RecommendedDevice == "cu126", "12.6");
        Check(Hardware.Parse("", 0, [], "GPU, 12288, 570, 12.0", "CUDA Version: 12.6").RecommendedDevice == "cpu", "Blackwell");
        Check(Hardware.Parse("", 0, [], "GPU, 12288, 621, 12.0", "CUDA UMD version : 13.5").RecommendedDevice == "cu130", "13.0");
        Check(Hardware.Parse("", 0, [], "GPU, 12288, 570, 12.0", "CUDA Version: 12.8").RecommendedDevice == "cu128", "12.8");
        Check(WorkspaceView.InstalledPython.Text.Contains("未安装") && WorkspaceView.InstalledPython.Text.Contains("已内置"), "Python status");
        await Capture("first-install");
        WorkspaceView.AssetsTab.IsChecked = true;
        var assets = WorkspaceView.Assets;
        await assets.Loading;
        Check(assets.Grid.Items.OfType<RepositoryItem>().Any(r => r.Kind == "core" && r.Bundled && r.Size > 0)
              && assets.Add.IsEnabled, "Bundled core unavailable before the first workspace");
        assets.Kind.SelectedIndex = 1;
        Check(assets.Grid.Items.OfType<RepositoryItem>().Count(r => r.Bundled && !r.Removable) == 2 &&
              assets.Add.IsEnabled, "Missing bundled plugins in a new installation");
        await Capture("070-empty-plugins");
        assets.Kind.SelectedIndex = 2;
        Check(!assets.Add.IsEnabled && !File.Exists(Path.Combine(blank, "ComfyUI-HubData", "catalog.sqlite")),
              "An empty warehouse must not guess an interpreter or write the database");
        assets.Kind.SelectedIndex = 0;
        WorkspaceView.InstallTab.IsChecked = true;
        HomeNav.IsChecked = true;
        await LoadLibrary(Path.GetFullPath(directory));
        var gguf = WorkspaceView.CurrentCatalog.Workspaces.FirstOrDefault(w => w.Active.Sources.ContainsKey("ComfyUI-GGUF"));
        if (gguf != null && WorkspaceView.Item != gguf)
        {
            WorkspaceView.SelectWorkspace(gguf.Id);
            await Scan(gguf.Active.Path, false);
        }
        if (report == null) throw new InvalidDataException(Status.Text + WorkspaceView.State.Text);
        Check(report.Python == "3.13.17" && report.VersionOf("torch").Contains("+cpu"), "Wrong managed base");
        Check(report.Installed == WorkspaceView.ActiveRuntime!.Packages.Count + WorkspaceView.Item!.Active.Packages.Count &&
              report.Data.Packages.Single(x => x.Name == "gguf").Owners.Contains("ComfyUI-GGUF"),
              "Shared or private package missing");
        await Capture("managed-home");
        WorkNav.IsChecked = true;
        Check(WorkspaceView.ShowPackages.IsEnabled && WorkspaceView.LaunchButton.IsEnabled, "Workspace actions disabled");
        await Capture("managed-workspaces");
        WorkflowNav.IsChecked = true;
        await Capture("workflows");
        VersionNav.IsChecked = true;
        await Capture("versions");
        GoTo(SnapshotNav);
        await Backups.Checking;
        await Capture("snapshots");
        QueueNav.IsChecked = true;
        await Capture("downloads");
        SettingsNav.IsChecked = true;
        await Capture("settings");
        WorkspaceView.Settings.FolderTab.IsChecked = true;
        await Capture("model-paths");
        WorkspaceView.Settings.NetworkTab.IsChecked = true;
        await Capture("network");
        InstallNav.IsChecked = true;
        WorkspaceView.Automatic.IsChecked = false;
        WorkspaceView.SelectAutomatic(this, new RoutedEventArgs());
        WorkspaceView.PythonChoice.SelectedItem = "3.12.10";
        WorkspaceView.TorchChoice.SelectedItem = "2.8.0";
        Check(WorkspaceView.Device.Items.Count == 3 && WorkspaceView.Device.SelectedValue as string != "cu130", "Unsupported CUDA");
        WorkspaceView.Device.SelectedValue = "cpu";
        WorkspaceView.Settings.Proxy.SelectedIndex = 2;
        WorkspaceView.Settings.ProxyAddress.Text = "http://127.0.0.1:7890";
        Check(WorkspaceView.Device.SelectedValue as string == "cpu" && WorkspaceView.Space.Text.Contains("12 GiB"),
              "Manual override and disk estimate");
        await Capture("manual");
        WorkspaceView.Settings.Proxy.SelectedIndex = 0;
        WorkspaceView.Automatic.IsChecked = true;
        WorkspaceView.SelectAutomatic(this, new RoutedEventArgs());
        WorkspaceView.TemplateChoice.SelectedIndex = 1;
        await Capture("installer");
        WorkspaceView.AssetsTab.IsChecked = true;
        await WorkspaceView.Assets.Loading;
        await Capture("local-versions");
        WorkspaceView.Assets.Kind.SelectedIndex = 2;
        await Capture("local-packages");
        WorkspaceView.InstallTab.IsChecked = true;
        PluginNav.IsChecked = true;
        Search.Text = "ComfyUI-GGUF";
        Check(Table.SelectedItem is Plugin, "Cannot filter GGUF");
        Trace(Related, new RoutedEventArgs());
        Check(current == PackageNav && model.Items.OfType<Package>().Any(p => p.Name == "gguf"), "Missing package trace");
        await Capture("managed-packages");
        PlanNav.IsChecked = true;
        choices.Single(c => (string)c.Tag == "ComfyUI-GGUF").IsChecked = true;
        await CalculatePlan();
        Check(preview != null && preview.Data.Packages.Any(p => p.Required && p.Name == "gguf" && p.RecordBytes > 0), "Missing GGUF estimate " + PlanHint.Text);
        InstallNav.IsChecked = true;
        Width = MinWidth;
        Height = MinHeight;
        await Capture("install-small");
        WorkNav.IsChecked = true;
        await Capture("workspaces-small");
        SettingsNav.IsChecked = true;
        await Capture("settings-small");
        HomeNav.IsChecked = true;
        await Capture("home-small");
        Close();
    }
}
#endif

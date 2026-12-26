#if DEBUG
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

namespace Hub;

public partial class WorkspacePage
{
    internal async Task TransferRestartSmoke(bool resume, Func<string, Task> capture)
    {
        if (parent == null || queue == null || catalog.Workspaces.Length < 2)
            throw new InvalidOperationException("Missing trial library");
        var controlWorkspace = catalog.Workspaces[1];
        const string prefix = "GGUF 试用 ";
        if (!resume)
        {
            string name = prefix + DateTime.Now.ToString("HHmmss");
            var request = new WorkspaceRequest(parent, "create", name, Plan: new(["ComfyUI-GGUF"], [], true),
                Group: controlWorkspace.Active.Group);
            var count = catalog.Workspaces.Length;
            var run = Apply(request, "GGUF 工作区已就绪。");
            while (!run.IsCompleted && !Pause.IsEnabled) await Task.Delay(8);
            if (run.IsCompleted) throw new InvalidOperationException("No transfer before shutdown " + State.Text);
            PauseJob(this, new RoutedEventArgs());
            await capture("queue-pause");
            StopForExit();
            if (await run || catalog.Workspaces.Length != count ||
                !queue.Entries.Any(x => x.Request.Name == name && x.Status == "待恢复"))
                throw new InvalidOperationException("Failed to suspend transfer " + State.Text);
            return;
        }
        var job = queue.Entries.Single(x => x.Request.Name?.StartsWith(prefix) == true && x.Status == "待恢复");
        RenderQueue(job.Id);
        while (readingCache) await Task.Delay(25);
        await capture("download-center-reopen");
        if (!await Drain(job, false, "GGUF 工作区已就绪。") || Item is not { } item || item.Name != job.Request.Name ||
            item.Active.Packages.GetValueOrDefault("gguf") != "0.17.1" || !catalog.Receipts!.Contains(job.Id) ||
            catalog.Workspaces[1].Current != controlWorkspace.Current)
            throw new InvalidOperationException("Failed to resume " + State.Text);
        await capture("download-center");
    }

    internal async Task QueuedVersionSmoke(Func<string, Task> capture)
    {
        const string plugin = "ComfyUI-GGUF";
        const string hash = "9ecc3c48e7ec48ec6fee95de90197ae7aee6644e";
        var test = catalog.Workspaces.Last(x => x.Name.StartsWith("GGUF 试用 "));
        var control = catalog.Workspaces[1];
        SelectWorkspace(test.Id);
        var window = (MainWindow)Owner;
        window.VersionNav.IsChecked = true;
        var ui = VersionPage;
        ui.SelectComponent(plugin);
        await ui.LoadOptions();
        ui.Options.SelectedItem = ui.Options.Items.OfType<ReleaseOption>().Single(x => x.Commit == hash);
        if (!ui.ReviewButton.IsEnabled) throw new InvalidOperationException("Cannot select previous commit " + ui.Hint.Text);
        await ui.PreviewTarget();
        if (ui.Pending is not { } proposal || proposal.Source.Commit != hash)
            throw new InvalidOperationException("Preview failed " + ui.Notice.Text);
        await capture("plugin-update");
        if (!await ui.CommitReview(proposal, true) || queue == null || Item?.Current != test.Current)
            throw new InvalidOperationException("Job not queued " + State.Text);
        var row = queue.Entries.Single(x => x.Request.Review == proposal.Id && x.Status == "等待中");
        while (readingCache) await Task.Delay(25);
        await capture("version-queued");
        // Changing visible workspace must not redirect a pending version change.
        SelectWorkspace(control.Id);
        if (!await Drain(row, false) || Item?.Id != test.Id || Item.Active.Sources[plugin].Commit != hash ||
            catalog.Workspaces[1].Current != control.Current)
            throw new InvalidOperationException("Unexpected queue target " + State.Text);
        var saved = Item.Snapshots!.First(s => s.Revision == test.Current);
        window.VersionNav.IsChecked = true;
        window.GoTo(window.SnapshotNav);
        await window.Backups.Checking;
        await capture("plugin-snapshot");
        if (!await Apply(ForCurrent("restore", version: saved.Id), "恢复成功") ||
            Item?.Active.Sources[plugin] != test.Active.Sources[plugin] || Item.Current == test.Current ||
            catalog.Workspaces[1].Current != control.Current)
            throw new InvalidOperationException("WPF restore failed " + State.Text);
        await capture("plugin-restored");
    }

    internal async Task QueueSmoke(Func<string, Task> capture)
    {
        if (parent == null || queue == null || catalog.Workspaces.Length < 2)
            throw new InvalidOperationException("Missing fixture or queue");
        var before = catalog.Workspaces.Length;
        var anchor = catalog.Workspaces[1].Active;
        string name = "批量出图 " + DateTime.Now.ToString("HHmmss");
        var request = new WorkspaceRequest(parent, "create", name, Group: anchor.Group);
        if (!await Submit(request, "", true)) throw new InvalidOperationException(State.Text);
        var row = queue.Entries.Single(e => e.Request.Name == name);
        queue.Set(row, "处理中");
        OpenQueue();
        if (queue.Entries.Single(x => x.Id == row.Id).Status != "待恢复" || Running)
            throw new InvalidDataException("Interrupted job was lost or restarted silently");
        RenderQueue(row.Id);
        Message("");
        while (readingCache) await Task.Delay(30);
        await capture("download-center-reopen");
        if (!await Drain(SelectedTask!, false) || catalog.Workspaces.Length != before + 1 ||
            catalog.Workspaces[1].Current != anchor.Id || catalog.Receipts?.Contains(row.Id) != true)
            throw new InvalidDataException("Resume failed " + State.Text);
        // Simulate an interruption between SQLite commit and writing the queue.
        queue.Set(row, "处理中");
        OpenQueue();
        if (queue.Entries.Single(x => x.Id == row.Id).Status != "已完成")
            throw new InvalidDataException("Receipt not reconciled");
        var replay = await Ipc.Work(row.Request);
        if (replay.Workspaces.Length != before + 1) throw new InvalidDataException("Replayed committed task");
        queue.Save(queue.Entries);
        SelectWorkspace(catalog.Workspaces[0].Id);
        await capture("download-center");
    }
}

public partial class MainWindow
{
    private async Task CheckCreation(Func<string, Task> capture)
    {
        var page = WorkspaceView;
        Require(page.Library == Path.GetFullPath("build/checks/工作区验收"), "Missing scratch library");
        await page.Detection;
        var before = page.CurrentCatalog;
        var native = before.Groups.Single(g => g.Device == "cpu" && g.Python == "3.13.17" &&
                                               g.Torch == "2.9.1+cpu" && g.Plan.Plugins.Length == 0);
        string tag = Guid.NewGuid().ToString("N")[..6];
        static void Click(ButtonBase button)
        {
            Require(button.IsVisible && button.IsEnabled, $"Button {button.Content}, visible {button.IsVisible}, enabled {button.IsEnabled}");
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        }
        async Task<WorkspaceItem> Create(ButtonBase button, string title, string name)
        {
            await capture(button == page.NewGroup ? "copy-template-choice" : "copy-source");
            Require(button.IsEnabled && button.IsVisible,
                    $"Cannot {title}, visible {button.IsVisible}, enabled {button.IsEnabled}, page {PageTitle.Text}, tab {page.InstallTab.IsChecked}, running {page.Running}, busy {page.Checking}, {page.State.Text}");
            if (button == page.NewGroup)
            {
                page.InstallName.Text = name;
                Click(button);
            }
            else
            {
                // Exercise the actual name prompt and its default button on the nested WPF dispatcher.
                var fill = Dispatcher.InvokeAsync(() =>
                {
                    var dialog = OwnedWindows.OfType<Window>().Single(w => w.Title == title);
                    try
                    {
                        dialog.Opacity = 0;
                        var root = (StackPanel)dialog.Content;
                        root.Children.OfType<TextBox>().Single().Text = name;
                        var confirm = root.Children.OfType<StackPanel>().Single().Children.OfType<Button>().Single(b => b.IsDefault);
                        Click(confirm);
                    }
                    finally { if (dialog.IsVisible) dialog.Close(); }
                }, DispatcherPriority.ContextIdle);
                Click(button);
                await fill;
            }
            var deadline = DateTime.UtcNow.AddMinutes(3);
            while (page.Running && DateTime.UtcNow < deadline) await Task.Delay(150);
            Require(!page.Running && page.Item?.Name == name && page.ToWork.IsVisible,
                    "Workspace not selected " + page.State.Text + " " + page.JobDetails.Text);
            var item = page.Item!;
            Require(item.Active.Group == native.Id && item.Active.Sources.Count == 1 &&
                    item.Active.Packages.Count == 0 && page.CurrentCatalog.Groups.Length == before.Groups.Length,
                    "Did not reuse a clean runtime");
            Click(page.ToWork);
            await Dispatcher.InvokeAsync(() => {}, DispatcherPriority.ApplicationIdle);
            Require(page.Item == item && page.NewWorkspace.IsVisible, "View workspace action");
            return item;
        }
        GoTo(WorkNav);
        page.ChooseTemplate(new Button { Tag = "common" }, new RoutedEventArgs());
        Require(InstallNav.IsChecked == true && page.TemplateChoice.SelectedIndex == 1, "Common template route");
        GoTo(WorkNav);
        page.ChooseTemplate(new Button { Tag = "clean" }, new RoutedEventArgs());
        Require(InstallNav.IsChecked == true && page.TemplateChoice.SelectedIndex == 0, "Clean template route");
        page.PythonChoice.SelectedItem = native.Python;
        page.TorchChoice.SelectedItem = "2.9.1";
        page.Device.SelectedValue = "cpu";
        Require(page.Estimate.Text.Contains("复用") && page.Estimate.Text.Contains("均在本机"), page.Estimate.Text);
        var first = await Create(page.NewGroup, "复制纯净工作区", "测试创作 " + tag);
        var second = await Create(page.NewWorkspace, "复制工作区", "独立副本 " + tag);
        Require(first.Id != second.Id && first.Current != second.Current &&
                page.CurrentCatalog.Workspaces.Length == before.Workspaces.Length + 2, "Missing new identity");
        foreach (var folder in new[] { "input", "output", "logs", "workflows" })
            Require(new WorkspaceFiles(page.Library, first).Folder(folder) !=
                    new WorkspaceFiles(page.Library, second).Folder(folder), "Shared " + folder);
        var jobs = new QueueStore(page.Library);
        jobs.Read(page.CurrentCatalog);
        var created = jobs.Entries.Single(x => x.Request.Name == first.Name);
        var copied = jobs.Entries.Single(x => x.Request.Name == second.Name);
        Require(created.Status == "已完成" && created.Request.Template == "clean" &&
                copied.Status == "已完成" && copied.Request.Action == "clone" &&
                copied.Request.Workspace == first.Id && copied.Request.Expected == first.Current, "Wrong queue target");
        await capture("workspace-copy");
        GoTo(HomeNav);
        Require(ReferenceEquals(Home.Work.SelectedItem, second) && Home.Title.Text == second.Name, "Home selection out of sync");
        Home.Work.SelectedItem = page.CurrentCatalog.Workspaces.Single(w => w.Id == first.Id);
        Require(page.Item?.Id == first.Id, "Home selection did not return to source");
        GoTo(WorkNav);
        Require(page.Item?.Id == first.Id, "Workspace selection after navigation");
    }

    internal async Task TestFeatures(string mode)
    {
        Opacity = 0;
        ShowInTaskbar = false;
        Show();
        async Task Capture(string file)
        {
            await Task.Delay(260);
            await Dispatcher.InvokeAsync(() => {}, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            SaveFrame((FrameworkElement)Content, file);
        }
        if (mode is "home-resume" or "home-review" or "install-test" or "install-review")
        {
            await ResumeTrial(mode, Capture);
            Close();
            return;
        }
        if (mode is "workflow-compat" or "workflow-compat-install" or "workflow-compat-encoder" or
            "workflow-compat-run" or "workflow-compat-inspect")
        {
            await WorkflowCompatibilitySmoke(mode, Capture);
            Close();
            return;
        }
        if (mode == "workflow-batch")
        {
            await WorkflowBatchSmoke(Capture);
            Close();
            return;
        }
        if (mode == "workflow-survey")
        {
            SurveyWorkflows();
            Close();
            return;
        }
        if (mode == "workflow-deps")
        {
            await WorkflowDependencies(Capture);
            Close();
            return;
        }
        if (mode is "trial" or "trial-view")
        {
            await TrialSmoke(Capture, mode == "trial");
            Close();
            return;
        }
        if (mode == "service-probes")
        {
            await ServiceProbeChecks();
            Close();
            return;
        }
        if (mode is "project-import" or "portable-import")
        {
            await ProjectImportSmoke(Capture, mode == "portable-import");
            Close();
            return;
        }
        if (mode is "local-experience" or "local-browser")
        {
            await LocalExperienceSmoke(Capture, mode == "local-browser");
            Close();
            return;
        }
        if (mode == "dependency-check")
        {
            await CheckTrialFixtures();
            Close();
            return;
        }
        if (mode == "global-tasks")
        {
            await GlobalTasksSmoke(Capture);
            Close();
            return;
        }
        if (mode == "snapshot-copy")
        {
            await SnapshotCopySmoke(Capture);
            Close();
            return;
        }
        if (mode == "workflow-index")
        {
            await WorkflowIndexSmoke(Capture);
            Close();
            return;
        }
        if (mode is "workflow-check" or "workflows" or "workflows-installed")
        {
            WorkflowChecks();
            WorkflowEffectiveChecks.Run();
            WorkflowIndexChecks();
            if (mode == "workflows") await WorkflowSmoke(Capture);
            if (mode == "workflows-installed") await InstalledWorkflowSmoke(Capture);
            Close();
            return;
        }
        if (mode is "gpu-view" or "cpu-view")
        {
            bool gpu = mode == "gpu-view";
            var folder = Path.GetFullPath(gpu ? "本机试用/GPU" : "测试样本/CPU-多工作区");
            var db = Path.Combine(folder, "ComfyUI-HubData", "catalog.sqlite");
            var original = File.ReadAllBytes(db);
            await LoadLibrary(folder);
            await WorkspaceView.Detection;
            if (report == null) throw new InvalidDataException(Status.Text + WorkspaceView.State.Text);
            await Capture(mode + "-home");
            GoTo(WorkNav);
            if (!gpu)
            {
                var inherited = WorkspaceView.CurrentCatalog.Workspaces.First(w =>
                    w.Active.Plan.Plugins.Length == 0 && w.Active.Sources.ContainsKey("ComfyUI-GGUF"));
                WorkspaceView.SelectWorkspace(inherited.Id);
                if (!WorkspaceView.LocalInfo.Text.Contains("ComfyUI-GGUF"))
                    throw new InvalidOperationException("Inherited plugin is missing in the workspace overview");
            }
            await Capture(mode + "-workspaces");
            GoTo(InstallNav);
            if (!WorkspaceView.InstalledPython.Text.Contains("已安装") || !WorkspaceView.RuntimeSummary.Text.Contains("选用"))
                throw new InvalidOperationException("Installed interpreter state");
            await Capture(mode + "-maintenance");
            if (!File.ReadAllBytes(db).SequenceEqual(original)) throw new InvalidDataException("Browsing changed a sample");
            Close();
            return;
        }
        var target = Path.GetFullPath("build/checks/工作区验收");
        await LoadLibrary(target);
        if (report == null) throw new InvalidDataException(Status.Text + WorkspaceView.State.Text);
        if (mode is "resources" or "resources-apply")
            await RepositorySmoke(Capture, mode == "resources-apply");
        else if (mode == "studio")
            await StudioSmoke(Capture);
        else if (mode == "copy")
            await CheckCreation(Capture);
        else if (mode is "remember" or "recall")
        {
            int select = mode == "remember" ? 1 : 0;
            if (mode == "recall" && WorkspaceView.Item != WorkspaceView.CurrentCatalog.Workspaces[1])
                throw new InvalidOperationException("Did not remember workspace");
            WorkspaceView.SelectWorkspace(WorkspaceView.CurrentCatalog.Workspaces[select].Id);
            WorkspaceView.RememberWorkspace();
        }
        else if (mode == "files")
        {
            await Capture("home-versions");
            Width = 950;
            Height = 640;
            await Capture("home-versions-small");
            await WorkspaceView.StorageSmoke();
        }
        else if (mode is "suspend" or "continue")
        {
            QueueNav.IsChecked = true;
            await WorkspaceView.TransferRestartSmoke(mode == "continue", Capture);
            if (mode == "suspend") return;
        }
        else if (mode == "change")
        {
            await WorkspaceView.QueuedVersionSmoke(Capture);
        }
        else if (mode == "queue")
        {
            QueueNav.IsChecked = true;
            await WorkspaceView.QueueSmoke(Capture);
        }
        else if (mode is "show" or "preview" or "catalog")
        {
            VersionNav.IsChecked = true;
            var ui = WorkspaceView.VersionPage;
            await Capture("versions-start");
            if (!ui.IsVisible || CurrentWorkspace.Items.Count < 2 || ui.Components.Items.Count < 2)
                throw new InvalidOperationException($"Missing components {ui.Visibility}/{ui.IsVisible}, {CurrentWorkspace.Items.Count} / {ui.Components.Items.Count} for {WorkspaceView.Item?.Name}");
            CurrentWorkspace.SelectedIndex = 1;
            if (!ReferenceEquals(WorkspaceView.Item, CurrentWorkspace.SelectedItem)) throw new InvalidOperationException("Workspace selection failed");
            CurrentWorkspace.SelectedIndex = 0;
            if (mode != "show") await ui.LoadOptions();
            await Capture("versions");
            ui.SelectComponent("ComfyUI-Custom-Scripts");
            await Capture("version-plugin");
            GoTo(SnapshotNav);
            await Backups.Checking;
            await Capture("snapshots");
            GoTo(VersionNav);
            ui.OpenImport();
            if (mode == "catalog")
            {
                ui.SearchTerm.Text = "ComfyUI-GGUF";
                await ui.SearchNodes();
                if (ui.Results.Items.Count == 0 || !ui.Address.Text.Contains("github.com/"))
                    throw new InvalidOperationException("Registry search " + ui.Notice.Text);
                await ui.LoadOptions();
                if (ui.Options.Items.Count == 0) throw new InvalidOperationException("Version listing " + ui.Notice.Text);
                await Capture("registry");
            }
            else if (mode == "preview")
            {
                ui.UseLocal(Path.GetFullPath(".tools/bootstrap/scripts.zip"));
                ui.PluginName.Text = "自定义脚本测试";
                await ui.PreviewTarget();
                if (!ui.Approval.IsVisible) throw new InvalidOperationException("Preview " + ui.Notice.Text);
                await Capture("change-review");
            }
            else await Capture("add-plugin");
            ui.InstalledTab.IsChecked = true;
            Width = 970;
            Height = 640;
            await Capture("versions-small");
            QueueNav.IsChecked = true;
            await Task.Delay(1400);
            await Capture("download-center-small");
        }
        else throw new InvalidOperationException("Unknown smoke mode");
        Close();
    }
}
#endif

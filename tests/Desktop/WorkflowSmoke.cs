using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace Hub;

public partial class WorkflowPanel
{
    internal void TestImport(params string[] paths) => ImportFiles(paths);
    internal string TestFileName => ((Row)Grid.SelectedItem).Name;
}

public partial class MainWindow
{
    private async Task WorkflowSmoke(Func<string, Task> capture)
    {
        var folder = Path.GetFullPath("build/checks/工作流验收");
        var incoming = Directory.GetFiles(Path.Combine(folder, "待导入"), "*.json").OrderBy(x => x.Length).ToArray();
        Require(incoming.Length > 0, "Put the MiniMax H3 sample under 待导入 in the isolated fixture");
        await LoadLibrary(folder);
        await WorkspaceView.Detection;
        var page = WorkspaceView;
        var item = page.CurrentCatalog.Workspaces.Single(w => w.Name == "图片创作");
        var other = page.CurrentCatalog.Workspaces.Single(w => w.Name == "稳定环境");
        page.SelectWorkspace(item.Id);
        var files = new WorkspaceFiles(folder, item);
        var controls = new WorkspaceFiles(folder, other);
        var db = Path.Combine(folder, "ComfyUI-HubData", "catalog.sqlite");
        var before = File.ReadAllBytes(db);
        var source = incoming.Select(File.ReadAllBytes).ToArray();
        var controlFolder = controls.Folder("workflows");
        var existing = Directory.GetFiles(controlFolder, "*.json");
        Require(existing.Length == 0 || existing.Length == 1 && Path.GetFileName(existing[0]) == Path.GetFileName(incoming[0]) &&
            File.ReadAllBytes(existing[0]).SequenceEqual(source[0]), "Unexpected file in the test control");

        async Task<WorkflowReport> Done()
        {
            await Flows.Checking;
            Require(Flows.Report != null, Flows.EmptyTitle.Text + " " + Flows.EmptyHelp.Text);
            return Flows.Report!;
        }
        static void Check(WorkflowReport r, bool live)
        {
            var names = r.Findings.Select(f => f.Title).ToHashSet();
            Require(names.SetEquals(["ComfyUI-PerfectVideoResolution","ComfyUI-Pixaroma","ComfyUI-QwenVL-Mod",
                "rgthree-comfy","beta57"]), "Unexpected findings " + string.Join(", ", names));
            Require(r.Total == 34 && r.Subgraphs == 2 && r.Skipped == 5 && r.Inactive.Length == 3 &&
                r.Findings.Count(f => f.Area == WorkflowArea.Output) == 3 && r.Findings.Length == 5 &&
                r.Findings.Single(f => f.Area == WorkflowArea.Canvas).Evidence.Contains("#219") &&
                r.Findings.Single(f => f.Area == WorkflowArea.Canvas).Evidence.Contains("#153"), "Unexpected paths or counts");
            var scheduler = r.Findings.Single(x => x.Area == WorkflowArea.Option);
            Require(scheduler.Search == "RES4LYF" && scheduler.Evidence.Contains("#105 › #9") &&
                scheduler.Reason.Contains("当前服务没有") == live, "Wrong effective scheduler " + scheduler);
            if (live) Require(r.Available > 600 && r.MatchedTypes == 16 && r.CheckedOptions == 5, $"Live counts {r}");
            else Require(r.Available == 0 && r.CheckedOptions == 0, "Cross-workspace registry leak");
        }
        void ClickCandidate(string name)
        {
            Flows.UpdateLayout();
            var button = Descendants(Flows.Findings).OfType<ButtonBase>().Single(b =>
                b is Button && b.DataContext is WorkflowChoice row && row.Item.Title == name);
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
            Require(Trial.IsVisible, "Source details did not open");
            Trial.NavigateSource();
        }

        if (report?.Root != item.Active.Path) await Scan(item.Active.Path, false);
        Require(report != null && !Home.Summary.Text.Contains("未发现版本冲突"), "Misleading home status");
        await capture("workflow-home");
        GoTo(IssueNav);
        Require(CheckFlow.IsVisible && Explanation.Text.Contains("工作流"), "No link from environment checks");
        await capture("workflow-environment");
        CheckFlow.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, CheckFlow));
        Require(current == WorkflowNav && Flows.ImportButton.IsEnabled, "Cannot open editable workflows");
        Flows.TestImport(incoming);
        var cold = await Done();
        Check(cold, false);
        Require(Flows.Grid.Items.Count == incoming.Length && Directory.GetFiles(controlFolder, "*.json").SequenceEqual(existing),
            "Wrong import count or control workspace changed");
        Flows.TestImport(incoming[0]);
        Check(await Done(), false);
        Require(Flows.Message.Text.Contains("同名"), "Duplicate import not blocked");
        for (int i = 0; i < incoming.Length; i++)
        {
            Flows.Grid.SelectedIndex = i;
            Check(await Done(), false);
        }
        Flows.Grid.SelectedIndex = 0;
        Flows.Read(page);
        Check(await Done(), false);
        await capture("workflow-inspect");
        ClickCandidate("ComfyUI-QwenVL-Mod");
        var versions = page.VersionPage;
        Require(current == VersionNav && versions.ImportTab.IsChecked == true && versions.SearchTerm.Text == "ComfyUI-QwenVL-Mod" &&
            versions.Address.Text.Length == 0 && versions.Pending == null, "Search candidate failed");
        await capture("workflow-search");
        versions.Address.Text = "https://github.com/old/irrelevant";
        OpenWorkflows();
        Check(await Done(), false);
        ClickCandidate("beta57");
        Require(versions.SearchTerm.Text == "RES4LYF" && versions.Address.Text == "" &&
            !versions.ReviewButton.IsEnabled && versions.Pending == null, "Old import settings leaked");
        OpenWorkflows();
        page.SelectWorkspace(other.Id);
        Require(Flows.Grid.Items.Count == existing.Length && Flows.Report == null, "Stale results after rapid switch");
        await Flows.Checking;
        if (existing.Length > 0) Check(await Done(), false);
        page.SelectWorkspace(item.Id);
        Check(await Done(), false);
        ShowLog();
        var run = Run.Start(page, item, page.ActiveRuntime!, new LaunchProfile("离线检查", Offline: true),
            new Preferences("cn", "", item.Id, Browser: false));
        try
        {
            var deadline = DateTime.UtcNow.AddMinutes(3);
            while (!run.IsCompleted && !Run.Ready && DateTime.UtcNow < deadline) await Task.Delay(250);
            Require(Run.Ready && Run.WorkspaceId == item.Id, "Service failed " + Run.Output.Text[^Math.Min(900, Run.Output.Text.Length)..]);
            OpenWorkflows();
            var live = await Done();
            await capture("workflow-live");
            Check(live, true);
            Require(!Flows.ImportButton.IsEnabled && !Flows.RemoveButton.IsEnabled, "Editing unlocked during run");
            Flows.Bypassed.IsExpanded = true;
            Flows.Details.IsExpanded = true;
            Flows.Results.ScrollToBottom();
            await Task.Delay(250);
            Flows.Results.ScrollToBottom();
            await capture("workflow-details");
            Width = 940; Height = 620;
            Flows.Results.ScrollToHome();
            await capture("workflow-small");
            Width = 1250; Height = 805;
            for (int i = 0; i < incoming.Length; i++)
            {
                Flows.Grid.SelectedIndex = i;
                Check(await Done(), true);
            }
            page.SelectWorkspace(other.Id);
            Require(Flows.Report == null && Flows.ImportButton.IsEnabled, "Control workspace is locked");
            if (existing.Length == 0) Flows.TestImport(incoming[0]);
            Check(await Done(), false);
            page.SelectWorkspace(item.Id);
            Check(await Done(), true);
            await Run.StopService();
            await run;
            Check(await Done(), false);
            Require(!Run.Active && Flows.ImportButton.IsEnabled, "Stale service results or write lock");
        }
        finally
        {
            if (Run.Active) await Run.StopService();
            await run;
        }
        Require(before.SequenceEqual(File.ReadAllBytes(db)), "Workflow inspection changed the catalog");
        for (int i = 0; i < incoming.Length; i++)
        {
            string copy = Path.Combine(files.Folder("workflows"), Path.GetFileName(incoming[i]));
            Require(source[i].SequenceEqual(File.ReadAllBytes(copy)) && source[i].SequenceEqual(File.ReadAllBytes(incoming[i])),
                "Original or imported file changed");
        }
    }

    // This opt-in case runs only with the reviewed local plugin set, after the isolated GPU probe.
    // Compare the desktop's actual defaults with the independently installed, hash-bound trial.
    // No workflow contents or filenames leave the isolated library.
    private async Task CheckTrialFixtures()
    {
        foreach (var (folder, gpu) in new[] { ("dependency-check", false), ("dependency-gpu", true) })
        {
            var library = Path.GetFullPath(Path.Combine("build/checks", folder));
            var catalog = await Ipc.Work(new(library, "list"));
            var trials = catalog.Workspaces.Where(w => w.Active.Trial != null).ToArray();
            Require(trials.Length == 2, "Prepare both test copies first");
            foreach (var item in trials)
            {
                var trial = item.Active.Trial!;
                var original = catalog.Workspaces.Single(w => w.Active.Trial == null &&
                    File.Exists(Path.Combine(w.Active.Path, "ComfyUI/user/default/workflows", trial.File)));
                var bytes = WorkflowFile.Read(Path.Combine(original.Active.Path, "ComfyUI/user/default/workflows", trial.File));
                Require(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)) == trial.Digest,
                    "Trial did not use the selected workflow");
                var graph = WorkflowGraph.Parse(bytes);
                var report = WorkflowCheck.Analyze(graph, original, null);
                var batch = WorkflowChoice.Merge(report.Findings.Select(f => new WorkflowChoice(f)));
                bool image = batch.Length == 1;
                var core = report.Findings.Where(f => f.Area == WorkflowArea.Core).ToArray();
                Require((image ? core is [{ Support: CoreSupport.Missing, Title: "CLIPLoader.type = moss_image", Search: null }] :
                        core.Length == 0) && batch.Length + core.Length == report.Findings.Length &&
                    batch.Single(b => b.Canvas).Nodes.Length == 0 &&
                    batch.Select(b => b.Component).Append("ComfyUI").ToHashSet().SetEquals(item.Active.Sources.Keys),
                    "Desktop offered different providers: " + string.Join(", ", report.Findings.Select(x => x.Title)));
                var target = WorkflowPanel.TargetFor(graph, trial.File, trial.Digest);
                Require(target.Nodes.Length == trial.Matched && target.Options.Length == trial.Options + trial.Missing.Length &&
                    !target.Nodes.Any(WorkflowProviders.CanvasExtension) &&
                    target.Options.Contains(new TrialOption("CLIPLoader", "type", image ? "moss_image" : "minimax")) &&
                    target.Options.Contains(new TrialOption("ModelAttentionBackend", "attention", "comfy kitchen attention")) &&
                    (batch.Length == 1 || target.Options.Contains(new TrialOption("BasicScheduler", "scheduler", "beta57"))),
                    "Different target or subgraph options in desktop");
                var installed = WorkflowCheck.Analyze(graph, item, null);
                var missing = new List<string>();
                if (image) missing.Add("CLIPLoader.type = moss_image");
                if (!gpu) missing.Add("ModelAttentionBackend.attention = comfy kitchen attention");
                Require(installed.CanvasControls == (image ? 4 : 2) &&
                    trial.Matched == (image ? 13 : 23) && trial.Extensions == 1 && trial.Pending == core.Length &&
                    trial.Options == (image ? 4 : 5) - missing.Count &&
                    trial.Missing.Order().SequenceEqual(missing.Order()),
                    $"Unexpected desktop and trial match ({folder}, {batch.Length})");
            }
        }
    }

    private async Task InstalledWorkflowSmoke(Func<string, Task> capture)
    {
        var folder = Path.GetFullPath("build/checks/工作流验收");
        await LoadLibrary(folder);
        var page = WorkspaceView;
        await page.Detection;
        var item = page.CurrentCatalog.Workspaces.Single(w => w.Name == "节点补齐验收");
        Require(item.Active.Sources.Keys.ToHashSet().SetEquals(["ComfyUI", "ComfyUI-Custom-Scripts",
            "ComfyUI-PerfectVideoResolution", "ComfyUI-Pixaroma", "ComfyUI-QwenVL-Mod", "rgthree-comfy", "RES4LYF"]),
            "Unexpected plugins in the fixture");
        page.SelectWorkspace(item.Id);
        if (report?.Root != item.Active.Path) await Scan(item.Active.Path, false);
        Require(report?.Root == item.Active.Path, "Missing package inventory " + Status.Text);
        var db = Path.Combine(folder, "ComfyUI-HubData", "catalog.sqlite");
        var before = File.ReadAllBytes(db);
        OpenWorkflows();
        await Flows.Checking;
        Require(Flows.Report is { Available: 0, CanvasControls: 2 } &&
            Flows.Report.Findings is [{ Title: "beta57", Component: "RES4LYF" }], "Bad installed source detection");
        ShowLog();
        var run = Run.Start(page, item, page.ActiveRuntime!, new LaunchProfile("离线检查", Offline: true),
            new Preferences("cn", "", item.Id, Browser: false));
        try
        {
            var deadline = DateTime.UtcNow.AddMinutes(4);
            while (!run.IsCompleted && !Run.Ready && DateTime.UtcNow < deadline) await Task.Delay(250);
            Require(Run.Ready, "Plugin test did not start " + Run.Output.Text[^Math.Min(800, Run.Output.Text.Length)..]);
            OpenWorkflows();
            var expected = Directory.GetFiles(Path.Combine(folder, "待导入"), "*.json")
                .Select(x => Path.GetFileName(x)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Require(expected.Count > 0 && Flows.Grid.Items.Count == expected.Count, "Missing imported workflows");
            for (int i = 0; i < Flows.Grid.Items.Count; i++)
            {
                Flows.Grid.SelectedIndex = i;
                await Flows.Checking;
                var report = Flows.Report ?? throw new InvalidDataException(Flows.EmptyHelp.Text);
                Require(expected.Remove(Flows.TestFileName), "Wrong workflow selected");
                Flows.Details.IsExpanded = true;
                await capture(Flows.TestFileName.Contains("中文版") ? "workflow-installed-cn" : "workflow-installed");
                Require(report is { Total: 34, MatchedTypes: 23, CheckedOptions: 5, CanvasControls: 2,
                    Skipped: 5, Findings.Length: 0 } && report.Details.Any(d => d.Contains("scheduler = beta57")),
                    "Unexpected result " + report.Summary + " " + string.Join("; ", report.Findings.Select(x => x.Reason)));
            }
            GoTo(PackageNav);
            Search.Text = "opencv-python";
            Table.SelectedItem = Table.Items.OfType<Package>().Single(p => p.Name == "opencv-python");
            Require(Table.SelectedItem is Package p && p.Owners.Contains("RES4LYF") && p.Owners.Contains("ComfyUI-QwenVL-Mod"),
                "Shared package owners missing");
            await capture("workflow-dependencies");
        }
        finally
        {
            if (Run.Active) await Run.StopService();
            await run;
        }
        Require(before.SequenceEqual(File.ReadAllBytes(db)), "Catalog changed on plugin launch");
        Require(await page.Apply(page.ForCurrent("verify"), "核验完成"), "Second verification failed " + page.State.Text);
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }
}

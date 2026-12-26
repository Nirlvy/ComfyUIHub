using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls.Primitives;

namespace Hub;

public partial class MainWindow
{
    // The two external samples and the reviewed local plugin directories are never distributed.
    private async Task WorkflowDependencies(Func<string, Task> capture)
    {
        var folder = Path.GetFullPath("build/checks/workflow-deps");
        var inputs = Directory.GetFiles(Path.Combine(folder, "待导入"), "*.json").Order().ToArray();
        string plugins = Environment.GetEnvironmentVariable("HUB_TEST_PLUGINS") ?? throw new InvalidDataException("No test plugin source");
        Require(inputs.Length == 2, "Expected two local samples");
        static string Hash(string file) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
        var hashes = inputs.Select(Hash).ToArray();
        string log = Path.Combine(folder, "result.txt");
        File.WriteAllText(log, "");
        void Record(string msg) => File.AppendAllText(log, msg + "\n");
        await LoadLibrary(folder);
        var page = WorkspaceView;
        await page.Detection;
        var blank = page.CurrentCatalog.Workspaces.Single(x => x.Name == "日常创作");
        string unchanged = JsonSerializer.Serialize(blank);
        page.SelectWorkspace(blank.Id);
        string tag = Guid.NewGuid().ToString("N")[..6];
        Require(await page.Apply(page.ForCurrent("clone") with { Name = "依赖测试 " + tag }, "测试副本"), page.LastMessage);
        var current = page.Item!;
        var dir = new WorkspaceFiles(folder, current).Folder("workflows");
        foreach (var input in inputs) WorkflowPanel.CopyJson(input, dir);
        OpenWorkflows();
        await Flows.Checking;
        Require(Flows.Grid.Items.Count == 2, "Missing workflow");
        async Task Select(int i)
        {
            Flows.Grid.SelectedIndex = i;
            await Flows.Checking;
            Record($"file {i} · {Flows.Report?.Total} · {string.Join(",", Flows.Choices.Where(c => c.Picked).Select(c => c.Name))}");
        }
        await Select(0);
        int mini = Flows.TestFileName == Path.GetFileName(inputs[0]) ? 0 : 1;
        await Select(1 - mini);
        Require(Flows.Choices.Any(c => c.Name == "rgthree-comfy"), "Missing canvas plugin");
        await Select(mini);
        string[] expected = ["ComfyUI-Pixaroma", "ComfyUI-PerfectVideoResolution", "ComfyUI-QwenVL-Mod", "rgthree-comfy", "RES4LYF"];
        var picks = Flows.Choices.Where(c => c.Picked).ToArray();
        Require(expected.ToHashSet().SetEquals(picks.Select(c => c.Name)), "Unexpected choices");
        foreach (var row in picks) Flows.SetSource(row, null, null, Path.Combine(plugins, row.Name));
        async Task Prepare()
        {
            await Flows.PreviewSelection();
            var plan = Flows.PreviewResult;
            Require(plan is { Issues.Length: 0 } && plan.Plugins.Length == 5 && plan.DownloadBytes < 350L * 1024 * 1024,
                "Review failed " + Trial.Error.Text + Flows.Message.Text);
            Require(Trial.Destination.SelectedIndex == 0 && Trial.ManageLocal.IsChecked == false, "Unsafe default");
            Trial.ManageLocal.IsChecked = true;
            Record($"review · {plan!.DownloadBytes} · {string.Join(",", plan.Packages.Where(p => p.Added).Select(p => p.Name))}");
        }
        await Prepare();
        Trial.Destination.SelectedIndex = 1;
        string otherName = Trial.NewName.Text = "独立对照 " + tag;
        await Trial.Install();
        var other = page.CurrentCatalog.Workspaces.SingleOrDefault(x => x.Name == otherName);
        Require(other != null && other.Active.Trial == null && other.Active.Packages.Count == 12 && page.Item?.Current == current.Current,
            "Copy failed " + Trial.Error.Text + page.LastMessage);
        string saved = JsonSerializer.Serialize(other);
        Trial.TryClose();
        Record("offline copy OK");
        await Flows.Checking;
        await Select(mini);
        foreach (var row in Flows.Choices.Where(c => c.Picked)) Flows.SetSource(row, null, null, Path.Combine(plugins, row.Name));
        await Prepare();
        Width = 940; Height = 620;
        await capture("dependencies-preview");
        await Trial.Install();
        var installed = page.Item!;
        Record("installed " + Trial.Heading.Text + " " + Trial.Error.Text);
        Require(installed.Id == current.Id && installed.Active.Trial == null && installed.Active.Packages.Count == 12 &&
            installed.Active.WorkflowOrigins?.Count == 5 && installed.Snapshots?.Length == 1 &&
            Trial.Heading.Text.Contains("待启动验证") && !Run.Active, "Unexpected install " + page.LastMessage);
        await capture("dependencies-result");
        Trial.TryClose();

        // Convert an indirect dependency into an explicit manual root, even if its wheel is already present.
        var manual = (await Ipc.Work(page.ForCurrent("package-review") with { Name = "pyparsing" })).Result!.Package!;
        Require(await page.Apply(page.ForCurrent("package-apply") with { Review = manual.Id, Name = "pyparsing" }, "已保留"), page.LastMessage);
        var before = page.Item!;
        Require(before.Active.Requested?.ContainsKey("pyparsing") == true && before.Protected!.Contains("package:pyparsing"), "Manual request lost");
        static string Module(WorkspaceItem w) => Path.Combine(w.Active.Path, "venv/Lib/site-packages/pyparsing/__init__.py");
        var manualBytes = Hash(Module(before));
        Record("manual " + before.Active.Packages["pyparsing"]);
        Flows.Read(page);
        await Flows.Checking;
        int iMini = Enumerable.Range(0, 2).First(i => { Flows.Grid.SelectedIndex = i; return Flows.TestFileName == Path.GetFileName(inputs[0]); });
        await Select(iMini);
        await Flows.ReviewRemoval();
        var cleanup = Removal.Plan;
        Record("preview " + Removal.Note.Text + "\n" + Removal.Details.Text + "\n" + Removal.Kept.Text);
        await capture("dependencies-cleanup-small");
        Width = 1250; Height = 820;
        await capture("dependencies-cleanup");
        Require(cleanup != null && cleanup.Plugins.ToHashSet().SetEquals(expected.Except(["rgthree-comfy"])) &&
            cleanup.Packages.ToHashSet().SetEquals(before.Active.Packages.Keys.Except(["pyparsing"])) && Removal.Confirm.IsEnabled,
            "Incorrect cleanup " + Removal.Note.Text + Removal.Kept.Text);
        await Removal.Commit();
        var after = page.Item!;
        Record("applied " + page.LastMessage);
        var index = WorkflowIndex.Read(after, CancellationToken.None);
        Require(after.Id == current.Id && after.Current != before.Current && index.Files.Length == 1 &&
            index.Files[0].Digest == hashes[1].ToLowerInvariant() && after.Active.Plan.Plugins.SequenceEqual(["rgthree-comfy"]) &&
            after.Active.WorkflowOrigins!.Keys.SequenceEqual(["rgthree-comfy"]) && after.Active.Packages.Keys.SequenceEqual(["pyparsing"]) &&
            after.Active.Requested!.ContainsKey("pyparsing") && after.Protected!.Contains("package:pyparsing") &&
            after.Snapshots!.Length == 3 && Hash(Module(after)) == manualBytes, "Unexpected result " + page.LastMessage);
        await Flows.Checking;
        Require(Flows.Report?.CanvasControls == 4 && !Flows.Choices.Any(c => c.Picked), "Remaining workflow missing provider");
        await capture("dependencies-after");
        var catalog = await Ipc.Work(new(folder, "list"));
        Require(JsonSerializer.Serialize(catalog.Workspaces.Single(w => w.Id == other!.Id)) == saved &&
            JsonSerializer.Serialize(catalog.Workspaces.Single(w => w.Id == blank.Id)) == unchanged &&
            inputs.Select(Hash).SequenceEqual(hashes) && !Run.Active, "Other workspaces or input files changed");
        Record("PASS current + copy, 5/12 -> 1/1, canvas x4, manual bytes, other workspaces, snapshots, no launch");
        // Exercise the default move and explicit uninstall on a third, disposable copy.
        page.SelectWorkspace(other!.Id);
        Require(await page.Apply(page.ForCurrent("clone") with { Name = "仅移出 " + tag }, "测试副本"), page.LastMessage);
        var third = page.Item!;
        Require(third.Id != other.Id && third.Id != after.Id, "Unexpected workspace");
        Flows.Read(page);
        await Flows.Checking;
        await Select(0);
        if (Flows.TestFileName != Path.GetFileName(inputs[0])) await Select(1);
        await Flows.ReviewRemoval();
        Require(Removal.Move.IsEnabled && Removal.Plan?.Packages.Length == 12, "Expected all private packages in this copy");
        Removal.Move.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        await Flows.Checking;
        Require(Flows.Grid.Items.Count == 1 && Flows.Report?.CanvasControls == 4 && page.Item?.Current == third.Current &&
                page.Item.Active.Packages.Count == 12, "Move-only unexpectedly changed the environment");
        if (report?.Root != third.Active.Path) await Scan(third.Active.Path, false);
        GoTo(PluginNav);
        const string plugin = "ComfyUI-QwenVL-Mod";
        Table.SelectedItem = Table.Items.OfType<Plugin>().Single(x => x.Name == plugin);
        Require(RemovePlugin.IsVisible && RemovePlugin.IsEnabled, "Missing plugin uninstall button");
        Width = 940; Height = 620;
        await capture("dependencies-plugin");
        await Removal.Preview(null, plugin);
        var uninstall = Removal.Plan;
        Require(uninstall != null && uninstall.Plugins.SequenceEqual([plugin]) && uninstall.Packages.Length > 0 &&
            !uninstall.Packages.Contains("opencv-python"), "Invalid plugin review " + Removal.Note.Text + Removal.Kept.Text);
        await capture("dependencies-uninstall");
        await Removal.Commit();
        var final = page.Item!;
        Require(final.Id == third.Id && final.Active.Plan.Plugins.Length == 4 &&
            final.Active.Packages.Keys.ToHashSet().SetEquals(third.Active.Packages.Keys.Except(uninstall!.Packages)) &&
            final.Active.Packages.ContainsKey("opencv-python") && !Run.Active &&
            JsonSerializer.Serialize(page.CurrentCatalog.Workspaces.Single(w => w.Id == other.Id)) == saved,
            "Explicit uninstall " + page.LastMessage);
        Record("PASS move-only; explicit uninstall removed " + string.Join(",", uninstall!.Packages) + " and kept shared OpenCV");
    }
}

using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls.Primitives;

namespace Hub;

public partial class MainWindow
{
    private async Task WorkflowBatchSmoke(Func<string, Task> capture)
    {
        string root = Path.GetFullPath("build/checks/workflow-batch");
        string samples = Path.GetFullPath("build/checks/civitai-lab/json");
        string plugins = Environment.GetEnvironmentVariable("HUB_TEST_PLUGINS") ?? throw new InvalidDataException("Missing test sources");
        string log = Path.Combine(root, "result.txt");
        File.WriteAllText(log, "");
        void Record(string msg) => File.AppendAllText(log, msg + "\n");
        var group = WorkflowGraph.Parse("""
            {"nodes":[{"id":1,"type":"workflow/G","mode":4}],"extra":{"groupNodes":{"G":{
                "nodes":[{"index":0,"id":-1,"type":"UnetLoaderGGUF"},{"index":1,"id":-1,"type":"VAELoader"}]}}}}
            """u8.ToArray());
        Require(group.LegacyGroups == 1 && group.Nodes.Count == 2 && group.Nodes.All(n => n.Skipped), "Legacy group members");
        Record("PASS legacy group bypass");
        string[] files = ["2879736-0.json", "2879736-2.json", "819999-0.json", "2879736-4.json"];
        static string Hash(string file) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
        string[] Digests() => files.Select(f => Hash(Path.Combine(samples, f))).ToArray();
        var hashes = Digests();
        await LoadLibrary(root);
        var page = WorkspaceView;
        await page.Detection;
        var blank = page.CurrentCatalog.Workspaces.Single(w => w.Name == "日常创作");
        string saved = JsonSerializer.Serialize(blank);
        string tag = Guid.NewGuid().ToString("N")[..6];
        page.SelectWorkspace(blank.Id);
        var probe = WorkflowGraph.Parse("""
            {"nodes":[{"id":1,"type":"ModelAttentionBackend","widgets_values":["comfy kitchen attention"]},
                {"id":2,"type":"ModelAttentionBackend","widgets_values":["skipped_value"],"mode":4}]}
            """u8.ToArray());
        var cpu = page.ActiveRuntime!;
        var profile = new LaunchProfile("test", Attention: "--use-sage-attention");
        var info = WorkflowRuntime.Describe(cpu, blank.Active, profile, [probe], null, null);
        Require(info.Contains("需要 GPU") && info.Contains("comfy kitchen attention") && !info.Contains("skipped_value"), info);
        var gpu = cpu with { Torch = "2.9.1+cu130", Device = "cu130" };
        var hardware = new HardwareReport("", 0, [], [new("GPU", 8000, "", 86)], 128, null);
        info = WorkflowRuntime.Describe(gpu, blank.Active, profile, [], hardware, null);
        Require(info.Contains("CUDA 13.0") && info.Contains("驱动") && info.Contains("未安装 sageattention"), info);
        Require(await page.Apply(page.ForCurrent("clone") with { Name = "合并补齐 " + tag }, "测试副本"), page.LastMessage);
        var current = page.Item!;
        var dir = new WorkspaceFiles(root, current).Folder("workflows");
        foreach (var input in files) WorkflowPanel.CopyJson(Path.Combine(samples, input), dir);
        OpenWorkflows();
        string[] expected = ["ComfyUI-GGUF", "ComfyUI-KJNodes"];
        async Task PreviewSources(string[] names)
        {
            await Flows.Checking;
            await Flows.OpenIndex();
            await Flows.ToggleFiles();
            var choices = Flows.MergedChoices;
            Record("choices " + string.Join(", ", choices.Select(c => c.Name + " " + c.Usage)));
            Require(choices.Length == names.Length && names.ToHashSet().SetEquals(choices.Select(c => c.Name)),
                "Unexpected providers " + Flows.IndexStatus.Text + Flows.BatchSummary.Text);
            foreach (var c in choices)
            {
                Flows.SetSource(c, null, null, Path.Combine(plugins, c.Name));
                c.Picked = true;
            }
            Require(Flows.BatchButton.IsEnabled, Flows.BatchSummary.Text);
            Require(Flows.BatchHeader.IsVisible && !Flows.SingleHeader.IsVisible && !Flows.RemoveButton.IsEnabled,
                "Batch header must not show single-file controls");
            Require(Flows.BatchRuntime.Text.Contains(cpu.Python) && Flows.BatchRuntime.Text.Contains(cpu.Torch) &&
                Flows.IndexStatus.Text.Contains($"缺少依赖 {names.Length} 项"), Flows.BatchRuntime.Text + Flows.IndexStatus.Text);
        }
        await PreviewSources([..expected, "ComfyUI-VideoHelperSuite"]);
        var conflict = await Flows.PreviewBatch();
        Record("conflict " + Trial.Error.Text);
        Require(conflict?.Issues.Any(i => i.Contains("cv2") && i.Contains("KJNodes") && i.Contains("VideoHelperSuite")) == true &&
            !Trial.Primary.IsEnabled && page.Item?.Current == current.Current, "Missing OpenCV conflict " + Trial.Error.Text);
        await capture("batch-conflict");
        Trial.TryClose();
        File.Move(Path.Combine(dir, files[^1]), Path.Combine(root, tag + ".excluded"));
        Flows.Read(page);
        await PreviewSources(expected);
        Width = 940; Height = 620;
        Flows.BatchChoices.BringIntoView();
        await capture("batch-overview");
        var plan = await Flows.PreviewBatch();
        Record("review " + Trial.Error.Text + " " + plan?.DownloadBytes);
        Require(plan is { Issues.Length: 0, Plugins.Length: 2 } && plan.DownloadBytes < 350L * 1024 * 1024 &&
            Trial.VerifyCopy.Visibility == Visibility.Collapsed && Trial.ManageLocal.IsChecked == false, "Review failed " + Trial.Error.Text);
        Trial.ManageLocal.IsChecked = true;
        await Trial.Install();
        var installed = page.Item!;
        Record($"install {Trial.Error.Text} {page.LastMessage} packages " + string.Join(",", installed.Active.Packages.Keys));
        Require(installed.Active.WorkflowOrigins?.Count == 2 && installed.Active.WorkflowOrigins.All(p =>
            p.Value.Files?.Length == 2 && p.Value.Files.Select(f => f.File).ToHashSet().SetEquals(files[..2])) &&
            installed.Active.Packages.ContainsKey("gguf") && installed.Active.Packages.ContainsKey("opencv-python-headless") &&
            installed.Snapshots?.Length == 1 && !Run.Active, "Unexpected install " + Trial.Error.Text);
        Trial.TryClose();
        Width = 1250; Height = 820;
        Flows.Read(page);
        await Flows.Checking;
        await Flows.OpenIndex();
        var usage = Flows.UsageSummary.Text;
        Record(usage);
        Require(expected.All(usage.Contains) && files[..2].All(usage.Contains) && usage.Contains("opencv-python-headless"), "Usage missing");
        Flows.UsageSummary.BringIntoView();
        await capture("batch-usage");
        var manual = (await Ipc.Work(page.ForCurrent("package-review") with { Name = "pyparsing" })).Result!.Package!;
        Require(await page.Apply(page.ForCurrent("package-apply") with { Review = manual.Id, Name = "pyparsing" }, "已保留"), page.LastMessage);
        var before = page.Item!;
        static string ManualHash(WorkspaceItem w) => Hash(Path.Combine(w.Active.Path, "venv/Lib/site-packages/pyparsing/__init__.py"));
        string manualHash = ManualHash(before);
        async Task RemovePreview(string file)
        {
            Flows.Read(page);
            await Flows.Checking;
            for (int i = 0; i < Flows.Grid.Items.Count; ++i)
            {
                Flows.Grid.SelectedIndex = i;
                await Flows.Checking;
                if (Flows.TestFileName == file) break;
            }
            Require(Flows.TestFileName == file, "Missing " + file);
            await Flows.ReviewRemoval();
            Record(file + " " + Removal.Note.Text + "\n" + Removal.Details.Text + "\n" + Removal.Kept.Text);
        }
        await RemovePreview(files[0]);
        Require(Removal.Plan is { Plugins.Length: 0, Packages.Length: 0 } && Removal.Move.IsEnabled, "Shared references lost");
        Removal.Move.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        await Flows.Checking;
        Require(Flows.Grid.Items.Count == 2 && page.Item?.Current == before.Current, "Unexpected revision");
        await RemovePreview(files[1]);
        var cleanup = Removal.Plan;
        Require(cleanup != null && cleanup.Plugins.ToHashSet().SetEquals(expected) &&
            cleanup.Packages.ToHashSet().SetEquals(before.Active.Packages.Keys.Except(["pyparsing"])) && Removal.Confirm.IsEnabled,
            "Cleanup failed " + Removal.Kept.Text);
        await capture("batch-cleanup");
        await Removal.Commit();
        var after = page.Item!;
        var catalog = await Ipc.Work(new(root, "list"));
        Require(after.Id == current.Id && after.Current != before.Current && after.Active.Packages.Keys.SequenceEqual(["pyparsing"]) &&
            after.Protected!.Contains("package:pyparsing") && ManualHash(after) == manualHash && after.Active.Plan.Plugins.Length == 0 &&
            WorkflowIndex.Read(after, default).Files.Single().File == files[2] && hashes.SequenceEqual(Digests()) &&
            JsonSerializer.Serialize(catalog.Workspaces.Single(w => w.Id == blank.Id)) == saved && !Run.Active, page.LastMessage);
        Record("PASS 2 LTX + FLUX, first move kept shared providers, last removal kept manual bytes and other workspace, no launch");
        GoTo(InstallNav);
        page.AssetsTab.IsChecked = true;
        var assets = page.Assets;
        await assets.Loading;
        Require(assets.Storage.IsVisible && assets.StorageBreakdown.Text.Contains("历史版本"), "Storage " + assets.Error.Text);
        assets.Storage.IsExpanded = true;
        Record(assets.Storage.Header + "\n" + assets.StorageBreakdown.Text);
        await capture("batch-storage");
    }
}

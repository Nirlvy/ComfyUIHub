using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls.Primitives;

namespace Hub;

public partial class MainWindow
{
    // Opt-in local acceptance. Neither models nor proprietary workflow data ship with the test.
    private async Task WorkflowCompatibilitySmoke(string mode, Func<string, Task> capture)
    {
        var folder = Path.GetFullPath(Environment.GetEnvironmentVariable("HUB_TEST_LIBRARY") ?? "");
        Require(Path.GetDirectoryName(folder) == Path.GetFullPath("build/checks") &&
            Path.GetFileName(folder).StartsWith("capability-gpu-"), "Use a disposable GPU fixture");
        string[] inputs = Directory.GetFiles(Path.Combine(folder, "待导入"), "*.json").Order().ToArray();
        Require(inputs.Length == 2, "Prepare the two original samples");
        static string Hash(string file) => Convert.ToHexStringLower(SHA256.HashData(WorkflowFile.Read(file)));
        string[] hashes = inputs.Select(Hash).ToArray();
        string log = Path.Combine(folder, "result.txt");
        void Record(string text) => File.AppendAllText(log, $"{DateTimeOffset.Now:O}  {text}\n");
        Record(mode);
        await LoadLibrary(folder);
        var page = WorkspaceView;
        await page.Detection;
        var item = page.CurrentCatalog.Workspaces.Single();
        page.SelectWorkspace(item.Id);
        Require(item.Name == "同区图像和视频" && page.ActiveRuntime?.Device?.StartsWith("cu") == true,
            "Wrong workspace or runtime");
        string[] expected = ["ComfyUI-PerfectVideoResolution", "ComfyUI-Pixaroma", "ComfyUI-QwenVL-Mod", "rgthree-comfy", "RES4LYF"];
        void CheckFiles()
        {
            Require(page.Item!.Id == item.Id && inputs.Select(Hash).SequenceEqual(hashes), "Original samples changed");
            string dir = new WorkspaceFiles(folder, page.Item!).Folder("workflows");
            Require(Directory.GetFiles(dir, "*.json").Order().Select(Hash).SequenceEqual(hashes), "Imported files changed");
        }
        void Cold()
        {
            Require(!Run.Active && !Run.HasSession &&
                !Directory.EnumerateFiles(new WorkspaceFiles(folder, page.Item!).Folder("logs"), "*.log").Any(),
                "An offline test must not start ComfyUI");
        }
        async Task<WorkflowReport> Select(string path)
        {
            await Flows.Checking;
            for (int i = 0; i < Flows.Grid.Items.Count; i++)
            {
                Flows.Grid.SelectedIndex = i;
                if (Flows.TestFileName != Path.GetFileName(path)) continue;
                await Flows.Checking;
                var r = Flows.Report ?? throw new InvalidDataException(Flows.EmptyTitle.Text + Flows.EmptyHelp.Text);
                Record($"{Path.GetFileName(path)}  {page.Item!.Active.Sources["ComfyUI"].Label}  {r.Summary}  " +
                    $"checked={r.CheckedOptions} available={r.Available} core={r.CoreChecks}  " +
                    string.Join(", ", r.Findings.Select(f => $"{f.Title} · {f.Reason}")));
                return r;
            }
            throw new InvalidDataException("Missing test sample");
        }
        async Task Batch(bool missing)
        {
            await Flows.OpenIndex();
            await Flows.ToggleFiles();
            var choices = Flows.MergedChoices;
            Record(Flows.IndexStatus.Text + "  " + Flows.BatchSummary.Text + "  " + Flows.BatchCore.Content);
            Require(Flows.BatchButton.IsEnabled && choices.Length == 5 && expected.ToHashSet().SetEquals(choices.Select(c => c.Name)) &&
                choices.All(c => c.Picked) && (Flows.BatchCore.Content != null) == missing &&
                Flows.IndexStatus.Text.Contains("本体缺项") == missing, "Wrong combined core or provider findings");
        }
        async Task Preview(bool missing)
        {
            string local = Environment.GetEnvironmentVariable("HUB_TEST_PLUGINS") ?? throw new InvalidDataException("No reviewed sources");
            foreach (var c in Flows.MergedChoices) Flows.SetSource(c, null, null, Path.Combine(local, c.Name));
            var review = await Flows.PreviewBatch();
            Require(review is { Issues.Length: 0, Plugins.Length: 5, DownloadBytes: < 367001600 } &&
                Trial.Warnings.Text.Contains("moss_image") == missing && Trial.Destination.SelectedIndex == 0 &&
                Trial.ManageLocal.IsChecked == false, "Wrong install preview " + Trial.Error.Text + Flows.BatchSummary.Text +
                    Trial.Warnings.Text + string.Join(" ", review?.Issues ?? []));
            Record("review  " + string.Join(", ", review!.Packages.Where(p => p.Added).Select(p => p.Name)));
            await capture(missing ? "compat-review-old" : "compat-review");
            Cold();
        }
        Width = 1250;
        Height = 820;
        if (mode == "workflow-compat-inspect")
        {
            CheckFiles();
            OpenWorkflows();
            var video = await Select(inputs[0]);
            Require(video.Available == 0 && video.Findings.Count(x => x.Area == WorkflowArea.Provenance) == 3 &&
                Flows.VersionRows.Items.Count == 3 && !Flows.Versions.IsExpanded && Flows.SingleEncoder.Content == null,
                "Local copies should keep one advisory per provider");
            string values = Flows.EffectiveValues.Text;
            Require(values.Contains("scheduler = beta57") && values.Contains("控件原值 simple") &&
                values.Contains("PrimitiveFloat.value = 10") && values.Contains("控件原值 2）") &&
                values.Contains("shift_audio = 3") && values.Contains("控件原值 4）"), values);
            Flows.Parameters.IsExpanded = true;
            await capture("compat-effective");
            Width = 940; Height = 620;
            await capture("compat-effective-small");
            await Select(inputs[1]);
            Require(Flows.EffectiveValues.Text.Contains("steps = 25") && Flows.EffectiveValues.Text.Contains("cfg = 3") &&
                Flows.VersionRows.Items.Count == 0 && !Run.Active, "Stale parameter or version rows");
            await Flows.OpenIndex();
            await Flows.ToggleFiles();
            Require(Flows.BatchCore.Content == null && Flows.BatchEncoder.Content == null && Flows.MergedChoices.Length == 0,
                "Stale batch hint");
            Record("offline recheck PASS");
            // Optional post-run comparison. Never feed captured registrations back to the UI.
            string captureFile = Path.Combine(folder, "service-nodes.json");
            if (File.Exists(captureFile))
            {
                var captured = NodeRegistry.Parse(WorkflowFile.Read(captureFile));
                foreach (var input in inputs)
                {
                    bool isVideo = input == inputs[0];
                    var saved = WorkflowGraph.Parse(WorkflowFile.Read(input));
                    var check = WorkflowCheck.Analyze(saved, item, captured, PluginsFor(item));
                    Require(check.MatchedTypes == (isVideo ? 23 : 13) && check.CheckedOptions == (isVideo ? 5 : 4) &&
                        check.Findings.Length == (isVideo ? 3 : 0) && check.Findings.All(f => f.Area == WorkflowArea.Provenance),
                        "Captured registry differs from the expected service report " + check.Summary);
                    string prompt = Path.Combine(folder, isVideo ? "video.api.json" : "image.api.json");
                    var executed = WorkflowGraph.Parse(WorkflowFile.Read(prompt)).Nodes.ToDictionary(n => n.Key);
                    int compared = 0;
                    foreach (var node in saved.Nodes.Where(n => !n.Skipped))
                    {
                        var expectedValues = node.Options.Concat(node.Parameters).Where(x => x.Value != null).ToArray();
                        if (expectedValues.Length == 0) continue;
                        var actual = executed[node.Key.Replace('/', ':')];
                        Require(actual.Type == node.Type && expectedValues.All(x => actual.Options.Concat(actual.Parameters)
                            .Any(y => y.Field == x.Field && x.Value == y.Value)), "Execution value mismatch " + node.Location);
                        compared += expectedValues.Length;
                    }
                    Require(compared >= (isVideo ? 10 : 6), "Too few graph values checked");
                    Record($"captured service replay PASS  nodes={check.MatchedTypes}  options={check.CheckedOptions}  values={compared}");
                }
                Require(!Run.Active && Flows.Report?.Available == 0, "Replay changed UI evidence");
            }
            return;
        }
        if (mode == "workflow-compat-encoder")
        {
            Cold();
            CheckFiles();
            Require(item.Active.Sources["ComfyUI"].Label == "v0.42.0" &&
                expected.Append("ComfyUI").ToHashSet().SetEquals(item.Active.Sources.Keys), "Finish the plugin install first");
            OpenWorkflows();
            await Select(inputs[1]);
            Require(Flows.SingleEncoder.Content == null, "Unrelated file prompted for video tools");
            await Select(inputs[0]);
            Require(Flows.SingleEncoder.Content is string message && message.Contains("#260") &&
                message.Contains("imageio-ffmpeg"), "Video tool hint not shown");
            await capture("compat-encoder");
            await Flows.OpenIndex();
            await Flows.ToggleFiles();
            Require(Flows.BatchEncoder.Content != null && Flows.MergedChoices.Length == 0, "Tool counted as a plugin");
            await capture("compat-encoder-batch");
            var button = Descendants(Flows.BatchEncoder).OfType<ButtonBase>().Single();
            void OpenEncoder()
            {
                button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
                Require(PackageSheet.IsVisible && PackageSheet.Input.Text == "imageio-ffmpeg" &&
                    PackageSheet.Pending == null && page.Item!.Current == item.Current, "Unexpected implicit action");
            }
            OpenEncoder();
            PackageSheet.Close();
            OpenEncoder();
            await PackageSheet.Preview();
            Require(PackageSheet.Pending is { Name: "imageio-ffmpeg", DownloadBytes: < 67108864 },
                "Encoder review failed " + PackageSheet.Status.Text);
            await capture("compat-encoder-preview");
            Require(await PackageSheet.Confirm(), page.LastMessage);
            var prepared = page.Item!;
            Require(prepared.Protected!.Contains("package:imageio-ffmpeg") && prepared.Active.Requested!.ContainsKey("imageio-ffmpeg")
                && prepared.Active.WorkflowOrigins?.Count == expected.Length, "Manual package or workflows lost");
            OpenWorkflows();
            await Select(inputs[0]);
            Require(Flows.SingleEncoder.Content == null, "Stale encoder hint");
            CheckFiles();
            Cold();
            Record("manual encoder PASS  " + prepared.Active.Packages["imageio-ffmpeg"]);
            return;
        }
        if (mode == "workflow-compat-run")
        {
            CheckFiles();
            Require(item.Active.Sources["ComfyUI"].Label == "v0.42.0" &&
                expected.Append("ComfyUI").ToHashSet().SetEquals(item.Active.Sources.Keys) &&
                item.Active.Packages.ContainsKey("imageio-ffmpeg"), "Finish offline install first");
            string ready = Path.Combine(folder, "service.txt"), stop = Path.Combine(folder, "stop.txt");
            Require(!File.Exists(ready) && !File.Exists(stop), "Use new rendezvous files");
            var model = Environment.GetEnvironmentVariable("HUB_TEST_MODELS");
            Require(Directory.Exists(model), "Use local test models");
            ShowLog();
            var run = Run.Start(page, item, page.ActiveRuntime!,
                new LaunchProfile("离线验收", Preview: "none", Cache: "--cache-none", Reserve: "1.3", Offline: true),
                new Preferences("cn", "", item.Id, Browser: false, Models: [new(model!, "*")]));
            try
            {
                var deadline = DateTime.UtcNow.AddMinutes(4);
                while (!run.IsCompleted && !Run.Ready && DateTime.UtcNow < deadline) await Task.Delay(250);
                Require(Run.Ready && Run.NodesFor(item) != null, "Service failed " + Run.Output.Text[^Math.Min(900, Run.Output.Text.Length)..]);
                Record("ready " + Run.Address);
                OpenWorkflows();
                foreach (var file in inputs)
                {
                    var live = await Select(file);
                    Require(live.Available > 600 && live.CoreChecks > 0 && live.CheckedOptions >= 4 &&
                        Flows.SingleCore.Content == null && !live.Findings.Any(f => f.Search != null || f.Area == WorkflowArea.Core),
                        "Live registry did not confirm installed capabilities " + live.Summary);
                    await capture("compat-live-" + (file == inputs[0] ? "video" : "image"));
                }
                await Flows.OpenIndex();
                await Flows.ToggleFiles();
                Require(Flows.BatchCore.Content == null && Flows.MergedChoices.Length == 0 &&
                    Flows.LiveStatus.Text.Contains("本次服务注册"), "Batch did not use current registry");
                Record("live  " + Flows.IndexStatus.Text + "  " + Flows.LiveStatus.Text);
                await capture("compat-live");
                ShowLog();
                File.WriteAllText(ready, Run.Address);
                // A separate, supervised client submits only the reviewed local inference graphs.
                while (!run.IsCompleted && !File.Exists(stop)) await Task.Delay(500);
                Require(!run.IsCompleted, "Unexpected exit");
                await capture("compat-run");
            }
            finally
            {
                if (Run.Active) await Run.StopService();
                await run;
            }
            CheckFiles();
            Record("stopped");
            return;
        }
        Cold();
        OpenWorkflows();
        if (Flows.Grid.Items.Count == 0) Flows.TestImport(inputs);
        await Flows.Checking;
        CheckFiles();
        if (item.Active.Sources["ComfyUI"].Label == "v0.41.0")
        {
            var video = await Select(inputs[0]);
            var scheduler = video.Findings.Single(f => f.Title == "beta57");
            Require(Flows.SingleCore.Content == null && scheduler.Search == "RES4LYF" &&
                scheduler.Evidence.Contains("#105 › #9") && scheduler.Evidence.Contains("子图外层传入"),
                "Incorrect subgraph override " + scheduler);
            await capture("compat-subgraph");
            var image = await Select(inputs[1]);
            Require(image.Findings.Single(f => f.Area == WorkflowArea.Core) is
                { Support: CoreSupport.Missing, Title: "CLIPLoader.type = moss_image", Search: null } issue &&
                issue.Reason.Contains("0.42.0") && Flows.Choices.Count(c => c.Picked) == 1 &&
                Flows.SingleCore.Content != null, "Expected core and plugin remedies");
            await capture("compat-single");
            Width = 940; Height = 620;
            await capture("compat-single-small");
            await Batch(true);
            await capture("compat-batch-small");
            Width = 1250; Height = 820;
            await capture("compat-batch");
            if (mode == "workflow-compat-install")
            {
                await Preview(true);
                Trial.TryClose();
            }
            Flows.UpdateLayout();
            var button = Descendants(Flows.BatchCore).OfType<ButtonBase>().Single(b => b.Tag is WorkflowFinding);
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
            var versions = page.VersionPage;
            Require(current == VersionNav && versions.InstalledTab.IsChecked == true && versions.Pending == null &&
                page.Item?.Current == item.Current, "Version link changed state");
            Cold();
            if (mode == "workflow-compat") { Record("offline preflight PASS"); return; }
            await versions.ReviewCore("v0.42.0");
            var upgrade = versions.Pending ?? throw new InvalidDataException(versions.Notice.Text);
            Require(upgrade.Source.Label == "v0.42.0" && upgrade.Source.Commit == WorkflowEffectiveChecks.Core042.Commit,
                "Unexpected target");
            Record($"upgrade  {upgrade.Source.Label}  {upgrade.DownloadBytes}");
            await capture("compat-upgrade");
            Require(await versions.CommitReview(upgrade) && page.Item!.Snapshots!.Any(s => s.Revision == item.Current), page.LastMessage);
            Record("upgrade applied with snapshot");
        }
        CheckFiles();
        Cold();
        Require(mode == "workflow-compat-install" && page.Item!.Active.Sources["ComfyUI"].Label == "v0.42.0",
            "Unexpected preparation stage");
        OpenWorkflows();
        var next = await Select(inputs[1]);
        Require(!next.Findings.Any(x => x.Area == WorkflowArea.Core) && next.CoreChecks > 0 &&
            Flows.SingleCore.Content == null, "Stale warning after upgrade");
        await Batch(false);
        await Preview(false);
        Trial.ManageLocal.IsChecked = true;
        string rev = page.Item!.Current;
        await Trial.Install();
        var after = page.Item!;
        Record(Trial.Heading.Text + "  " + Trial.Error.Text + "  " + page.LastMessage);
        Require(after.Active.Trial == null && after.Active.WorkflowOrigins?.Count == expected.Length &&
            expected.Append("ComfyUI").ToHashSet().SetEquals(after.Active.Sources.Keys) &&
            after.Snapshots!.Any(s => s.Revision == rev), "Install failed " + Trial.Error.Text + page.LastMessage);
        await capture("compat-installed");
        Trial.TryClose();
        Flows.Read(page);
        foreach (var input in inputs)
        {
            var check = await Select(input);
            Require(!check.Findings.Any(f => f.Area == WorkflowArea.Core || f.Search != null && f.Component == null),
                "Remaining installable dependency");
        }
        CheckFiles();
        Cold();
        Record($"offline install PASS  {after.Active.Packages.Count} packages  {after.Snapshots!.Length} snapshots");
    }
}

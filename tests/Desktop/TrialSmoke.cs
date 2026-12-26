using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace Hub;

public partial class MainWindow
{
    private async Task TrialSmoke(Func<string, Task> capture, bool write)
    {
        var folder = Path.GetFullPath("build/checks/工作流验收");
        var store = Path.Combine(folder, "ComfyUI-HubData");
        await LoadLibrary(folder);
        var page = WorkspaceView;
        await page.Detection;
        var source = page.CurrentCatalog.Workspaces.Single(x => x.Name == "图片创作");
        var staged = page.CurrentCatalog.Workspaces.Single(x => x.Name == "节点补齐验收");
        var before = page.CurrentCatalog.Workspaces.ToDictionary(w => w.Id, w => JsonSerializer.Serialize(w));
        var db = Path.Combine(store, "catalog.sqlite");
        var original = File.ReadAllBytes(db);
        page.SelectWorkspace(source.Id);
        GoTo(HomeNav);
        await Home.Reading;
        Require(Home.Recent.Items.Count == 2 && ReferenceEquals(Home.Work.SelectedItem, source), "Recent workflow list is incomplete");
        await capture("workspace-home");
        GoTo(WorkNav);
        await capture("workspace-overview");
        OpenWorkflows();
        await Flows.Checking;
        Require(Flows.Grid.Items.Count == 2 && Flows.Report is { Total: 34 }, "Both workflows must be present");
        int first = Enumerable.Range(0, 2).First(i =>
        {
            Flows.Grid.SelectedIndex = i;
            return !Flows.TestFileName.Contains("中文版");
        });
        await Flows.Checking;
        Require(Flows.Choices.Count(c => c.Picked) == 5 && Flows.Choices.All(c => c.Item.Area != WorkflowArea.Skipped || !c.Picked),
            "Incorrect automatic choices");
        await capture("workspace-flow");
        Width = 940; Height = 620;
        await capture("workspace-flow-narrow");
        Width = 1250; Height = 805;
        Flows.Choices.First(c => c.Name == "RES4LYF").Picked = false;
        Flows.Grid.SelectedIndex = 1 - first;
        await Flows.Checking;
        Require(Flows.Choices.Count(c => c.Picked) == 5, "Selections leaked to the other workflow");
        Flows.Grid.SelectedIndex = first;
        await Flows.Checking;
        Require(Flows.Choices.Count(c => c.Picked) == 4, "Per-file choices lost");
        var choice = Flows.Choices.Single(c => c.Name == "RES4LYF");
        choice.Picked = true;
        Trial.Detail(page, choice);
        await capture("workspace-source");
        Trial.TryClose();
        Require(!Trial.IsVisible && Shell.IsEnabled, "Source overlay did not close");
        if (!write)
        {
            string conflict = Path.Combine(folder, "test-" + Guid.NewGuid().ToString("N") + ".zip");
            try
            {
                using (var archive = ZipFile.Open(conflict, ZipArchiveMode.Create))
                {
                    archive.CreateEntry("__init__.py");
                    using var writer = new StreamWriter(archive.CreateEntry("requirements.txt").Open());
                    writer.Write("numpy==0.0.1\n");
                }
                foreach (var row in Flows.Choices) row.Picked = row.Name == "ComfyUI-QwenVL-Mod";
                var pick = Flows.Choices.Single(x => x.Picked);
                Flows.SetSource(pick, null, null, conflict);
                await Flows.PreviewSelection();
                Require(Flows.PreviewResult is { Id.Length: 0, Issues.Length: > 0 } &&
                    !Trial.Primary.IsEnabled && Trial.Error.Text.Contains("numpy"), "Conflict did not block trial " + Trial.Error.Text);
                Trial.Badge.Text = "测试声明 · 非插件真实要求";
                await capture("workspace-conflict");
                Trial.TryClose();
            }
            finally { File.Delete(conflict); }
            var saved = page.CurrentCatalog.Workspaces.LastOrDefault(w => w.Snapshots?.Length > 0);
            if (saved != null)
            {
                page.SelectWorkspace(saved.Id);
                GoTo(SnapshotNav);
                await Backups.Checking;
                Require(Backups.Review is { Issues.Length: 0 } && Backups.RestoreButton.IsEnabled, "Cannot read snapshot");
                await capture("workspace-snapshot-list");
                Width = 940; Height = 620;
                await capture("workspace-snapshot-small");
            }
            Require(File.ReadAllBytes(db).SequenceEqual(original), "Read-only UI test modified the library");
            return;
        }

        // Use the archives reviewed by verify_trials.py, never sources embedded in a workflow.
        foreach (var row in Flows.Choices.Where(c => c.Picked))
        {
            var pin = staged.Active.Sources[row.Name];
            var archive = Path.Combine(store, "sources", pin.Digest + ".zip");
            Require(pin.Kind == "手动导入" && File.Exists(archive), "Missing reviewed archive " + row.Name);
            Flows.SetSource(row, null, null, archive);
        }
        await Flows.PreviewSelection();
        var preview = Flows.PreviewResult;
        Require(preview is { Plugins.Length: 5, Issues.Length: 0 } && preview.Packages.Count(p => p.Added) == 12,
            "Batch review failed " + Trial.Error.Text + Flows.Message.Text);
        Require(preview!.Packages.Single(p => p.Name == "opencv-python").Owners.Length == 2, "OpenCV ownership");
        Require(File.ReadAllBytes(db).SequenceEqual(original), "Preview wrote the catalog");
        await capture("workspace-review");
        Trial.PluginGroup.IsExpanded = false;
        Trial.PackageGroup.IsExpanded = true;
        await capture("workspace-owners");
        Trial.Destination.SelectedIndex = 2;
        Trial.NewName.Text = source.Name;
        Require(!Trial.Primary.IsEnabled, "Duplicate name accepted");
        string name = "视频 · 验证副本 " + (before.Count - 2);
        Trial.NewName.Text = name;
        Require(Trial.Primary.IsEnabled, "Cannot confirm trial " + Trial.Error.Text);
        var job = Trial.Install();
        await Task.Delay(950);
        await capture("workspace-validating");
        await job;
        var clone = page.CurrentCatalog.Workspaces.SingleOrDefault(w => w.Name == name);
        Require(clone != null && page.Item?.Id == source.Id && clone.Versions.Length == 1,
            "Trial failed " + page.LastMessage + " / " + Trial.Error.Text);
        var result = clone!.Active.Trial;
        Require(result is { Matched: 23, Options: 4, Missing.Length: 0, Extensions: 1, Pending: 0 },
            "Live result was " + JsonSerializer.Serialize(result));
        await capture("workspace-success");
        Trial.SwitchToCopy();
        await Flows.Checking;
        Require(page.Item?.Id == clone.Id && Flows.Grid.Items.Count == 2, "Switch to trial failed");
        GoTo(SnapshotNav);
        await Backups.Checking;
        Require(Backups.List.Items.Count == 0, "Unexpected inherited snapshot");
        await capture("workspace-empty-snapshot");
        Backups.NewButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Backups.Title.Text = "MiniMax H3 节点验证通过";
        Backups.Note.Text = "已核对节点和调度器选项，保留两份工作流。";
        await capture("workspace-create-snapshot");
        await Backups.SaveCurrent();
        await Backups.Checking;
        Require(Backups.Review is { Issues.Length: 0 } && Backups.RestoreButton.IsEnabled, "Cannot restore " + Backups.Message.Text + Backups.Readiness.Text);
        var savedSnapshot = page.Item!.Snapshots!.First();
        Require(savedSnapshot.Note == Backups.Note.Text && savedSnapshot.Manual, "Snapshot note was lost");
        var files = new WorkspaceFiles(folder, clone);
        var testFlow = Path.Combine(files.Folder("workflows"), "临时测试.json");
        File.Copy(Path.Combine(files.Folder("workflows"), result!.File), testFlow);
        Require(await page.Apply(page.ForCurrent("protect") with { Component = "package:opencv-python", Locked = true }, ""), page.LastMessage);
        await Backups.Checking;
        var check = Backups.Review!;
        Require(check.Rows.Single(x => x.Label == "工作流").Changes.Single().Contains("临时测试.json") &&
            check.Rows.Single(x => x.Label == "仓库与标记").Changes.Single().Contains("opencv-python"), "Restore diff was incomplete");
        await capture("workspace-snapshot");
        var change = Descendants(Backups.Rows).OfType<ToggleButton>().First(t => t.DataContext is SnapshotRow { Label: "工作流" });
        change.IsChecked = true;
        await capture("workspace-snapshot-diff");
        var restore = page.ForCurrent("restore", version: savedSnapshot.Id) with { Name = savedSnapshot.Title, Review = check.Id };
        Require(await Backups.Apply(restore, "恢复通过"), "Restore failed " + page.LastMessage);
        await Backups.Checking;
        Require(page.Item!.Id == clone.Id && page.Item.Current != clone.Current && page.Item.Versions.Length == 2 &&
            !page.Item.Protected!.Contains("package:opencv-python") && File.Exists(testFlow) &&
            Directory.GetFiles(new WorkspaceFiles(folder, page.Item).Folder("workflows"), "*.json").Length == 2, "Restore did not isolate old files");
        await capture("workspace-restored");
        GoTo(QueueNav);
        await capture("workspace-queue");
        foreach (var space in page.CurrentCatalog.Workspaces.Where(w => before.ContainsKey(w.Id)))
            Require(before[space.Id] == JsonSerializer.Serialize(space), "Original workspace changed");
        Require(page.CurrentCatalog.Workspaces.Length == before.Count + 1, "Unexpected trial count");
    }
}

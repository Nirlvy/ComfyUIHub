#if DEBUG
using System.IO;
using System.Windows;

namespace Hub;

public partial class MainWindow
{
    private async Task SnapshotCopySmoke(Func<string, Task> capture)
    {
        var page = WorkspaceView;
        var root = Path.GetFullPath("build/checks/snapshot-ui-09");
        Require(File.Exists(Path.Combine(root, "ComfyUI-HubData/catalog.sqlite")), "Run verify_snapshot_copy.py --fixture first");
        await LoadLibrary(root);
        await page.Detection;
        var source = page.CurrentCatalog.Workspaces.Single(w => w.Name == "插画");
        page.SelectWorkspace(source.Id);
        GoTo(SnapshotNav);
        await Backups.Checking;
        Require(Backups.List.Items.Count == 2 && Backups.KindFilter.SelectedIndex == 0, "Manual timeline");
        Backups.KindFilter.SelectedIndex = 1;
        Require(Backups.List.Items.Count == 1, "Auto timeline");
        Backups.KindFilter.SelectedIndex = 2;
        var oldCheck = Backups.Checking;
        Backups.Search.Text = "none";
        await oldCheck;
        Require(Backups.Empty.IsVisible && Backups.Review == null && !Backups.CopyButton.IsEnabled
            && !Backups.RestoreButton.IsEnabled, "Search retained a stale review");
        Backups.Search.Text = "红色";
        await Task.Delay(190);
        var superseded = Backups.Checking;
        Backups.Search.Text = "蓝色";
        await Task.WhenAll(superseded, Backups.Checking);
        Require(Backups.List.Items.Count == 1 && Backups.Notes.Text.Contains("蓝色") &&
                Backups.Review is { Issues.Length: 0, CopyIssues.Length: 0 } && Backups.CopyButton.IsEnabled,
            "Preview not ready " + Backups.Readiness.Text + " " + Backups.Warning.Text);
        Require(Backups.Review!.Rows.Any(r => r.Label == "界面设置" && r.Changed), "Settings difference missing");
        Backups.Search.Text = "";
        await Backups.Checking;
        Width = 940; Height = 620;
        await capture("snapshot-timeline-narrow");
        Width = 1250; Height = 820;
        await capture("snapshot-timeline");
        string suffix = Guid.NewGuid().ToString("N")[..6];
        var request = Backups.CopyRequest("从历史创建-" + suffix);
        Require(await Backups.Apply(request, "已创建"), "Copy failed " + page.LastMessage);
        var copy = page.Item!;
        var original = page.CurrentCatalog.Workspaces.Single(w => w.Id == source.Id);
        Require(copy.Name == request.Name && original.Current == source.Current &&
            original.Snapshots?.Length == 3 && copy.Snapshots is not { Length: > 0 } && copy.Locked!.Contains("Brush"),
            "Copy did not isolate source or restore marks");
        string SettingsFile(WorkspaceItem w) => Path.Combine(w.Active.Path, "ComfyUI/user/default/comfy.settings.json");
        Require(File.ReadAllText(SettingsFile(copy)).Contains("blue") && File.ReadAllText(SettingsFile(original)).Contains("red"),
            "Source and target preferences crossed");
        Require(Backups.List.Items.Count == 0 && !Backups.CopyButton.IsEnabled, "Old history leaked");
        Backups.OpenComposer();
        Backups.Title.Text = "新组合";
        Backups.Note.Text = "单独回退";
        await Backups.SaveCurrent();
        await Backups.Checking;
        var saved = page.Item!.Snapshots!.Single();
        File.WriteAllText(SettingsFile(copy), "{}");
        Backups.Recheck();
        await Backups.Checking;
        var restore = page.ForCurrent("restore", version: saved.Id) with { Review = Backups.Review!.Id, Name = saved.Title };
        Require(await Backups.Apply(restore, "已恢复"), "Restore failed " + page.LastMessage);
        Require(page.Item!.Current != copy.Current && page.Item.Snapshots!.Length == 2 &&
            File.ReadAllText(SettingsFile(page.Item)).Contains("blue") && File.ReadAllText(SettingsFile(copy)) == "{}"
            && File.ReadAllText(SettingsFile(original)).Contains("red"), "Independent restore failed");
        await Backups.Checking;
    }
}
#endif

#if DEBUG
using System.IO;
using System.Windows;
using System.Windows.Controls.Primitives;

namespace Hub;

public partial class MainWindow
{
    private async Task RepositorySmoke(Func<string, Task> capture, bool apply)
    {
        var page = WorkspaceView;
        Require(page.Library == Path.GetFullPath("build/checks/工作区验收"), "Requires an isolated fixture");
        await page.Detection;
        var source = page.CurrentCatalog.Workspaces.Single(w => w.Name == "包管理 A");
        var other = page.CurrentCatalog.Workspaces.Single(w => w.Name == "包管理 B");
        var first = page.CurrentCatalog.Workspaces[0];
        var flow = new List<string>();
        await RunPanel.ReadTerminal(new StringReader("Start\r\n\r0%\r1%\r30%\r100%\r\nDone"),
            flow.Add, _ => {});
        Require(flow.SequenceEqual(["Start", "100%", "Done"]), string.Join(" ", flow));
        Require(WorkspaceService.ProgressLine("@hub not json") == null && WorkspaceService.ProgressLine("@hub {}") == null,
            "Untrusted progress line");
        Require(HardwareReport.Label("other") == "未知构建", "Unknown GPU label");
        var lease = Path.Combine(page.Library, "lease-probe-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(lease, "stale");
        using (RunPanel.AcquireLease(lease))
        {
            try { using var second = RunPanel.AcquireLease(lease); throw new InvalidDataException("lease was not exclusive"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        Require(!File.Exists(lease), "stale lease was not reclaimed");
        var command = lease + ".control";
        WorkspacePage.PublishCommand(command, "pause");
        WorkspacePage.PublishCommand(command, "cancel");
        WorkspacePage.PublishCommand(command, "cancel");
        Require(File.ReadAllText(command) == "cancel", "Repeated cancel");
        File.Delete(command);
        page.SelectWorkspace(first.Id);
        GoTo(HomeNav);
        Require(Home.Core.Items.Count >= 2 && page.History.Items.Count == first.Versions.Select(v => v.Declaration).Distinct().Count(),
            "Core should be selectable separately");
        await capture("070-home");
        GoTo(InstallNav);
        page.AssetsTab.IsChecked = true;
        var ui = page.Assets;
        await ui.Loading;
        Require(ui.Grid.Items.OfType<RepositoryItem>().Count(r => r.Kind == "core") >= 2,
            "Missing local core " + ui.Error.Text + page.State.Text);
        await capture("070-cores");
        ui.Kind.SelectedIndex = 1;
        await capture("070-plugins");
        ui.Kind.SelectedIndex = 2;
        ui.Filter.Text = "humanize";
        var rows = ui.Grid.Items.OfType<RepositoryItem>().ToArray();
        Require(rows.Length >= 3 && rows.Single(r => r.Version == "4.12.0").Current.Contains(other.Name),
            "Incorrect Python references, " + ui.Error.Text);
        ui.Target.SelectedItem = source;
        Require(page.Item?.Id == source.Id, "Repository workspace picker");
        ui.Grid.SelectedItem = rows.Single(r => r.Version == "4.12.0");
        await capture("070-packages");
        var target = source.Active.Packages["humanize"] == "4.11.0" ? "4.12.0" : "4.11.0";
        ui.Grid.SelectedItem = rows.Single(r => r.Version == target);
        Require(ui.Use.IsEnabled, "Cannot select a different package version");
        ui.Use.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, ui.Use));
        for (int i = 0; i < 1200 && (!PackageSheet.IsVisible || !PackageSheet.Next.IsEnabled); i++) await Task.Delay(50);
        Require(PackageSheet.IsVisible && PackageSheet.Pending is { DownloadBytes: 0 } plan &&
                plan.Target == target && plan.Changes.All(c => c.Cached), "Offline preview " + PackageSheet.Status.Text);
        await capture("070-preview");
        Width = MinWidth;
        Height = MinHeight;
        await capture("070-preview-small");
        if (apply)
        {
            Require(await PackageSheet.Confirm(), "Apply package " + page.State.Text);
            Require(page.Item?.Id == source.Id && page.Item.Active.Packages["humanize"] == target &&
                    page.Item.Active.Requested?["humanize"] == "humanize==" + target &&
                    page.CurrentCatalog.Workspaces.Single(w => w.Id == other.Id).Current == other.Current,
                    "Package applied to wrong workspace");
            await capture("070-applied");
        }
        else PackageSheet.Close();
        GoTo(InstallNav);
        page.AssetsTab.IsChecked = true;
        await ui.Loading;
        await capture("070-packages-small");
        for (int i = 0; i < 1200 && report?.Root != page.CurrentPath; ++i) await Task.Delay(50);
        Require(report?.Root == page.CurrentPath, "Package scan after switch " + Status.Text);
        GoTo(PackageNav);
        Search.Text = "humanize";
        Require(Table.SelectedItem is Package pkg && pkg.Owners.Contains("手动安装"), "Package owner display");
        await capture("070-workspace-packages");
        InstallPackage.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, InstallPackage));
        Require(PackageSheet.IsVisible, "Package editor failed to open");
        PackageSheet.Input.Text = "pip install anything";
        await PackageSheet.Preview();
        Require(PackageSheet.Pending == null && PackageSheet.Status.Text.Contains("包名"), "Shell-like input accepted");
        PackageSheet.Close();
        GoTo(VersionNav);
        await page.VersionPage.ReviewCore("v0.49.0");
        Require(page.VersionPage.Pending?.Source.Label == "v0.49.0", page.VersionPage.Notice.Text);
        await capture("070-core-diff");
    }
}
#endif

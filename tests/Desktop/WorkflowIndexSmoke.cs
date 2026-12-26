#if DEBUG
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace Hub;

public partial class MainWindow
{
    private async Task WorkflowIndexSmoke(Func<string, Task> capture)
    {
        var page = WorkspaceView;
        var root = Path.GetFullPath("build/checks/workflow-ui-08");
        Require(File.Exists(Path.Combine(root, "ComfyUI-HubData/catalog.sqlite")), "Run verify_workflow_index.py --fixture first");
        await LoadLibrary(root);
        await page.Detection;
        var source = page.CurrentCatalog.Workspaces.Single(x => x.Name == "插画");
        var other = page.CurrentCatalog.Workspaces.Single(x => x.Name == "视频");
        page.SelectWorkspace(source.Id);
        OpenWorkflows();
        await Flows.Checking;
        await Flows.OpenIndex();
        Width = 940; Height = 620;
        await capture("workflow-index-narrow");
        Require(Flows.FileSelection.Children.Count == 2 && Flows.SlimButton.IsEnabled,
            "Index failed " + Flows.IndexTitle.Text + " " + Flows.IndexStatus.Text + " " + Flows.CopyStatus.Text);
        Require(Flows.Ranking.Text.Contains(other.Name) && Flows.Ranking.Text.Contains(source.Name)
            && Flows.Ranking.Text.Contains("同名")
            && Flows.LiveStatus.Text.Contains("无本次服务证据"), "Comparison " + Flows.Ranking.Text);
        var box = Flows.OmitPlugins.Children.OfType<CheckBox>().SingleOrDefault();
        Require(box?.Tag as string == "Cinema" && box.IsChecked == false, "Omit candidates " + Flows.AdviceText.Text);
        box!.IsChecked = true;
        Width = 1250; Height = 820;
        Flows.IndexView.ScrollToBottom();
        await capture("workflow-index-copy");
        var request = Flows.CopyRequest("精简-" + Guid.NewGuid().ToString("N")[..6]);
        Require(await page.Apply(request, "副本已创建"), "Slim " + page.LastMessage);
        Require(page.Item?.Name == request.Name && page.Item!.Active.Sources.Count == 2, "Wrong target");
        Require(page.CurrentCatalog.Workspaces.Single(x => x.Id == source.Id).Current == source.Current, "Source changed");
        Flows.Read(page);
        Require(Flows.Grid.Items.Count == 1 && Flows.IndexView.Visibility == Visibility.Collapsed, "Wrong scope");
        var pending = Flows.OpenIndex();
        page.SelectWorkspace(other.Id);
        await pending;
        Require(Flows.IndexView.Visibility == Visibility.Collapsed && Flows.Grid.Items.Count == 2, "Stale index after switch");
    }
}
#endif

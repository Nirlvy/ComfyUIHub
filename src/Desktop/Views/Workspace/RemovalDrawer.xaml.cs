using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace Hub;

public partial class RemovalDrawer : UserControl
{
    private MainWindow Main => (MainWindow)Window.GetWindow(this);
    private WorkspacePage Host => Main.WorkspaceView;
    private WorkspaceRequest? request;
    internal RemovalReview? Plan { get; private set; }
    private bool busy;
    public RemovalDrawer() => InitializeComponent();

    internal async Task Preview(string? file, string? plugin)
    {
        if (Host.Item is not { } item || busy || Host.Checking || Host.Running || Host.IsServing(item.Id)) return;
        busy = Host.Previewing = true;
        Plan = null;
        request = Host.ForCurrent("removal-review") with { Name = file, Component = plugin };
        Main.Shell.IsEnabled = false;
        Visibility = Visibility.Visible;
        Heading.Text = file != null ? "移出工作流" : "卸载插件";
        Target.Text = $"{item.Name}   /   {file ?? plugin}";
        Confirm.Content = file != null ? "移出并清理" : "卸载插件";
        Note.Text = "正在检查工作区的全部工作流、插件和 Python 包…";
        Kept.Text = KeepTitle.Text = "";
        Move.Visibility = file != null ? Visibility.Visible : Visibility.Collapsed;
        Back.IsEnabled = Move.IsEnabled = Confirm.IsEnabled = false;
        Changes.Visibility = Visibility.Collapsed;
        try
        {
            var inventory = await Ipc.Scan(item.Active.Path, CancellationToken.None);
            var scope = await Task.Run(() => WorkflowIndex.Read(item, CancellationToken.None).RemovalScope(item, inventory.Data));
            var result = await Ipc.Work(request with { Scope = scope }, _ => { });
            Plan = result.Result?.Removal ?? throw new InvalidDataException("没有收到清理预览。");
            if (Host.Item?.Current != item.Current) throw new InvalidDataException("请重新选择工作区。");
            Confirm.IsEnabled = Plan.Id.Length != 0;
            if (Confirm.IsEnabled)
            {
                Changes.Visibility = Visibility.Visible;
                Summary.Text = $"将卸载 {Plan.Plugins.Length} 个插件，移出 {Plan.Packages.Length} 个独立包";
                Details.Text = string.Join("、", Plan.Plugins) + (Plan.Packages.Length == 0 ? "" :
                    "\n\nPython 包  ·  " + string.Join("、", Plan.Packages));
            }
            KeepTitle.Text = Plan.Retained.Length == 0 ? "" : "保留及原因";
            Kept.Text = string.Join("\n", Plan.Retained);
            Note.Text = (file == null ? "" : "仅移出会把 JSON 放入「已移除的工作流」，保留全部依赖。\n") +
                (Confirm.IsEnabled ? "卸载前自动保存快照，可恢复原工作流和依赖。其他工作区和仓库文件不变。" :
                 file != null ? "没有可一起清理的插件。" : "当前不能卸载该插件，请查看保留原因。");
        }
        catch (Exception ex) { Note.Text = "暂不能清理依赖。" + ex.Message; }
        finally
        {
            busy = Host.Previewing = false;
            Back.IsEnabled = true;
            Move.IsEnabled = Host.Item?.Current == item.Current;
            (file == null ? Back : Move).Focus();
        }
    }

    internal async Task Commit()
    {
        if (!IsVisible || busy || !Confirm.IsEnabled || request == null || Plan == null || Plan.Id.Length == 0) return;
        busy = true;
        Back.IsEnabled = Move.IsEnabled = Confirm.IsEnabled = false;
        Note.Text = "正在保存快照并核对保留项…";
        bool done;
        try
        {
            done = await Host.Apply(request with { Action = "removal-apply", Review = Plan.Id },
                "已更新当前工作区。可从操作前快照恢复。");
        }
        finally { busy = false; Back.IsEnabled = true; }
        if (!done) { Note.Text = Host.LastMessage; return; }
        Close();
        if (request.Name != null) Main.Flows.Read(Host);
    }

    internal void Close()
    {
        if (busy) return;
        Confirm.IsEnabled = false;
        Visibility = Visibility.Collapsed;
        Main.Shell.IsEnabled = true;
    }

    private async void Perform(object sender, RoutedEventArgs e) => await Commit();
    private void Cancel(object sender, RoutedEventArgs e) => Close();
    private void MoveOnly(object sender, RoutedEventArgs e)
    {
        if (busy || request?.Name is not { } file || Host.Item?.Current != request.Expected) return;
        Close();
        Main.Flows.MoveOnly(file);
    }
}

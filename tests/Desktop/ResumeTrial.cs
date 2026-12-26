#if DEBUG
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace Hub;

// Manual WPF test session. No queue or prompt API. A tester supplies each action.
public partial class MainWindow
{
    private ButtonBase RecentButton(string name)
    {
        Home.UpdateLayout();
        return Descendants(Home.Recent).OfType<ButtonBase>()
            .Single(b => AutomationProperties.GetName(b) == $"查看需求 {name}");
    }

    private async Task CheckRecentInventory(string root, Func<string, Task> capture)
    {
        var space = WorkspaceView.Item!;
        Require(!Run.Active && !WorkspaceView.Running, "Use the idle home-review fixture");
        var folders = new WorkspaceFiles(root, space);
        string name = $"inventory-{Guid.NewGuid():N}.json";
        string file = Path.Combine(folders.Folder("workflows"), name);
        string script = Path.Combine(folders.Folder("plugins"), Path.ChangeExtension(name, ".py"));
        using (var output = File.Open(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            output.Write("""{"nodes":[{"id":1,"type":"HubInventoryProbe"},{"id":2,"type":"SaveImage","properties":{"cnr_id":"comfy-core"}}]}"""u8);
        bool HasBadge(string value)
        {
            var row = RecentButton(name).DataContext;
            return Descendants(Home.Recent).OfType<TextBlock>().Any(t => t.DataContext == row && t.Text == value);
        }
        try
        {
            GoTo(HomeNav);
            if (PluginsFor(space) == null) await Scan(space.Active.Path, false);
            for (int i = 0; active != null && i < 200; i++) await Task.Delay(50);
            Require(active == null && PluginsFor(space) != null, "Initial workspace inventory did not complete");
            await Home.Reading;
            Require(HasBadge("1 项待核对"), "Undeclared node missing from the recent row");
            // The scanner reads literal declarations without importing or starting the service.
            using (var output = File.Open(script, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                output.Write("""NODE_CLASS_MAPPINGS = {"HubInventoryProbe": None}"""u8);
            try
            {
                await Scan(space.Active.Path, false);
                await Home.Reading;
                Require(HasBadge("2 个节点"), "Recent row did not refresh after workspace inventory");
                await capture("home-inventory");
                var button = RecentButton(name);
                Home.ReloadRecent();
                await Home.Reading;
                Require(ReferenceEquals(button, RecentButton(name)) && button.IsLoaded,
                    "A refresh with identical rows replaced the active recent button");
                button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
                await Flows.Checking;
                Require(Flows.TestFileName == name && Flows.Report is { Total: 2, Findings.Length: 0, Available: 0 },
                    "Recent row and offline workflow report disagree");
            }
            finally { File.Delete(script); }
        }
        finally { File.Delete(file); }
        GoTo(HomeNav);
        await Scan(space.Active.Path, false);
    }

    private async Task CheckMovedRecent(string root, Func<string, Task> capture)
    {
        var page = WorkspaceView;
        var space = page.CurrentCatalog.Workspaces.Single(w => w.Name == "日常创作");
        Require(!Run.Active && !page.Running, "Use the idle home-review fixture");
        page.SelectWorkspace(space.Id);
        Home.StatusFilter.SelectedIndex = 0;
        var previous = page.Recents.ViewedIn(space.Id);
        string name = $"moved-{Guid.NewGuid():N}.json";
        string file = Path.Combine(new WorkspaceFiles(root, space).Folder("workflows"), name);
        using (var stream = File.Open(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            stream.Write("""{"nodes":[{"id":1,"type":"SaveImage"}]}"""u8);
        ButtonBase button;
        try
        {
            GoTo(HomeNav);
            await Home.Reading;
            button = RecentButton(name);
        }
        finally { File.Delete(file); }
        // The displayed row is stale. A different file must not silently become the install target.
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
        await Flows.Checking;
        Require(current == WorkflowNav && Flows.Grid.Items.Count > 0 && Flows.Grid.SelectedItem == null &&
            Flows.Report == null && (Flows.EmptyTitle.Text.Contains("移走") || Flows.EmptyTitle.Text.Contains("改名")) &&
            page.Recents.ViewedIn(space.Id) == previous, "Missing recent item redirected to another workflow");
        await capture("home-moved-recent");
        Flows.Grid.SelectedIndex = 0;
        await Flows.Checking;
        Require(Flows.Report != null && page.Recents.ViewedIn(space.Id)?.RelativePath == Flows.TestFileName,
            "Explicit selection did not open the remaining workflow");
    }

    private async Task ResumeTrial(string mode, Func<string, Task> capture)
    {
        var root = Path.GetFullPath(Path.Combine("build/checks", mode));
        var page = WorkspaceView;
        Width = 940; Height = 620;
        await LoadLibrary(root);
        await page.Detection;
        bool installer = mode.StartsWith("install-");
        Require((installer || page.CurrentCatalog.Workspaces.Length == 2) &&
            page.CurrentCatalog.Groups.All(g => g.Device == "cpu") &&
            page.CurrentCatalog.Workspaces.All(w => w.Active.Sources.Count == 1 ||
                (mode == "install-test" && w.Active.Sources.Keys.ToHashSet().SetEquals(
                    ["ComfyUI", "ComfyUI-GGUF", "ComfyUI-Custom-Scripts"]))),
            "Use prepare_experience.py with the CPU fixture");
        string command = Path.Combine(root, "window.in");
        string response = Path.Combine(root, "window.out");
        string url = "";
        Run.OpenExternal = target => url = target;
        async Task RenderStep(string detail = "")
        {
            await Home.Reading;
            string shot = mode + "-" + DateTime.Now.ToString("HHmmssfff");
            await capture(shot);
            File.WriteAllText(response + ".tmp", $"{shot}\n{page.Item?.Name} {Run.Phase}\n{url}\n{detail}");
            File.Move(response + ".tmp", response, true);
        }
        static string Label(ButtonBase b) => b.Content is TextBlock t ? t.Text : b.Content?.ToString() ?? "";
        await RenderStep();
        var last = DateTime.UtcNow;
        try
        {
            while ((DateTime.UtcNow - last).TotalMinutes < 35)
            {
                if (!File.Exists(command)) { await Task.Delay(160); continue; }
                last = DateTime.UtcNow;
                var input = File.ReadAllText(command).Trim();
                File.Delete(command);
                string message = "";
                if (input == "exit") break;
                if (installer && input is not ("exit" or "wide" or "narrow" or "screen" or "home"))
                {
                    message = await InstallStep(input);
                    await RenderStep(message);
                    continue;
                }
                switch (input)
                {
                    case "wide": Width = 1250; Height = 820; break;
                    case "narrow": Width = 940; Height = 620; break;
                    case "home": GoTo(HomeNav); Home.HomeScroll.ScrollToHome(); break;
                    case "down": Home.HomeScroll.PageDown(); break;
                    case "up": Home.HomeScroll.PageUp(); break;
                    case "running": Home.StatusFilter.SelectedIndex = 1; break;
                    case "all": Home.StatusFilter.SelectedIndex = 0; break;
                    case "recent-inventory" when mode == "home-review":
                        await CheckRecentInventory(root, capture);
                        message = "PASS recent inventory";
                        break;
                    case "moved-recent" when mode == "home-review":
                        await CheckMovedRecent(root, capture);
                        message = "PASS moved recent";
                        break;
                    case "stop": await Run.StopService(); url = ""; break;
                    case "screen": break;
                    case "start":
                        // Explicit tester action in lieu of a modal confirmation. Keep auto-open off.
                        if (Run.Active || page.Item == null || page.ActiveRuntime == null) break;
                        ShowLog();
                        var session = Run.Start(page, page.Item, page.ActiveRuntime, new LaunchProfile("本机离线", Offline: true),
                            page.Settings.Saved with { Browser = false, Port = 0 });
                        while (Run.Active && !Run.Ready && !session.IsCompleted) await Task.Delay(200);
                        break;
                    default:
                        var parts = input.Split('|', 2);
                        var visible = Descendants(this).OfType<ButtonBase>().Where(b => b.IsVisible && b.IsEnabled).ToList();
                        int index = parts.Length > 1 && int.TryParse(parts[1], out var i) ? i - 1 : 0;
                        var button = visible.Where(b => Label(b) == parts[0]).ElementAtOrDefault(index);
                        if (button == null || parts[0] is not ("查看需求" or "刷新" or "日常创作" or "离线测试" or "打开 ComfyUI" or "打开浏览器" or "返回首页"))
                        { message = string.Join(" / ", visible.Select(Label).Where(x => x.Length is > 0 and < 19)); break; }
                        button.BringIntoView();
                        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
                        if (current == WorkflowNav) await Flows.Checking;
                        if (parts[0].StartsWith("打开")) await Task.Delay(500);
                        break;
                }
                await RenderStep(message);
            }
        }
        finally
        {
            while (page.Running || page.WaitingForCache) await Task.Delay(100);
            if (Run.Active) await Run.StopService();
            page.RememberWorkspace();
        }
    }
}
#endif

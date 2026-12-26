#if DEBUG
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace Hub;

// Manual WPF test session. No queue or prompt API. A tester supplies each action.
public partial class MainWindow
{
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

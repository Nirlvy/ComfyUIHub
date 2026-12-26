#if DEBUG
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Windows;

namespace Hub;

public partial class RunPanel
{
    internal async Task<bool> RejectsForeignListener(int port) =>
        (await LocalService.Probe(port, child!, arguments, CancellationToken.None))?.Conflict != null;
}

public partial class MainWindow
{
    private async Task LocalExperienceSmoke(Func<string, Task> capture, bool useBrowser)
    {
        string root = Path.GetFullPath("build/checks/local-experience");
        Require(File.Exists(Path.Combine(root, "ComfyUI-HubData/catalog.sqlite")), "Run prepare_experience.py first");
        var page = WorkspaceView;
        await LoadLibrary(root);
        await page.Detection;
        var spaces = page.CurrentCatalog.Workspaces;
        Require(spaces.Length == 2 && spaces.All(x => x.Active.Sources.Count == 1), "Unexpected test library");
        var space = spaces[0];
        page.SelectWorkspace(space.Id);
        GoTo(HomeNav);
        var group = page.ActiveRuntime!;
        var profile = new LaunchProfile("本机离线", Gpu: "1", Offline: true);
        var config = page.Settings.Saved with { Browser = true, Port = 0, Proxy = "SECRET" };
        int opens = 0;
        string? dispatched = null;
        Run.OpenExternal = url => { opens++; dispatched = url; };
        using var browser = useBrowser ? new Process { StartInfo = new ProcessStartInfo("node")
        {
            ArgumentList = { Path.GetFullPath("tests/local_browser.cjs") },
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true
        }} : null;
        async Task CheckPage(string action, string address)
        {
            if (browser == null) return;
            await browser.StandardInput.WriteLineAsync($"{action} {address}");
            string? reply = await browser.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(45));
            Require(reply == "ready " + action, $"Browser {action} failed: {reply}");
        }
        var files = new WorkspaceFiles(root, space, preview: true);
        var info = files.Launch(group, 0, false, profile);
        Require(info.ArgumentList.Contains("--cpu") && !info.ArgumentList.Contains("--cuda-device"), "Wrong CPU mode");
        info.ArgumentList.Add("--secret"); info.ArgumentList.Add("SECRET");
        Require(!LaunchDiagnostics.Command(info).Contains("SECRET") && !LaunchDiagnostics.Command(info).Contains(root), "Private command");
        using var wrong = JsonDocument.Parse("""{"system":{"argv":["main.py","--cpu"]},"devices":[{"type":"cuda"}]}""");
        Require(LocalService.ReadStats(wrong.RootElement, ["main.py","--cpu"])?.Conflict != null, "CUDA fallback");
        Require(LocalService.ReadStats(wrong.RootElement, ["main.py"]) == null, "Wrong argv");
        Width = 940; Height = 620;
        Home.StatusFilter.SelectedIndex = 1;
        Require(Home.Cards.Items.Count == 0 && Home.NoService.IsVisible, "Running filter before launch");
        Home.StatusFilter.SelectedIndex = 0;
        Home.CommandPane.IsExpanded = true;
        Require(Home.PreviewLine.Text.Contains("--cpu") && !Home.PreviewLine.Text.Contains(root), "Preview");
        await capture("local-home-narrow");
        Home.CommandPane.IsExpanded = false;
        Require(Home.Cards.Items.Count == 2 && Home.StatusFilter.Focus(), "Home keyboard");
        using var busy = new TcpListener(IPAddress.Loopback, 0);
        busy.Start();
        int occupied = ((IPEndPoint)busy.LocalEndpoint).Port;
        Require(LocalService.Listener(occupied) == Environment.ProcessId, "IPv4 listener ownership");
        using var self = Process.GetCurrentProcess();
        Require(!LocalService.BelongsTo(0, self), "Unowned listener accepted");
        Task Launch(Preferences preferences)
        {
            page.SelectWorkspace(space.Id);
            return Run.Start(page, page.Item!, page.ActiveRuntime!, profile, preferences);
        }
        async Task Ready(Task run)
        {
            var start = Stopwatch.StartNew();
            while (start.Elapsed.TotalSeconds < 130 && !run.IsCompleted && !Run.Ready) await Task.Delay(200);
            Require(Run.Ready && Run.ActualDevice == "CPU" && Run.Phase == "服务可用",
                "CPU service not ready " + Run.Output.Text[^Math.Min(1100,Run.Output.Text.Length)..]);
        }
        browser?.Start();
        try
        {
            await Launch(config with { Port = occupied });
            Require(!Run.Active && !Run.Ready && Run.Failure.Contains("端口") && opens == 0, "Occupied port");
            Require(Home.Cards.Items.OfType<HomePage.WorkspaceCard>().First().Action == "查看原因", "Failure card");
            await capture("local-port-error");
            var first = Launch(config);
            long attempt = Run.Generation;
            Require(ReferenceEquals(first, Launch(config)) && Run.Generation == attempt, "Concurrent launches");
            Require(Run.CanCancel && !Run.Ready && !Run.Browser.IsEnabled, "Process shown ready");
            await Ready(first);
            for (int i = 0; i < 50 && opens == 0; i++) await Task.Delay(100);
            Require(opens == 1 && Run.ActualCommand.Contains("--cpu") &&
                !Run.Diagnostic.Contains("SECRET") && !Run.Diagnostic.Contains(root), "Launch diagnostics or browser");
            var args = files.Launch(group, new Uri(Run.Address).Port, false, profile);
            Require(LaunchDiagnostics.Command(args) == Run.ActualCommand, "Preview and launch differ");
            string firstAddress = Run.Address;
            Require(dispatched == firstAddress, "Dispatched stale address");
            await CheckPage("open", dispatched!);
            int firstPort = new Uri(firstAddress).Port;
            Require(await Run.RejectsForeignListener(occupied), "Unrelated process accepted as service owner");
            page.SelectWorkspace(spaces[1].Id);
            Home.StatusFilter.SelectedIndex = 1;
            Require(!Home.LaunchPane.IsVisible, "Running filter mixed another workspace's settings");
            Require(Home.Cards.Items.Count == 1 && ((HomePage.WorkspaceCard)Home.Cards.Items[0]).Space.Id == space.Id,
                "Wrong service after switching");
            Width = 1250; Height = 820;
            await capture("local-home-running");
            ShowLog();
            ((System.Windows.Controls.Expander)Run.Command.Parent).IsExpanded = true;
            await capture("local-run-command");
            await Run.StopService();
            await first;
            Require(!Run.Active && !Run.Ready && Home.Cards.Items.Count == 0, "Stale running state");
            Require(LocalService.Listener(firstPort) == 0, "Listener survived stop");
            var next = Launch(config);
            Require(!Run.IsCurrent(attempt) && !Run.Ready, "Previous attempt not invalidated");
            await Ready(next);
            Require(opens == 1 && Run.Address == firstAddress && Run.Reconnect.Contains("Ctrl+R"), "Duplicate tab or changed port");
            await CheckPage("reload", Run.Address);
            Width = 940; Height = 620;
            await capture("local-run-reconnect");
            await Run.StopService();
            await next;
            using var stolen = new TcpListener(IPAddress.Loopback, firstPort);
            stolen.Start();
            var fallback = Launch(config);
            await Ready(fallback);
            int newPort = new Uri(Run.Address).Port;
            Require(newPort != firstPort && Run.Reconnect.Contains("变更") && Run.ActualCommand.Contains($"--port {newPort} ")
                && opens == 1 && LocalService.Listener(firstPort) == Environment.ProcessId, "Port fallback misdirected");
            await CheckPage("replace", Run.Address);
            await Run.StopService();
            await fallback;
            Require(LocalService.Listener(newPort) == 0, "Replacement service survived");
            var cancelled = Launch(config);
            await Run.StopService();
            await cancelled;
            Require(!Run.Active && Run.Phase == "已停止" && Run.ActualCommand == "" && opens == 1, "Cancelled launch started");
        }
        finally
        {
            if (Run.Active) await Run.StopService();
            if (browser != null)
            {
                browser.StandardInput.Close();
                try { await browser.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
                catch (TimeoutException) { browser.Kill(entireProcessTree: true); throw; }
                Require(browser.ExitCode == 0, "Browser runner exited abnormally");
            }
        }
    }
}
#endif

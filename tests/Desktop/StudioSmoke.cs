using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Windows;

namespace Hub;

public partial class MainWindow
{
    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private async Task StudioSmoke(Func<string, Task> capture)
    {
        var page = WorkspaceView;
        Require(page.Library == Path.GetFullPath("build/checks/工作区验收"), "Requires dedicated workspace");
        var sample = page.CurrentCatalog.Workspaces.First(x => x.Name.StartsWith("GGUF 试用 "));
        var control = page.CurrentCatalog.Workspaces[1];
        page.SelectWorkspace(sample.Id);
        Require(page.ActiveRuntime!.Device == "cpu", "CPU fixture expected");
        var files = new WorkspaceFiles(page.Library, sample);
        var other = new WorkspaceFiles(page.Library, control);
        var temp = Directory.CreateTempSubdirectory("Hub模型验证");
        var model = Guid.NewGuid().ToString("N") + ".safetensors";
        var extra = "extra-" + model;
        var standard = "default-" + model;
        var baseModel = Path.Combine(files.Folder("models"), "checkpoints", standard);
        var config = Path.Combine(page.Library, "HubSettings.json");
        var prior = File.Exists(config) ? File.ReadAllBytes(config) : null;
        string? copied = null;
        try
        {
            string external = temp.CreateSubdirectory("已有模型").FullName;
            string direct = temp.CreateSubdirectory("单个目录").FullName;
            Directory.CreateDirectory(Path.Combine(external, "checkpoints"));
            File.WriteAllText(Path.Combine(external, "checkpoints", model), "marker only");
            File.WriteAllText(Path.Combine(direct, extra), "marker only");
            File.WriteAllText(baseModel, "marker only");
            Require(files.Folder("input") != other.Folder("input") && files.Folder("output") != other.Folder("output"), "I/O not isolated");
            Require(files.Folder("workflows") != other.Folder("workflows"), "workflows not isolated");
            var api = Path.Combine(temp.FullName, "工作流.json");
            File.WriteAllText(api, """{"1":{"class_type":"EmptyLatentImage","inputs":{}}}""");
            copied = WorkflowPanel.CopyJson(api, files.Folder("workflows"));
            Require(File.Exists(copied) && !File.Exists(Path.Combine(other.Folder("workflows"), "工作流.json")), "workflow leaked");
            try { WorkflowPanel.CopyJson(api, files.Folder("workflows")); throw new InvalidOperationException("overwritten"); }
            catch (IOException ex) when (ex.Message.Contains("同名")) { }
            File.WriteAllText(api, """{"bad":true}""");
            try { WorkflowPanel.CopyJson(api, files.Folder("workflows")); throw new InvalidOperationException("unrecognized content"); }
            catch (InvalidDataException) { }

            using (var test = new TcpListener(IPAddress.Loopback, 0))
            {
                test.Start();
                try { RunPanel.PickPort(((IPEndPoint)test.LocalEndpoint).Port); throw new InvalidOperationException("occupied port"); }
                catch (IOException ex) when (ex.Message.Contains("端口")) { }
            }

            GoTo(SettingsNav);
            var ui = page.Settings;
            ui.Paths.Items.Clear();
            ui.Paths.Items.Add(new ModelDirectory(external, "*"));
            ui.Paths.Items.Add(new ModelDirectory(direct, "checkpoints"));
            ui.Profiles.SelectedIndex = 0;
            ui.Browser.IsChecked = false;
            ui.Offline.IsChecked = true;
            ui.Attention.SelectedValue = "--use-sage-attention";
            Require(ui.AttentionState.Text.Contains("GPU"), "CPU should reject SageAttention");
            ui.Attention.SelectedValue = "--use-pytorch-cross-attention";
            ui.Pypi.Text = "https://mirror.invalid/pypi/web";
            ui.TorchSources.Text = "https://packages.invalid/whl";
            ui.Port.Text = "0";
            ui.Save(this, new RoutedEventArgs());
            ui.Load(page.Library);
            Require(ui.Saved.Models?.Length == 2 && !ui.Saved.Browser && ui.Saved.Options[0].Offline &&
                ui.Saved.PypiMirrors?.Single() == "https://mirror.invalid/pypi/web" &&
                ui.Saved.TorchMirrors?.Single() == "https://packages.invalid/whl", "Settings round trip " + ui.Feedback.Text);
            GoTo(WorkflowNav);
            await capture("workflow-import");
            ShowLog();
            var run = Run.Start(page, sample, page.ActiveRuntime!, ui.Saved.Options[0], ui.Saved);
            await capture("log-start");
            var deadline = DateTime.UtcNow.AddMinutes(4);
            while (!run.IsCompleted && !Run.Ready && DateTime.UtcNow < deadline) await Task.Delay(300);
            await capture("log-live");
            Require(Run.Ready && Run.WorkspaceId == sample.Id, "Run failed " + Run.Output.Text[^Math.Min(1400, Run.Output.Text.Length)..]);
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(15) };
            var list = JsonSerializer.Deserialize<string[]>(await http.GetStringAsync(Run.Address + "/models/checkpoints"))!;
            Require(list.Contains(model) && list.Contains(extra) && list.Contains(standard), "missing model mapping " + string.Join(',', list));
            var stats = await http.GetStringAsync(Run.Address + "/system_stats");
            Require(stats.Contains("--offline") && stats.Contains("--use-pytorch-cross-attention") && stats.Contains("--cpu"), "Missing profile");
            Require((await http.GetStringAsync(Run.Address + "/object_info")).Contains("UnetLoaderGGUF"), "Missing GGUF nodes");
            Require(!await page.Apply(page.ForCurrent("snapshot") with { Name = "blocked" }, "unexpected"), "live update guard");
            try
            {
                await Ipc.Work(new(page.Library, "snapshot", Name: "blocked", Workspace: sample.Id, Expected: sample.Current));
                throw new InvalidOperationException("Manager bypassed the live workspace guard");
            }
            catch (InvalidDataException ex) when (ex.Message.Contains("正在运行")) { }
            GoTo(WorkNav);
            page.SelectWorkspace(control.Id);
            Require(Run.WorkspaceId == sample.Id && page.Item!.Id == control.Id && Run.Ready, "Log ownership lost on switch");
            ShowLog();
            Width = MinWidth;
            Height = MinHeight;
            await capture("log-small");
            Require(Run.Output.Text.Contains("服务可用") && !Run.Output.Text.Contains('\u001b'), "Running output missing or contains terminal escapes");
            Run.Filter.Text = "ComfyUI";
            Require(Run.Output.Text.Contains("ComfyUI") && !Run.Output.Text.Contains("服务可用"), "Log search");
            Run.Filter.Clear();
            await Run.StopService();
            await run;
            Require(!Run.Active && Run.Phase == "已停止" &&
                Directory.GetFiles(files.Folder("logs"), "*.log").Any(p => File.ReadAllText(p).Contains("已停止")), "Stop or log retention");
            await capture("log-stopped");
        }
        finally
        {
            if (Run.Active) await Run.StopService();
            if (copied != null) File.Delete(copied);
            File.Delete(baseModel);
            if (prior == null) File.Delete(config); else File.WriteAllBytes(config, prior);
            temp.Delete(true);
        }
    }
}

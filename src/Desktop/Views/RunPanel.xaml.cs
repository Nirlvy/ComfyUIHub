using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Hub;

public partial class RunPanel : UserControl
{
    private static readonly HttpClient Local = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(2), MaxResponseContentBufferSize = 4 * 1024 * 1024 };
    private Process? child;
    private readonly Stopwatch watch = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly ConcurrentQueue<string> pending = new();
    private readonly Queue<string> recent = new();
    private string transient = "";
    private StreamWriter? log;
    private string directory = "", address = "";
    private bool requested, stopping, ready;
    private long generation;
    private int boundPort;
    private readonly Dictionary<string, int> opened = [];
    private string[] arguments = [];
    internal string ActualDevice { get; private set; } = "未确认";
    internal string Failure { get; private set; } = "";
    internal string ActualCommand { get; private set; } = "";
    internal string Reconnect { get; private set; } = "";
    internal bool Matches(WorkspaceItem w) => item?.Id == w.Id && item.Current == w.Current;
    internal bool CanCancel => Active && !ready && !requested;
    internal bool IsCurrent(long attempt) => generation == attempt && Active && !requested;
    internal long Generation => generation;
    internal Action<string> OpenExternal { get; set; } = url => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    internal string Diagnostic => $"状态 {Phase}\n选择 {(runtime == null ? "未确认" : LaunchDiagnostics.Selection(runtime))}    服务报告 {ActualDevice}\n" +
        (ActualCommand.Length == 0 ? "尚未创建进程" : ActualCommand) +
        (Failure.Length == 0 ? "" : "\n" + Failure);
    private Task completion = Task.CompletedTask;
    private WorkspacePage? host;
    private WorkspaceItem? item;
    private RuntimeGroup? runtime;
    internal event Action? Updated;
    internal bool Active { get; private set; }
    internal string? WorkspaceId => item?.Id;
    internal bool HasSession => item != null;
    internal string DisplayName => item?.Name ?? "";
    internal string Phase { get; private set; } = "";
    internal bool Owns(string id) => Active && item?.Id == id;
    internal string Address => address;
    internal bool Ready => ready;
    internal Uri? NodesFor(WorkspaceItem workspace) =>
        ready && Owns(workspace.Id) && item?.Current == workspace.Current && child is { HasExited: false }
            ? new Uri(address + "/object_info") : null;

    public RunPanel()
    {
        InitializeComponent();
        System.Windows.Input.CommandManager.AddPreviewExecutedHandler(Output, (_, e) =>
        {
            if (e.Command != System.Windows.Input.ApplicationCommands.Copy) return;
            e.Handled = true;
            Copy(this, new());
        });
        timer.Tick += (_, _) => Flush();
        Filter.TextChanged += (_, _) => Redraw();
        Level.SelectionChanged += (_, _) => Redraw();
    }

    private void State(string phase)
    {
        Phase = phase;
        Indicator.Text = phase + (address.Length > 0 ? "    ·    " + address : "");
        StopButton.IsEnabled = Active && !requested && !stopping;
        StopButton.Content = ready ? "停止" : "取消启动";
        Browser.IsEnabled = ready;
        Restart.IsEnabled = !stopping && (!Active || ready);
        Evidence.Text = $"工作区选择 {LaunchDiagnostics.Selection(runtime!)}    ·    服务报告 {ActualDevice}";
        Command.Text = ActualCommand.Length == 0 ? "尚未创建进程" : ActualCommand;
        Guidance.Text = Failure.Length > 0 ? Failure : Reconnect;
        Guidance.Visibility = Guidance.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Append(phase);
        Flush();
        Updated?.Invoke();
    }

    [GeneratedRegex(@"\x1b\[[0-?]*[ -/]*[@-~]")]
    private static partial Regex TerminalEscapes();

    private void Append(string line) =>
        pending.Enqueue($"[{DateTime.Now:HH:mm:ss}] {TerminalEscapes().Replace(line, "")}");

    private void Flush()
    {
        Elapsed.Text = watch.Elapsed.ToString(@"hh\:mm\:ss");
        string progress = Volatile.Read(ref transient);
        LiveProgress.Text = progress;
        LiveProgress.Visibility = progress.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (pending.IsEmpty) return;
        var appended = new StringBuilder();
        int dropped = 0;
        double offset = Output.VerticalOffset;
        int start = Output.SelectionStart, count = Output.SelectionLength;
        while (pending.TryDequeue(out string? line))
        {
            if (recent.Count >= 2000)
            {
                string expired = recent.Dequeue();
                if (ShowLine(expired)) dropped += expired.Length + Environment.NewLine.Length;
            }
            recent.Enqueue(line);
            if (ShowLine(line)) appended.AppendLine(line);
            if (log != null)
                try { log.WriteLine(line); }
                catch (IOException ex) { Foot.Text = "磁盘日志写入失败。" + ex.Message; CloseLog(); }
        }
        if (dropped > 0 && dropped > Output.Text.Length)
        {
            Redraw();
            return;
        }
        if (dropped > 0)
        {
            Output.Select(0, dropped);
            Output.SelectedText = "";
        }
        if (appended.Length != 0) Output.AppendText(appended.ToString());
        if (dropped > 0 || count > 0)
            Output.Select(Math.Max(0, start - dropped), Math.Clamp(start + count - dropped, 0, count));
        if (Follow.IsChecked == true && count == 0) Output.ScrollToEnd();
        else Output.ScrollToVerticalOffset(offset);
    }

    private void CloseLog()
    {
        try { log?.Dispose(); }
        catch (IOException ex) { Foot.Text = ex.Message; }
        log = null;
    }

    private bool ShowLine(string line)
    {
        bool Match(string line, string key) => line.Contains(key, StringComparison.OrdinalIgnoreCase);
        return Match(line, Filter.Text) && Level.SelectedIndex switch
        {
            1 => new[] { "error", "warning", "failed", "exception", "失败", "异常" }.Any(s => Match(line, s)),
            2 => Match(line, "custom_nodes") || Match(line, "import ") || Match(line, "插件"),
            _ => true
        };
    }

    private void Redraw()
    {
        if (Output != null)
        {
            double offset = Output.VerticalOffset;
            int start = Output.SelectionStart, count = Output.SelectionLength;
            Output.Text = string.Concat(recent.Where(ShowLine).Select(s => s + Environment.NewLine));
            if (count > 0 && start + count <= Output.Text.Length) Output.Select(start, count);
            if (Follow.IsChecked == true && count == 0) Output.ScrollToEnd();
            else Output.ScrollToVerticalOffset(offset);
        }
    }

    internal static int PickPort(int desired)
    {
        using var listener = new TcpListener(IPAddress.Loopback, desired);
        listener.ExclusiveAddressUse = true;
        try { listener.Start(); }
        catch (SocketException ex) { throw new IOException($"本机端口 {desired} 无法使用。请在通用设置中改成 0 或换一个端口。", ex); }
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    internal Task Start(WorkspacePage page, WorkspaceItem workspace, RuntimeGroup group, LaunchProfile selected, Preferences settings)
    {
        if (Active || stopping) return completion;
        host = page;
        item = workspace;
        runtime = group;
        completion = RunAsync(page, workspace, group, selected, settings);
        return completion;
    }

    private async Task RunAsync(WorkspacePage page, WorkspaceItem workspace, RuntimeGroup group, LaunchProfile selected, Preferences settings)
    {
        Active = true;
        long attempt = ++generation;
        ActualCommand = Failure = Reconnect = "";
        ActualDevice = "未确认";
        arguments = [];
        boundPort = 0;
        ready = requested = false;
        address = directory = "";
        recent.Clear();
        Output.Clear();
        Volatile.Write(ref transient, "");
        Filter.Clear();
        Level.SelectedIndex = 0;
        Follow.IsChecked = true;
        Title.Text = workspace.Name + "   ·   ComfyUI " + group.Core;
        Subtitle.Text = $"Python {group.Python}   ·   PyTorch {group.Torch}   ·   {selected.Name}   ·   注意力 {LaunchProfile.AttentionOptions[selected.Attention]}";
        watch.Restart();
        timer.Start();
        FileStream? lease = null;
        string status = "未启动";
        Task pumps = Task.CompletedTask;
        string help = "请检查工作区路径和写入权限，再重试。";
        using var probes = new CancellationTokenSource();
        try
        {
            var files = new WorkspaceFiles(page.Library, workspace);
            directory = files.Folder("logs");
            string file = Path.Combine(directory, DateTime.Now.ToString("yyyy-MM-dd_HHmmss_fff") + ".log");
            log = new StreamWriter(File.Open(file, FileMode.CreateNew, FileAccess.Write, FileShare.Read), new UTF8Encoding(false)) { AutoFlush = true };
            Foot.Text = "显示最近 2000 行    ·    " + Path.GetFileName(file) + "    ·    分享前请检查路径和隐私信息";
            Append(Title.Text + "    " + Subtitle.Text);
            State("正在检查工作区");
            help = "请核对当前工作区和运行环境，关闭占用此工作区的其他实例后重试。";
            if (page.Item?.Current != workspace.Current || page.Item.Id != workspace.Id || group.Id != workspace.Active.Group)
                throw new InvalidOperationException("工作区版本已变化，请从首页重新启动。");
            string guard = Path.Combine(page.Library, "ComfyUI-HubData", "active-" + workspace.Id + ".lock");
            try { lease = AcquireLease(guard); }
            catch (IOException ex) { throw new IOException("工作区正由其他实例使用，请先停止对应服务。", ex); }
            help = "工作区核验未通过。请到工作区概览验证运行环境，检查缺失文件或从快照另建。";
            if (!await page.Apply(page.ForCurrent("verify"), "工作区验证通过"))
                throw new InvalidOperationException(page.State.Text);
            if (!IsCurrent(attempt)) return;
            if (page.Item?.Id != workspace.Id || page.Item.Current != workspace.Current)
                throw new InvalidOperationException("核验期间工作区已切换，请重新启动。");
            Append("已核验解释器、PyTorch 加载路径、包版本与工作区文件。");
            help = $"端口 {settings.Port} 无法绑定。请在通用设置中改成 0 或选择空闲端口。";
            int previous = opened.GetValueOrDefault(workspace.Id);
            int port;
            try { port = PickPort(settings.Port == 0 ? previous : settings.Port); }
            catch (IOException) when (settings.Port == 0 && previous != 0) { port = PickPort(0); }
            boundPort = port;
            address = $"http://127.0.0.1:{port}";
            help = "未能生成命令。请检查通用设置中的模型目录、预设及注意力后端。";
            var info = files.Launch(group, port, false, selected, settings.Models);
            info.RedirectStandardOutput = info.RedirectStandardError = true;
            info.StandardOutputEncoding = info.StandardErrorEncoding = Encoding.UTF8;
            help = "解释器未能启动。请确认工作区文件完整，查看运行日志后重试。";
            child = Process.Start(info) ?? throw new IOException("无法创建 ComfyUI 进程。");
            ActualCommand = LaunchDiagnostics.Command(info);
            arguments = info.ArgumentList.SkipWhile(a => a != "main.py").ToArray();
            Append("启动参数   " + ActualCommand);
            pumps = Task.WhenAll(Pump(child.StandardOutput, attempt), Pump(child.StandardError, attempt));
            State("正在启动");
            var exit = child.WaitForExitAsync();
            var waiting = Stopwatch.StartNew();
            bool announced = false;
            help = "服务未能通过就绪检查。请核对设备、端口及日志中的首条错误，再重启。";
            while (!exit.IsCompleted && !requested)
            {
                await Task.WhenAny(exit, Task.Delay(ready ? 3000 : 500));
                if (exit.IsCompleted || !IsCurrent(attempt)) break;
                ServiceEvidence? evidence = null;
                try
                {
                    evidence = await LocalService.Probe(port, child, arguments, probes.Token);
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException) { }
                if (!IsCurrent(attempt) || child.HasExited) break;
                if (evidence?.Conflict is { } conflict)
                {
                    ActualDevice = evidence.Device;
                    help = conflict;
                    throw new InvalidOperationException(conflict);
                }
                if (evidence == null)
                {
                    if (ready || waiting.Elapsed.TotalSeconds >= 90 && Failure == "")
                    {
                        ready = false;
                        ActualDevice = "未确认";
                        Failure = "尚未确认网页与设备。正在重试，可查看日志或停止后核对端口。";
                        State("等待服务响应");
                    }
                    continue;
                }
                if (!ready || ActualDevice != evidence.Device)
                {
                    ActualDevice = evidence.Device;
                    Failure = "";
                    Reconnect = !opened.TryGetValue(workspace.Id, out int old) ? "" : old == port
                        ? "服务已恢复。请在原浏览器标签按 Ctrl+R 刷新，或手动重新打开。"
                        : "原端口不可用，地址已变更。请用当前地址替换原标签地址，或手动重新打开。";
                    ready = true;
                    State("服务可用");
                    if (!announced && settings.Browser && previous == 0) OpenBrowser(this, new());
                    announced = true;
                }
            }
            await exit;
            status = requested || announced && child.ExitCode == 0 ? "已停止" : $"异常退出（代码 {child.ExitCode}）";
            if (status != "已停止") Failure = help;
        }
        catch (Exception ex)
        {
            status = "启动失败";
            Failure = help;
            Append(ex.Message);
        }
        finally
        {
            probes.Cancel();
            if (child != null)
            {
                if (!child.HasExited) Ipc.Stop(child);
                try { await pumps; }
                catch (IOException ex) { Append("日志读取中断。" + ex.Message); }
                child.Dispose();
                child = null;
            }
            lease?.Dispose();
            Active = ready = false;
            Reconnect = "";
            if (requested) { status = "已停止"; Failure = ""; }
            timer.Stop();
            watch.Stop();
            State(status);
            CloseLog();
        }
    }

    internal static FileStream AcquireLease(string path)
    {
        var entry = new FileInfo(path);
        if (entry.LinkTarget != null || (entry.Exists && entry.Attributes.HasFlag(FileAttributes.ReparsePoint)))
            throw new InvalidDataException("工作区锁文件包含链接，请核对目录。");
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
    }

    private Task Pump(StreamReader stream, long attempt) =>
        ReadTerminal(stream, line =>
        {
            if (line.Contains("custom_nodes", StringComparison.OrdinalIgnoreCase) && !ready)
                _ = Dispatcher.InvokeAsync(() => { if (IsCurrent(attempt) && Phase == "正在启动") State("正在加载插件"); });
            Append(line);
        }, text => Volatile.Write(ref transient, TerminalEscapes().Replace(text, "")));

    // A terminal carriage return rewrites one line. Retain the final progress value and normal CRLFs.
    internal static async Task ReadTerminal(TextReader stream, Action<string> output, Action<string> progress)
    {
        char[] buffer = new char[4096];
        var line = new StringBuilder();
        bool returned = false;
        int count;
        while ((count = await stream.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) != 0)
        {
            for (int i = 0; i < count; i++)
            {
                char ch = buffer[i];
                if (ch == '\n')
                {
                    output(line.ToString());
                    line.Clear();
                    returned = false;
                    progress("");
                    continue;
                }
                if (returned && ch != '\r') line.Clear();
                returned = ch == '\r';
                if (!returned) line.Append(ch);
                if (line.Length >= 32768) { output(line.ToString()); line.Clear(); }
            }
            if (line.Length > 0) progress(line.ToString());
        }
        if (line.Length > 0) output(line.ToString());
        progress("");
    }

    internal async Task<bool> StopWithConfirmation(string action)
    {
        if (!Active) return true;
        if (stopping) return false;
        long attempt = generation;
        if (!ready && child == null) { await StopService(); return !Active; }
        stopping = true;
        try
        {
            string prompt = "暂时无法读取生成队列。停止会中断尚未完成的任务。";
            if (ready)
            {
                try
                {
                    using var data = JsonDocument.Parse(await Local.GetStringAsync(address + "/queue"));
                    int running = data.RootElement.GetProperty("queue_running").GetArrayLength();
                    int waiting = data.RootElement.GetProperty("queue_pending").GetArrayLength();
                    prompt = running + waiting == 0 ? "当前没有生成任务。" :
                        $"正在生成 {running} 项，等待 {waiting} 项。停止会中断任务。";
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException) { }
            }
            if (!IsCurrent(attempt)) return !Active;
            if (MessageBox.Show(Window.GetWindow(this), $"「{DisplayName}」{prompt}\n{action}？", "ComfyUI Hub",
                MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return false;
            await StopService();
            return !Active;
        }
        catch (Exception ex) { Append("停止失败。" + ex.Message); return false; }
        finally { stopping = false; Restart.IsEnabled = !Active || ready; StopButton.IsEnabled = Active && !requested; }
    }

    internal async Task StopService()
    {
        if (!Active) return;
        requested = true;
        ready = false;
        State("正在停止");
        if (child != null) Ipc.Stop(child);
        await completion;
    }

    private async void StopClick(object sender, RoutedEventArgs e) => await StopWithConfirmation("停止服务");

    private async void RestartClick(object sender, RoutedEventArgs e)
    {
        if (host == null || item == null || host.Running || host.Checking || !await StopWithConfirmation("重启服务")) return;
        var current = host.CurrentCatalog.Workspaces.FirstOrDefault(w => w.Id == item.Id);
        if (current?.Current != item.Current)
        { Append("工作区已变更，请在首页选择新版本启动。"); Flush(); return; }
        host.SelectWorkspace(current.Id);
        if (host.Item?.Current != current.Current || host.ActiveRuntime is not { } group) return;
        var window = (MainWindow)Window.GetWindow(this);
        await Start(host, current, group, window.Home.SelectedProfile, host.Settings.Saved);
    }

    internal void OpenReady() => OpenBrowser(this, new());

    private async void OpenBrowser(object sender, RoutedEventArgs e)
    {
        if (!ready || child == null || item == null) return;
        var attempt = generation;
        try
        {
            var evidence = await LocalService.Probe(boundPort, child, arguments, CancellationToken.None);
            if (!IsCurrent(attempt) || !ready || child is not { HasExited: false }) return;
            if (evidence is not { Conflict: null })
            {
                ready = false;
                Failure = "网页尚未就绪，正在重新检查。";
                State("等待服务响应");
                return;
            }
            OpenExternal(address);
            opened[item.Id] = boundPort;
            host?.Recents.OpenedBrowser(item.Id);
            Updated?.Invoke();
        }
        catch (Exception ex)
        {
            if (!IsCurrent(attempt)) return;
            Append("打开浏览器失败。" + ex.Message);
            Reconnect = "未能打开浏览器。请核对服务后重试，或在浏览器中输入上方本机地址。";
            State(Phase);
        }
    }
    private void OpenLogs(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = false, ArgumentList = { Scanner.CheckedPath(directory) } }); }
        catch (Exception ex) { Foot.Text = ex.Message; }
    }
    private void Copy(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(Diagnostic); Foot.Text = "已复制诊断摘要，已排除路径、原始日志和环境变量。"; }
        catch (System.Runtime.InteropServices.COMException ex) { Foot.Text = ex.Message; }
    }
}

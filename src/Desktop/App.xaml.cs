using System.Text;
using System.Text.Json;
using System.Windows;

namespace Hub;

public partial class App : Application
{
    public static string Version => typeof(App).Assembly.GetName().Version!.ToString(3);
    public static string PlatformVersion => Version + " · Windows x64";

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            if (e.Args is ["--manager", var token] && Guid.TryParseExact(token, "N", out var id))
                await Ipc.Manage(id);
            else if (e.Args is ["--hardware"])
                await JsonSerializer.SerializeAsync(Console.OpenStandardOutput(), await Hardware.Detect());
            else if (e.Args is ["--workspace"])
            {
                var request = await JsonSerializer.DeserializeAsync<WorkspaceRequest>(Console.OpenStandardInput(), Scanner.Json)
                    ?? throw new InvalidOperationException("工作区请求不能为空。");
                var catalog = await Ipc.Work(request);
                await JsonSerializer.SerializeAsync(Console.OpenStandardOutput(), catalog, Scanner.Json);
            }
            else if (e.Args is ["--inspect", _] or ["--plan", _, ..])
            {
                PlanOptions? plan = e.Args[0] == "--plan" ? new(e.Args[2..], [], true) : null;
                var result = await Ipc.Scan(e.Args[1], plan: plan);
                await JsonSerializer.SerializeAsync(Console.OpenStandardOutput(), result, Scanner.Json);
            }
            else
            {
                var window = new MainWindow();
                MainWindow = window;
#if DEBUG
                if (e.Args is ["--smoke-features", var mode])
                {
                    await window.TestFeatures(mode);
                    Shutdown();
                    return;
                }
                if (e.Args is ["--smoke-download"])
                {
                    await window.TestDownload();
                    Shutdown();
                    return;
                }
                if (e.Args is ["--smoke", var fixture])
                {
                    await window.Smoke(fixture);
                    Shutdown();
                    return;
                }
#endif
                ShutdownMode = ShutdownMode.OnMainWindowClose;
                window.Closed += (_, _) => window.WorkspaceView.RememberWorkspace();
                window.Show();
                await window.LoadLibrary();
                return;
            }
            Shutdown();
        }
        catch (Exception ex)
        {
            if (e.Args.Length != 0 && e.Args[0].StartsWith("--"))
                await Console.OpenStandardError().WriteAsync(Encoding.UTF8.GetBytes(
#if DEBUG
                    ex.ToString()
#else
                    ex.Message
#endif
                    + Environment.NewLine));
            else
                MessageBox.Show(ex.Message, "ComfyUI Hub", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }
}

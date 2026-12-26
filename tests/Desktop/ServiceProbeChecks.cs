#if DEBUG
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Hub;

public partial class MainWindow
{
    private static async Task ServiceProbeChecks()
    {
        using var process = Process.GetCurrentProcess();
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        int port = ((IPEndPoint)server.LocalEndpoint).Port;
        string[] argv = ["main.py", "--cpu"];
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        async Task Reply(string expectedPath, string type, string body)
        {
            using var connection = await server.AcceptTcpClientAsync(token);
            using var stream = connection.GetStream();
            using var reader = new StreamReader(stream);
            Require((await reader.ReadLineAsync(token))?.StartsWith($"GET {expectedPath} ") == true, "Wrong probe route");
            while (await reader.ReadLineAsync(token) is { Length: > 0 }) { }
            byte[] bytes = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: {body.Length}\r\nContent-Type: {type}\r\n\r\n{body}");
            await stream.WriteAsync(bytes, token);
        }
        const string stats = """{"system":{"argv":["main.py","--cpu"]},"devices":[{"type":"cpu"}]}""";
        foreach (var page in new[] { "<html>still starting</html>", "<html><script src='index.js'></script></html>" })
        {
            var probe = LocalService.Probe(port, process, argv, token);
            await Reply("/system_stats", "application/json", stats);
            await Reply("/", "text/html", page);
            Require((await probe)?.Device == "CPU" == page.Contains("<script"), "HTML readiness");
        }
        var stale = LocalService.Probe(port, process, argv, token);
        await Reply("/system_stats", "application/json", stats.Replace("--cpu", "--wrong"));
        Require(await stale == null, "Stale service arguments");
        try
        {
            await LocalService.Probe(port, process, argv, token);
            throw new InvalidOperationException("Stalled service was accepted");
        }
        catch (TaskCanceledException) when (!deadline.IsCancellationRequested) { }
        server.Stop();
        Require(LocalService.Listener(port) == 0, "Probe fixture still listening");
    }
}
#endif

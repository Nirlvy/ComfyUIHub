using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;

namespace Hub;

// The manager owns each operation. Workspace changes commit before the reply is sent.
internal static class Ipc
{
    private record Request(int Protocol, string Root, PlanOptions? Plan, WorkspaceRequest? Work);
    private record Reply(int Protocol, Inventory? Report, string? Error, Catalog? Catalog = null, Transfer? Update = null);
    private const int MaxBytes = 16 * 1024 * 1024;
    private const string Prefix = "ComfyHub-inventory-";

    public static void Stop(Process child)
    {
        try { if (!child.HasExited) child.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) when (child.HasExited) { }
    }

    private static async Task Write<T>(Stream pipe, T payload, CancellationToken ct)
    {
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(payload, Scanner.Json);
        if (data.Length > MaxBytes) throw new InvalidDataException("报告过大，超出单次盘点限制。");
        await pipe.WriteAsync(BitConverter.GetBytes(data.Length), ct);
        await pipe.WriteAsync(data, ct);
        await pipe.FlushAsync(ct);
    }

    private static async Task<T> Read<T>(Stream pipe, CancellationToken ct)
    {
        byte[] header = new byte[4];
        await pipe.ReadExactlyAsync(header, ct);
        int count = BitConverter.ToInt32(header);
        if (count <= 0 || count > MaxBytes) throw new InvalidDataException("消息长度无效。");
        byte[] data = new byte[count];
        await pipe.ReadExactlyAsync(data, ct);
        return JsonSerializer.Deserialize<T>(data, Scanner.Json) ?? throw new InvalidDataException("结果为空。");
    }

    public static async Task Manage(Guid id)
    {
        using var timer = new CancellationTokenSource(TimeSpan.FromHours(24));
        using var client = new NamedPipeClientStream(".", Prefix + id.ToString("N"), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await client.ConnectAsync(10000, timer.Token);
        var req = await Read<Request>(client, timer.Token);
        Reply reply;
        try
        {
            if (req.Protocol != 1) throw new InvalidDataException("不支持此版本的盘点请求。");
            reply = req.Work == null
                ? new(1, await Scanner.Inspect(req.Root, req.Plan, timer.Token), null)
                : new(1, null, null, await WorkspaceService.Execute(req.Work, timer.Token,
                    update => Write(client, new Reply(1, null, null, Update: update), timer.Token)));
        }
        catch (Exception ex) { reply = new(1, null, ex.Message); }
        await Write(client, reply, timer.Token);
    }

    public static async Task<Inventory> Scan(string path, CancellationToken cancellationToken = default, PlanOptions? plan = null)
        => (await Send(new(1, path, plan, null), cancellationToken)).Report ??
           throw new InvalidDataException("未收到盘点记录。");

    public static async Task<Catalog> Work(WorkspaceRequest request, Action<Transfer>? progress = null,
        CancellationToken cancellationToken = default)
        => (await Send(new(1, "", null, request), cancellationToken, progress)).Catalog ??
           throw new InvalidDataException("未收到工作区记录。");

    private static async Task<Reply> Send(Request request, CancellationToken cancellationToken, Action<Transfer>? progress = null)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timer.CancelAfter(request.Work == null ? TimeSpan.FromSeconds(95) : TimeSpan.FromHours(24));
        var ct = timer.Token;
        var id = Guid.NewGuid();
        using var server = new NamedPipeServerStream(Prefix + id.ToString("N"), PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var process = Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
        {
            ArgumentList = { "--manager", id.ToString("N") }, UseShellExecute = false,
            WorkingDirectory = AppContext.BaseDirectory, CreateNoWindow = true
        }) ?? throw new IOException("无法启动管理进程。");
        try
        {
            var connected = server.WaitForConnectionAsync(ct);
            var ended = process.WaitForExitAsync(ct);
            if (await Task.WhenAny(connected, ended) != connected && !server.IsConnected)
                throw new IOException("管理进程已提前退出，请检查应用目录。");
            await connected;
            await Write(server, request, ct);
            var reply = await Read<Reply>(server, ct);
            while (reply.Update is { } update)
            {
                progress?.Invoke(update);
                reply = await Read<Reply>(server, ct);
            }
            await ended;
            if (reply.Protocol != 1 || process.ExitCode != 0)
                throw new IOException("管理进程未正常完成。");
            if (reply.Error != null) throw new InvalidDataException(reply.Error);
            return reply;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("操作超时，请刷新后核对当前版本。");
        }
        finally { Stop(process); }
    }
}

using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Hub;

internal sealed record ServiceEvidence(string Device, string? Conflict = null);

// A venv launcher may start the listening Python interpreter as a direct child.
internal static class LocalService
{
    private static readonly HttpClient Client = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(2), MaxResponseContentBufferSize = 4 * 1024 * 1024 };

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable([Out] byte[]? table, ref int size, bool sorted,
        int family, int tableClass, int reserved);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr process, int kind, [Out] IntPtr[] buffer, int size, out int read);

    internal static int Listener(int port)
    {
        const int ipv4 = 2, listeners = 3, rowSize = 24;
        int size = 0;
        if (GetExtendedTcpTable(null, ref size, false, ipv4, listeners, 0) != 122 || size < 4 || size > 16_777_216)
            return 0;
        byte[] table = new byte[size];
        if (GetExtendedTcpTable(table, ref size, false, ipv4, listeners, 0) != 0) return 0;
        int rows = BitConverter.ToInt32(table);
        for (int i = 0, p = 4; i < rows && p + rowSize <= size; i++, p += rowSize)
        {
            // MIB_TCPROW_OWNER_PID has IPv4 address and big-endian port at offsets 4 and 8.
            if (BitConverter.ToUInt32(table, p + 4) == 0x0100007f &&
                ((table[p + 8] << 8) | table[p + 9]) == port)
                return BitConverter.ToInt32(table, p + 20);
        }
        return 0;
    }

    internal static bool BelongsTo(int pid, Process launched)
    {
        if (pid <= 0 || launched.HasExited) return false;
        if (pid == launched.Id) return true;
        try
        {
            using var worker = Process.GetProcessById(pid);
            IntPtr[] basic = new IntPtr[6];
            return worker.StartTime >= launched.StartTime &&
                NtQueryInformationProcess(worker.Handle, 0, basic, IntPtr.Size * basic.Length, out _) == 0 &&
                basic[5].ToInt64() == launched.Id && !worker.HasExited && !launched.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { return false; }
    }

    internal static ServiceEvidence? ReadStats(JsonElement root, string[] expected)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("system", out var system) ||
            system.ValueKind != JsonValueKind.Object || !system.TryGetProperty("argv", out var argv) ||
            argv.ValueKind != JsonValueKind.Array || !argv.EnumerateArray().Select(x =>
                x.ValueKind == JsonValueKind.String ? x.GetString() : null).SequenceEqual(expected) ||
            !root.TryGetProperty("devices", out var devices) || devices.ValueKind != JsonValueKind.Array ||
            devices.GetArrayLength() == 0 || devices[0].ValueKind != JsonValueKind.Object ||
            !devices[0].TryGetProperty("type", out var kind) || kind.ValueKind != JsonValueKind.String)
            return null;
        string? device = kind.GetString()?.ToLowerInvariant() switch
        {
            "cpu" => "CPU", "cuda" => "CUDA", "xpu" => "XPU", "directml" => "DirectML", _ => null
        };
        if (device == null) return null;
        bool cpu = expected.Contains("--cpu");
        return new(device, cpu && device != "CPU" || !cpu && device == "CPU"
            ? "服务返回的设备与启动选择不符。请停止服务，核对工作区的 Python 和 PyTorch 组合。" : null);
    }

    internal static async Task<ServiceEvidence?> Probe(int port, Process process, string[] argv, CancellationToken token)
    {
        int pid = Listener(port);
        if (pid == 0) return null;
        if (!BelongsTo(pid, process))
            return new("未确认", "该端口由其他进程监听。请在通用设置中将端口改为 0 后重试。");
        string address = $"http://127.0.0.1:{port}";
        using var data = JsonDocument.Parse(await Client.GetStringAsync(address + "/system_stats", token));
        var evidence = ReadStats(data.RootElement, argv);
        if (evidence == null || evidence.Conflict != null) return evidence;
        using var response = await Client.GetAsync(address + "/", token);
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentType?.MediaType != "text/html")
            return null;
        string html = await response.Content.ReadAsStringAsync(token);
        if (!html.Contains("<html", StringComparison.OrdinalIgnoreCase) ||
            !html.Contains("<script", StringComparison.OrdinalIgnoreCase)) return null;
        return Listener(port) == pid && BelongsTo(pid, process) ? evidence : null;
    }
}

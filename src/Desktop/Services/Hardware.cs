using Microsoft.Win32;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Hub;

internal record Gpu(string Name, int MemoryMiB, string Driver, int Compute);
internal record HardwareReport(string Cpu, long Ram, string[] Adapters, Gpu[] Nvidia, int Cuda, string? Warning)
{
    public static string Version(int n) => $"{n / 10}.{n % 10}";
    private static int DeviceVersion(string? device) =>
        device is { Length: 5 } && device.StartsWith("cu", StringComparison.Ordinal) &&
        int.TryParse(device.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : 0;
    public static string Label(string device) => device == "cpu" ? "CPU" :
        DeviceVersion(device) is > 0 and var version ? "CUDA " + Version(version) : "未知构建";

    public string RecommendedDevice =>
        new[] { "cu130", "cu128", "cu126" }.FirstOrDefault(d => Incompatible(d) == null) ?? "cpu";

    public string? Incompatible(string device)
    {
        if (device == "cpu") return null;
        int version = DeviceVersion(device);
        if (version == 0) return "无法识别所选的 CUDA 构建，请重新选择。";
        if (Nvidia.Length == 0) return "未检测到可核验的 NVIDIA 显卡和驱动。";
        if (Cuda == 0) return "无法确认驱动支持的 CUDA 版本。";
        if (Cuda < version)
            return $"当前驱动报告的 CUDA 上限为 {Version(Cuda)}，低于所选版本。";
        if (Nvidia.All(g => g.Compute < 75)) return "当前显卡架构未在 Hub 的推荐范围内。";
        if (device == "cu126" && Nvidia.All(g => g.Compute >= 100 || g.Compute < 75))
            return "该显卡建议使用 CUDA 12.8 或更新的构建。";
        return null;
    }
}

internal static class Hardware
{
    [DllImport("kernel32.dll")]
    private static extern bool GetPhysicallyInstalledSystemMemory(out ulong kilobytes);

    private static async Task<string> Smi(params string[] args)
    {
        var exe = Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe");
        if (!File.Exists(exe))
            exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "NVIDIA Corporation", "NVSMI", "nvidia-smi.exe");
        if (!File.Exists(exe)) return "";
        var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Environment.SystemDirectory };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var p = Process.Start(start) ?? throw new IOException("无法启动显卡检测");
        using var timer = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            var output = p.StandardOutput.ReadToEndAsync(timer.Token);
            var error = p.StandardError.ReadToEndAsync(timer.Token);
            await p.WaitForExitAsync(timer.Token);
            await error;
            return p.ExitCode == 0 ? await output : "";
        }
        finally { Ipc.Stop(p); }
    }

    internal static HardwareReport Parse(string cpu, long ram, string[] adapters, string lines, string version, string? warning = null)
    {
        List<Gpu> cards = [];
        foreach (var row in lines.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var values = row.Split(',', StringSplitOptions.TrimEntries);
            if (values.Length != 4 || !decimal.TryParse(values[3], CultureInfo.InvariantCulture, out decimal cc)
                || cc is < 1 or > 100) continue;
            int.TryParse(values[1], out int memory);
            cards.Add(new(values[0], memory, values[2], (int)(cc * 10)));
        }
        var match = Regex.Match(version, @"CUDA(?: UMD)?\s+version\s*:\s*(\d{1,2})\.(\d)", RegexOptions.IgnoreCase);
        int cuda = match.Success ? int.Parse(match.Groups[1].Value) * 10 + int.Parse(match.Groups[2].Value) : 0;
        return new(cpu, ram, adapters, [.. cards.OrderByDescending(c => c.MemoryMiB)], cuda, warning);
    }

    public static async Task<HardwareReport> Detect()
    {
        var devices = new List<string>();
        string cpu = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "处理器未知";
        long ram = GetPhysicallyInstalledSystemMemory(out ulong kb) ? (long)kb * 1024 : 0;
        try
        {
            cpu = (Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0",
                "ProcessorNameString", cpu) as string ?? cpu).Trim();
            using var cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (cls != null)
                foreach (string name in cls.GetSubKeyNames().Where(n => Regex.IsMatch(n, @"^\d{4}$")))
                {
                    using var adapter = cls.OpenSubKey(name);
                    if (adapter?.GetValue("DriverDesc") is string label && !devices.Contains(label)) devices.Add(label);
                }
            string cards = await Smi("--query-gpu=name,memory.total,driver_version,compute_cap", "--format=csv,noheader,nounits");
            string info = cards.Length == 0 ? "" : await Smi("--version");
            var hardware = Parse(cpu, ram, [.. devices], cards, info);
            if (hardware.Nvidia.Length > 0 && hardware.Cuda == 0)
                return Parse(cpu, ram, [.. devices], cards, await Smi());
            return hardware;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception
                                   or OperationCanceledException or System.Security.SecurityException)
        {
            return Parse(cpu, ram, [.. devices], "", "", "硬件检测未完成，建议先用 CPU。");
        }
    }
}

using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Hub;

public record Plugin(string Name, string Kind, bool Enabled, string Version, string Revision, string Repository,
    string[] Declarations, string[] Requires, string[]? NodeTypes = null, string? KeepReason = null)
{
    public string DisplayVersion => Revision.Length >= 10 ? Revision[..10] : Version.Length > 0 ? Version : "未知";
    public string Source => Enabled ? Kind : $"{Kind} · 已停用";
    public string Summary => Declarations.Length == 0 ? "无标准声明" : string.Join(" · ", Declarations);
}

public record PlanOptions(string[] Plugins, string[] Extra, bool IncludeResources);

public record Package(string Name, string Version, string Status, string[] Flags, string Constraint,
    string[] Conflict, string[] Owners, string[] Paths, long? RecordBytes)
{
    public bool Required => Owners.Length > 0;
    public string PlanStatus => Required ? Status : "按需排除";
    public string Size => RecordBytes is long bytes ? FormatSize(bytes) : "未知";
    public static string FormatSize(long bytes) => bytes switch
    {
        >= 1073741824 => $"{bytes / 1073741824d:F2} GiB",
        >= 1048576 => $"{bytes / 1048576d:F1} MiB",
        _ => $"{bytes / 1024d:F1} KiB"
    };
    public bool Problem => Status is not ("满足已知要求" or "未找到引用");
    public string UsedBy => Owners.Length == 0 ? "—" : string.Join("、", Owners);
    public string DisplayVersion => Version.Length == 0 ? "—" : Version;
}

public record Analysis(int Protocol, Plugin[] Plugins, Package[] Packages, string[] Notes, string? Python = null);
public record Launcher(string Name, string Status, string Target);
public record Inventory(string Root, string Core, string Python, Analysis Data, Launcher[] Launchers)
{
    public string Comfy => Path.Combine(Root, "ComfyUI");
    public int Conflicts => Data.Packages.Count(p => p.Status == "版本冲突");
    public int Stale => Launchers.Count(l => l.Status == "指向其他路径");
    public int Installed => Data.Packages.Count(p => p.Version != "");
    public string VersionOf(string name) => Data.Packages.FirstOrDefault(p => p.Name == name)?.DisplayVersion ?? "—";
}

internal static partial class Scanner
{
    private record AnalysisInput(int Protocol, string Root, string Python, PlanOptions? Plan);

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        IgnoreReadOnlyProperties = true
    };

    // Refuse redirected roots. No external directory should be traversed as part of a local inventory.
    public static string CheckedPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || path.StartsWith("//"))
            throw new InvalidDataException("请选择本地磁盘上的目录。");
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!Path.IsPathRooted(full) || full.StartsWith(@"\\") || full.AsSpan(2).Contains(':')
            || new DriveInfo(full[..1]).DriveType == DriveType.Network)
            throw new InvalidDataException("暂不支持网络目录或特殊设备路径。");
        for (string? item = full; item != null; item = Path.GetDirectoryName(item))
            if ((File.GetAttributes(item) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("发现目录联接或符号链接，请选择实际安装路径。");
        return full;
    }

    private static string VersionIn(string file, string pattern)
    {
        if (!File.Exists(file) || new FileInfo(CheckedPath(file)).Length > 512 * 1024) return "";
        return Regex.Match(File.ReadAllText(file), pattern, RegexOptions.Multiline, TimeSpan.FromSeconds(1)).Groups[1].Value;
    }

    private static Launcher[] EntryPoints(string python)
    {
        string dir = Path.Combine(python, "Scripts");
        if (!Directory.Exists(dir)) return [];
        var items = new List<Launcher>();
        foreach (var file in Directory.EnumerateFiles(CheckedPath(dir), "*.exe").Order())
        {
            string name = Path.GetFileName(file);
            var info = new FileInfo(file);
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.Length > 2 * 1024 * 1024)
            {
                items.Add(new(name, "未检查", ""));
                continue;
            }
            string header = Encoding.Latin1.GetString(File.ReadAllBytes(file));
            var match = Shebang().Match(header);
            if (!match.Success)
            {
                items.Add(new(name, "无标准入口", ""));
                continue;
            }
            string target = Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(match.Groups[1].Value));
            bool matches = new[] { "python.exe", "pythonw.exe" }
                .Any(exe => string.Equals(Path.Combine(python, exe), target, StringComparison.OrdinalIgnoreCase));
            items.Add(new(name, matches ? "本目录" : "指向其他路径", target));
        }
        return [.. items];
    }

    [GeneratedRegex("#!\"?([A-Za-z]:[\\\\/][^\"\\r\\n]{0,1500}?pythonw?\\.exe)\"?\\r?\\n",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Shebang();

    internal static async Task<Inventory> Inspect(string selected, PlanOptions? plan, CancellationToken ct)
    {
        string root = CheckedPath(selected);
        if (Path.GetFileName(root).Equals("ComfyUI", StringComparison.OrdinalIgnoreCase)
            && File.Exists(Path.Combine(root, "main.py")))
            root = Path.GetDirectoryName(root)!;
        string core = Path.Combine(root, "ComfyUI"), py = Path.Combine(root, "python");
        bool managed = Directory.Exists(Path.Combine(root, "venv"));
        if (managed) py = Path.Combine(root, "venv");
        if (!Directory.Exists(core) || !Directory.Exists(py))
            throw new InvalidDataException("找不到工作区的 ComfyUI 或 Python 运行文件。");
        CheckedPath(core);
        CheckedPath(py);
        if (!File.Exists(Path.Combine(core, "main.py")))
            throw new InvalidDataException("找不到 ComfyUI 的 main.py，无法识别该安装。");
        string version = VersionIn(Path.Combine(core, "comfyui_version.py"), "^__version__\\s*=\\s*['\"]([\\w.+-]+)");
        string python = VersionIn(Path.Combine(py, "include", "patchlevel.h"),
            "^#\\s*define\\s+PY_VERSION\\s+\"([0-9]+\\.[0-9]+\\.[0-9]+)\"");
        var notes = new List<string>();
        if (managed) python = VersionIn(Path.Combine(py, "pyvenv.cfg"), @"^version = ([0-9.]+)");
        if (!managed && !File.Exists(Path.Combine(py, "python.exe"))) notes.Add("未找到 python.exe，仅根据现存文件盘点。");
        if (!managed && python.Length == 0) notes.Add("未能从版本头文件识别 Python，相关条件依赖待核对。");
        var launchers = plan is null ? EntryPoints(py) : [];
        Analysis result = await Analyze(root, python, plan, ct);
        if (managed && result.Python != null) python = result.Python;
        if (result.Protocol != 1) throw new InvalidDataException("分析工具版本不匹配，请重新解压完整程序。");
        return new(root, version == "" ? "未知" : version, python == "" ? "未知" : python,
            result with { Notes = [.. notes, .. result.Notes] }, launchers);
    }

    private static async Task<Analysis> Analyze(string root, string python, PlanOptions? plan, CancellationToken ct)
    {
        string tools = Path.Combine(AppContext.BaseDirectory, "analysis");
        var start = new ProcessStartInfo(Path.Combine(tools, "python.exe"))
        {
            WorkingDirectory = tools, CreateNoWindow = true, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardInput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardErrorEncoding = Encoding.UTF8,
            ArgumentList = { "-I", "-B", "-X", "utf8", Path.Combine(tools, "inventory.py") }
        };
        if (!File.Exists(start.FileName) || !File.Exists(start.ArgumentList[^1]))
            throw new FileNotFoundException("缺少 Hub 独立分析工具，请检查程序旁的 analysis 文件夹。");
        start.Environment.Clear();
        foreach (var key in new[] { "SystemRoot", "WINDIR", "TEMP", "TMP" })
            start.Environment[key] = Environment.GetEnvironmentVariable(key);
        start.Environment["PATH"] = Environment.SystemDirectory;
        using var process = Process.Start(start) ?? throw new IOException("无法启动分析工具。");
        using var stop = ct.Register(() => Ipc.Stop(process));
        var stderr = process.StandardError.ReadToEndAsync(ct);
        var stdout = JsonSerializer.DeserializeAsync<Analysis>(process.StandardOutput.BaseStream, Json, ct).AsTask();
        try
        {
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new AnalysisInput(1, root, python, plan), Json));
            process.StandardInput.Close();
            await process.WaitForExitAsync(ct);
            var message = await stderr;
            if (process.ExitCode != 0)
                throw new InvalidDataException("分析失败 · " + message.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim());
            return await stdout ?? throw new InvalidDataException("分析工具未返回结果。");
        }
        finally
        {
            Ipc.Stop(process);
        }
    }
}

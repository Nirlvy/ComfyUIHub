using System.IO;
using System.Security.Cryptography;
using System.Reflection.PortableExecutable;
using System.Text.Json;

namespace Hub;

// A local registration is a read-only reference. It is never passed to the managed launcher.
internal sealed record LocalProject(string Core, string Python)
{
    public string Name => Path.GetFileName(Core);
}

internal sealed record ProjectPreview(string Core, string? Python, string Identity, bool AutoDetected);

internal sealed class LocalProjects(string library)
{
    private string Registry => Path.Combine(Scanner.CheckedPath(library), "HubLocalProjects.json");
    private static readonly string[] Markers = ["main.py", "nodes.py", "comfy/cli_args.py"];
    private const string PortablePython = "python_embeded/python.exe";
    private static readonly string[] Interpreters =
        ["venv/Scripts/python.exe", ".venv/Scripts/python.exe", PortablePython,
         "python_embedded/python.exe", "python/python.exe"];

    private static string Stamp(string path)
    {
        using var input = new FileStream(Scanner.CheckedPath(path), FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is 0 or > 16 * 1024 * 1024) throw new InvalidDataException("入口文件为空或过大，请核对所选项目。");
        return Convert.ToHexString(SHA256.HashData(input));
    }

    private static string? FileAt(string root, string relative)
    {
        string path = root;
        foreach (var part in relative.Split('/'))
        {
            path = Path.Combine(path, part);
            if (!Path.Exists(path)) return null;
            Scanner.CheckedPath(path);
        }
        return File.Exists(path) ? path : null;
    }

    internal ProjectPreview Preview(string folder, string? python = null)
    {
        string selected = Scanner.CheckedPath(folder);
        if (!Directory.Exists(selected)) throw new InvalidDataException("请选择 ComfyUI 项目目录。");
        string core = FileAt(selected, "main.py") != null ? selected :
            FileAt(selected, "ComfyUI/main.py") != null ? Scanner.CheckedPath(Path.Combine(selected, "ComfyUI")) :
            throw new InvalidDataException("未找到 main.py。请选择包含 main.py 的 ComfyUI 目录，或其上一级目录。");
        if (core.Split(Path.DirectorySeparatorChar).Contains("ComfyUI-HubData", StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("这是 Hub 管理库中的目录，请直接在工作区中查看。");
        if (library.Equals(core, StringComparison.OrdinalIgnoreCase) ||
            library.StartsWith(core + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("软件目录与项目目录重叠，请选择独立的本机项目。");
        var stamps = Markers.Select(file => Stamp(FileAt(core, file) ??
            throw new InvalidDataException($"项目缺少 {file}，请核对 ComfyUI 本体目录。"))).ToList();
        bool automatic = python == null;
        try
        {
            if (automatic)
            {
                var candidates = new[] { core, selected }.Distinct(StringComparer.OrdinalIgnoreCase)
                    .SelectMany(dir => Interpreters.Select(file => FileAt(dir, file)));
                // Selecting Portable's inner ComfyUI directory permits just its official sibling.
                if (selected == core && Path.GetFileName(selected).Equals("ComfyUI", StringComparison.OrdinalIgnoreCase)
                    && Path.GetDirectoryName(selected) is { } parent)
                    candidates = candidates.Append(FileAt(parent, PortablePython));
                var found = candidates.OfType<string>().Take(2).ToArray();
                if (found.Length == 1) python = found[0];
            }
            if (python != null)
            {
                python = Scanner.CheckedPath(python);
                stamps.Add(InterpreterStamp(python));
            }
        }
        catch (Exception ex) when (automatic && ex is IOException or BadImageFormatException or UnauthorizedAccessException or InvalidDataException)
        {
            // A broken auto-detected interpreter must not prevent a manual selection.
            python = null;
        }
        return new(core, python, string.Join(".", stamps), automatic);
    }

    private static string InterpreterStamp(string python)
    {
        if (!Path.GetFileName(python).Equals("python.exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(python))
            throw new InvalidDataException("请选择实际的 python.exe 文件。");
        string stamp = Stamp(python);
        using var file = File.OpenRead(python);
        using var image = new PEReader(file);
        var flags = image.PEHeaders.CoffHeader.Characteristics;
        if (image.PEHeaders.PEHeader == null || !flags.HasFlag(Characteristics.ExecutableImage) || flags.HasFlag(Characteristics.Dll))
            throw new InvalidDataException("请选择 Windows 的 python.exe 可执行文件。");
        return stamp;
    }

    internal LocalProject[] Read()
    {
        string path = Registry;
        if (!File.Exists(path)) return [];
        using var input = File.OpenRead(Scanner.CheckedPath(path));
        if (input.Length > 1024 * 1024) throw new InvalidDataException("本机项目记录过大，已停止读取。");
        var entries = JsonSerializer.Deserialize<LocalProject[]>(input, Scanner.Json);
        if (entries == null || entries.Any(p => p == null || string.IsNullOrWhiteSpace(p.Core) || string.IsNullOrWhiteSpace(p.Python)))
            throw new InvalidDataException("本机项目记录不完整，请核对登记文件。");
        return entries;
    }

    internal LocalProject[] Register(string folder, ProjectPreview preview)
    {
        if (preview.Python == null || Preview(folder, preview.AutoDetected ? null : preview.Python) != preview)
            throw new InvalidDataException("项目或解释器已变化，请重新预览。");
        string path = Registry;
        using var guard = File.OpenHandle(path + ".lock", FileMode.CreateNew, FileAccess.ReadWrite,
            FileShare.None, FileOptions.DeleteOnClose);
        var all = Read();
        if (all.Any(p => p.Core.Equals(preview.Core, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("该项目已登记。已有记录保持不变。");
        LocalProject[] saved = [.. all, new(preview.Core, preview.Python)];
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(saved, Scanner.Json);
        if (data.Length > 1024 * 1024) throw new InvalidDataException("本机项目记录过大，已停止登记。");
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) file.Write(data);
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
        return saved;
    }
}

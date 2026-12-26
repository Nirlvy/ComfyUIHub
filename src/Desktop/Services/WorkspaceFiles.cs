using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace Hub;

/// <summary>Keep media paths stable across version changes. Never copy or relocate existing media.</summary>
internal sealed class WorkspaceFiles(string parent, WorkspaceItem workspace, bool preview = false)
{
    internal static readonly string[] Categories =
    [
        "checkpoints", "diffusion_models", "text_encoders", "clip_vision", "vae", "loras",
        "controlnet", "embeddings", "upscale_models", "model_patches", "audio_encoders"
    ];

    private string Subfolder(string parent, string name) =>
        preview ? Path.Combine(parent, name) : EnsureFolder(parent, name);

    private static string EnsureFolder(string parent, string name)
    {
        string path = Path.Combine(Scanner.CheckedPath(parent), name);
        if (!Directory.Exists(path)) Directory.CreateDirectory(path);
        return Scanner.CheckedPath(path);
    }

    private string Library => Scanner.CheckedPath(Path.Combine(parent, "ComfyUI-HubData"));
    private string Personal
    {
        get
        {
            if (!Guid.TryParseExact(workspace.Id, "N", out _)) throw new InvalidDataException("工作区编号无效。");
            string old = Path.Combine(Library, "workspace-files", workspace.Id);
            if (Directory.Exists(old)) return Scanner.CheckedPath(old);
            string safe = new(workspace.Name.Where(c => !Path.GetInvalidFileNameChars().Contains(c)).Take(36).ToArray());
            // A stable suffix distinguishes names that map to the same Windows filename.
            return Subfolder(Subfolder(parent, "workspaces"), $"{safe.TrimEnd(' ', '.')} · {workspace.Id[..8]}");
        }
    }

    private string? Previous(string category)
    {
        if (workspace.LegacyAssets?.TryGetValue(category, out string? id) != true) return null;
        if (!Guid.TryParseExact(id, "N", out _) || !workspace.Versions.Any(v => v.Id == id))
            throw new InvalidDataException("无法核对旧版文件目录。");
        string path = Path.Combine(Library, "versions", id, "ComfyUI", category);
        return Directory.Exists(path) ? Scanner.CheckedPath(path) : null;
    }

    internal string Folder(string category)
    {
        if (category == "private") return Personal;
        if (category is "logs" or "temp" or "已移除的工作流") return Subfolder(Personal, category);
        if (category is "workflows" or "plugins" or "user")
        {
            string core = Scanner.CheckedPath(Path.Combine(workspace.Active.Path, "ComfyUI"));
            if (category == "plugins") return Subfolder(core, "custom_nodes");
            string user = Subfolder(core, "user");
            return category == "user" ? user : Subfolder(Subfolder(user, "default"), "workflows");
        }
        if (category is "input" or "output")
            return Previous(category) ?? Subfolder(Personal, category);
        if (category != "models") throw new ArgumentException("未知的资源目录。");
        if (!preview) return SharedModels(parent);
        string previous = Path.Combine(Library, "models");
        return Directory.Exists(previous) ? Scanner.CheckedPath(previous) : Path.Combine(parent, "models");
    }

    internal static string SharedModels(string parent)
    {
        string previous = Path.Combine(parent, "ComfyUI-HubData", "models");
        string models = Directory.Exists(previous) ? Scanner.CheckedPath(previous) : EnsureFolder(parent, "models");
        foreach (var key in Categories)
            EnsureFolder(models, key);
        return models;
    }

    private void Models(ProcessStartInfo info, string core, ModelDirectory[] additional)
    {
        string models = Folder("models");
        string cli = Scanner.CheckedPath(Path.Combine(core, "comfy", "cli_args.py"));
        bool supportsRoot = File.ReadAllText(cli).Contains("--models-directory", StringComparison.Ordinal);
        if (supportsRoot)
        {
            info.ArgumentList.Add("--models-directory");
            info.ArgumentList.Add(models);
        }

        // Older cores and legacy workspace-specific models can use the extra search paths.
        // Keep the list limited to model folders so a model directory cannot add custom nodes.
        var config = new Dictionary<string, Dictionary<string, string>>();
        void Include(string name, string root)
        {
            var paths = new Dictionary<string, string> { ["base_path"] = root };
            foreach (var key in Categories.Concat(["configs", "style_models", "diffusers", "vae_approx",
                "gligen", "latent_upscale_models", "hypernetworks", "photomaker", "classifiers",
                "background_removal", "frame_interpolation", "geometry_estimation", "optical_flow", "detection"]))
                paths[key] = key;
            paths["text_encoders"] += "\nclip";
            paths["diffusion_models"] += "\nunet";
            paths["controlnet"] += "\nt2i_adapter";
            config.Add(name, paths);
        }
        if (!supportsRoot) Include("shared", models);
        if (Previous("models") is { } legacy) Include("legacy", legacy);
        foreach (var item in additional)
        {
            string root = Scanner.CheckedPath(item.Path);
            if (!Directory.Exists(root)) throw new InvalidDataException($"找不到模型目录 {root}，请检查通用设置。");
            if (item.Category == "*") Include($"custom{config.Count}", root);
            else if (Categories.Contains(item.Category))
                config.Add($"custom{config.Count}", new() { [item.Category] = root });
            else throw new InvalidDataException("模型分类无效，请检查通用设置。");
        }
        if (config.Count == 0) return;
        var file = Path.Combine(Personal, "hub-model-paths.yaml");
        info.ArgumentList.Add("--extra-model-paths-config");
        info.ArgumentList.Add(file);
        if (preview) return;
        var temporary = file + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (FileStream stream = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(stream, config);
            File.Move(temporary, file, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    // Keep tool detection and the isolated child's search path in sync.
    internal static string[] ToolFolders(string revision) =>
        [Path.Combine(revision, "venv", "Scripts"), Environment.SystemDirectory,
         Environment.GetFolderPath(Environment.SpecialFolder.Windows)];

    internal ProcessStartInfo Launch(RuntimeGroup group, int port, bool openBrowser,
        LaunchProfile? profile = null, ModelDirectory[]? additional = null)
    {
        string root = Scanner.CheckedPath(workspace.Active.Path);
        string core = Scanner.CheckedPath(Path.Combine(root, "ComfyUI"));
        string py = Scanner.CheckedPath(Path.Combine(root, "venv", "Scripts", "python.exe"));
        var info = new ProcessStartInfo(py)
        {
            WorkingDirectory = core, UseShellExecute = false, CreateNoWindow = !openBrowser,
            ArgumentList = { "-B", "-s", "-E", "-X", "utf8", "-u", "main.py", "--listen", "127.0.0.1",
                "--port", port.ToString(), openBrowser ? "--auto-launch" : "--disable-auto-launch",
                "--input-directory", Folder("input"), "--output-directory", Folder("output"),
                "--temp-directory", Folder("temp") }
        };
        Models(info, core, additional ?? []);
        var selected = profile ?? LaunchProfile.Defaults[0];
        if (selected.Problem(group, workspace.Active) is { } problem) throw new InvalidDataException(problem);
        foreach (string arg in selected.Arguments(LaunchProfile.IsCpu(group))) info.ArgumentList.Add(arg);
        foreach (var key in new[] { "PYTHONPATH", "PYTHONHOME", "PIP_TARGET", "PIP_PREFIX" })
            info.Environment.Remove(key);
        info.Environment["PATH"] = string.Join(';', ToolFolders(root));
        info.Environment["HF_HOME"] = Path.Combine(root, "cache", "hf");
        info.Environment["TORCH_HOME"] = Path.Combine(root, "cache", "torch");
        return info;
    }
}

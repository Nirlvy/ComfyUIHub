using System.Globalization;
using System.IO;

namespace Hub;

internal sealed record ModelDirectory(string Path, string Category)
{
    public string Label => $"{(Category == "*" ? "模型根目录" : Category)}    ·    {Path}";
}

internal sealed record LaunchProfile(string Name, string Vram = "", string Precision = "", string Attention = "",
    string Preview = "", string Cache = "", string Reserve = "", string Gpu = "", bool Offline = false)
{
    public static LaunchProfile[] Defaults => [
        new("标准"),
        new("节省显存", "--lowvram", Cache: "--cache-none"),
        new("高显存", "--highvram", Preview: "auto")
    ];

    internal static readonly Dictionary<string, string> MemoryOptions = new()
    {
        [""] = "自动管理", ["--lowvram"] = "节省显存", ["--highvram"] = "高显存", ["--novram"] = "最小显存"
    };
    internal static readonly Dictionary<string, string> PrecisionOptions = new()
    {
        [""] = "自动精度", ["--force-fp16"] = "FP16", ["--force-fp32"] = "FP32"
    };
    internal static readonly Dictionary<string, string> AttentionOptions = new()
    {
        [""] = "自动选择", ["--use-pytorch-cross-attention"] = "PyTorch SDPA",
        ["--use-split-cross-attention"] = "Split", ["--use-quad-cross-attention"] = "Quad",
        ["--use-sage-attention"] = "SageAttention", ["--use-flash-attention"] = "FlashAttention"
    };
    internal static readonly Dictionary<string, string> PreviewOptions = new()
    {
        [""] = "跟随本体", ["auto"] = "自动预览", ["none"] = "关闭预览", ["latent2rgb"] = "Latent RGB", ["taesd"] = "TAESD"
    };
    internal static readonly Dictionary<string, string> CacheOptions = new()
    {
        [""] = "跟随本体", ["--cache-classic"] = "经典缓存", ["--cache-none"] = "禁用缓存"
    };

    public string[] Arguments(bool cpu)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 40 ||
            !MemoryOptions.ContainsKey(Vram) || !PrecisionOptions.ContainsKey(Precision) ||
            !AttentionOptions.ContainsKey(Attention) || !PreviewOptions.ContainsKey(Preview) || !CacheOptions.ContainsKey(Cache))
            throw new InvalidDataException("启动预设无效，请重新选择参数。");
        if (Reserve != "" && (!double.TryParse(Reserve, NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out var amount) || !double.IsFinite(amount) || amount is < 0 or > 1024))
            throw new InvalidDataException("显存预留量应为 0 至 1024 的数值，单位为 GiB。");
        if (Gpu != "" && !byte.TryParse(Gpu, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            throw new InvalidDataException("显卡编号应为 0 至 255，自动选择请留空。");
        if (cpu) result.Add("--cpu");
        else
        {
            if (Gpu.Length > 0) result.AddRange(["--cuda-device", Gpu]);
            if (Reserve.Length > 0) result.AddRange(["--reserve-vram", Reserve]);
            if (Vram.Length > 0) result.Add(Vram);
        }
        if (Precision.Length > 0) result.Add(Precision);
        if (Attention.Length > 0) result.Add(Attention);
        if (Cache.Length > 0) result.Add(Cache);
        if (Preview.Length > 0) result.AddRange(["--preview-method", Preview]);
        if (Offline) result.Add("--offline");
        return result.ToArray();
    }

    public string? Problem(RuntimeGroup runtime, Revision version)
    {
        string? package = Attention switch
        {
            "--use-sage-attention" => "sageattention",
            "--use-flash-attention" => "flash-attn",
            _ => null
        };
        if (package == null) return null;
        if (IsCpu(runtime)) return $"{AttentionOptions[Attention]} 需要 GPU。请切换注意力后端。";
        if (!runtime.Packages.ContainsKey(package) && !version.Packages.ContainsKey(package))
            return $"当前工作区未安装 {package}。请在通用设置里改用自动选择或 PyTorch SDPA。";
        return null;
    }

    internal static bool IsCpu(RuntimeGroup group) => group.Device == "cpu" || group.Torch.EndsWith("+cpu");
    public override string ToString() => Name;
}

using System.ComponentModel;
using System.IO;

namespace Hub;

// Only these reviewed provider IDs have a default repository. Unknown identifiers remain search hints.
internal sealed class WorkflowChoice : INotifyPropertyChanged
{
    private sealed record Source(string Repo, string UserHint, string Glyph, string Color, string Tint);
    private static readonly Dictionary<string, Source> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ComfyUI-PerfectVideoResolution"] = new("huchukato/ComfyUI-PerfectVideoResolution", "设置视频宽高", "\uE9A6", "#056AC9", "#E2F0FF"),
        ["ComfyUI-Pixaroma"] = new("pixaroma/ComfyUI-Pixaroma", "种子、计时和视频保存等节点", "\uE8B2", "#6753C9", "#F0EAFF"),
        ["ComfyUI-QwenVL-Mod"] = new("huchukato/ComfyUI-QwenVL-Mod", "解析视频提示词 · QwenVL_Unified", "\uE8BD", "#007E78", "#DDF5F2"),
        ["rgthree-comfy"] = new("rgthree/rgthree-comfy", "启用画布分组开关", "\uE9D9", "#C8336C", "#FFE8F0"),
        ["RES4LYF"] = new("ClownsharkBatwing/RES4LYF", "提供额外调度器选项", "\uE9D2", "#AE6100", "#FFF0DA"),
        ["ComfyUI-GGUF"] = new("city96/ComfyUI-GGUF", "加载 GGUF 权重", "\uE7B8", "#005FB0", "#E5F1FF"),
        ["ComfyUI-Custom-Scripts"] = new("pythongosssss/ComfyUI-Custom-Scripts", "扩展画布功能", "\uE713", "#146D90", "#E0F2FC"),
        ["ComfyUI-VideoHelperSuite"] = new("Kosinkadink/ComfyUI-VideoHelperSuite", "视频读写与处理", "\uE8B2", "#6753C9", "#F0EAFF")
    };

    public WorkflowFinding Item { get; }
    public string Name => Item.Component ?? Item.Search ?? Item.Title;
    private readonly Source? known;
    public string Icon => known?.Glyph ?? "\uE74C";
    public string Color => known?.Color ?? "#40658A";
    public string Tint => known?.Tint ?? "#E9F1F9";
    public string LabelTint => Item.Area switch { WorkflowArea.Canvas => "#F0EAFF", WorkflowArea.Option => "#FFF2DD", _ => "#E9F2FF" };
    public string LabelColor => Item.Area switch { WorkflowArea.Canvas => "#6E43AB", WorkflowArea.Option => "#955200", _ => "#005CA9" };
    public string Category => Item.Area switch
    {
        WorkflowArea.Option => "参数依赖",
        WorkflowArea.Output => "输出节点",
        WorkflowArea.Skipped => "已旁路",
        _ => Item.Category
    };
    public string Subtitle => Item.Area == WorkflowArea.Skipped || Item.Component != null ? Item.Reason :
        Item.Area == WorkflowArea.Option && Item.Search != null ? $"补充选项 {Item.Title}" :
        known?.UserHint ?? Item.Reason;
    public string Evidence => Item.Reason + "\n" + Item.Evidence;
    public bool Selectable => Item.Search != null && Item.Component == null;
    public string? Repo { get; private set; }
    public string? Ref { get; private set; }
    public string? Local { get; private set; }
    public bool Ready => Local != null || !string.IsNullOrWhiteSpace(Repo);
    public string Origin => Local != null ? "本地 · " + Path.GetFileName(Local) : Repo == null ?
        "请指定来源" : $"{Repo}  ·  {(Ref == null ? "预览时锁定最新提交" : Ref[..Math.Min(Ref.Length, 10)])}";
    public string OriginShort => Local != null ? "本地 · " + Path.GetFileName(Local) : Repo ?? "待指定来源";
    public string OriginColor => !Ready ? "#A04E00" : Local != null ? "#0B6B54" : "#56708A";
    public string OriginTint => !Ready ? "#FFF2DC" : Local != null ? "#E2F6EE" : "#EEF4FA";

    public event PropertyChangedEventHandler? PropertyChanged;
    private bool picked;
    public bool Picked
    {
        get => picked;
        set
        {
            if (picked == value || !Selectable) return;
            picked = value;
            PropertyChanged?.Invoke(this, new(nameof(Picked)));
        }
    }

    internal WorkflowChoice(WorkflowFinding item)
    {
        Item = item;
        known = Known.GetValueOrDefault(Name);
        Repo = known?.Repo;
        picked = Selectable && Item.Area != WorkflowArea.Skipped && known != null;
    }

    internal void SetSource(string? repo, string? commit, string? path)
    {
        Repo = string.IsNullOrWhiteSpace(repo) ? null : repo.Trim();
        Ref = string.IsNullOrWhiteSpace(commit) ? null : commit.Trim().ToLowerInvariant();
        Local = path;
        PropertyChanged?.Invoke(this, new(nameof(Origin)));
        PropertyChanged?.Invoke(this, new(nameof(OriginShort)));
        PropertyChanged?.Invoke(this, new(nameof(OriginColor)));
        PropertyChanged?.Invoke(this, new(nameof(OriginTint)));
    }

    internal static BatchChoice[] Merge(IEnumerable<WorkflowChoice> rows) =>
        rows.Where(r => r.Picked && r.Selectable).GroupBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var first = group.First();
                if (!first.Ready) throw new InvalidDataException($"请点击 {first.Name} 指定仓库或本地来源。");
                return new BatchChoice(first.Name, first.Repo, first.Ref, first.Local,
                    group.Where(r => r.Item.Area != WorkflowArea.Canvas).SelectMany(r => r.Item.Types ?? []).Distinct().ToArray(),
                    group.Select(r => r.Item.Requirement).OfType<TrialOption>().Distinct().ToArray(),
                    group.Any(r => r.Item.Area == WorkflowArea.Canvas));
            }).ToArray();
}

namespace Hub;

// The workflow's labels are hints, never executable input or proof of registration.
internal sealed class WorkflowProviders
{
    // A workflow can name a provider, but cannot supply its download address.
    private static readonly Dictionary<string, string> Reviewed = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ComfyUI-PerfectVideoResolution"] = "huchukato/ComfyUI-PerfectVideoResolution",
        ["ComfyUI-Pixaroma"] = "pixaroma/ComfyUI-Pixaroma",
        ["ComfyUI-QwenVL-Mod"] = "huchukato/ComfyUI-QwenVL-Mod",
        ["rgthree-comfy"] = "rgthree/rgthree-comfy",
        ["RES4LYF"] = "ClownsharkBatwing/RES4LYF",
        ["ComfyUI-GGUF"] = "city96/ComfyUI-GGUF",
        ["ComfyUI-Custom-Scripts"] = "pythongosssss/ComfyUI-Custom-Scripts",
        ["ComfyUI-VideoHelperSuite"] = "Kosinkadink/ComfyUI-VideoHelperSuite",
        ["ComfyUI-KJNodes"] = "kijai/ComfyUI-KJNodes",
        ["controlaltai-nodes"] = "gseth/ControlAltAI-Nodes",
        ["comfyui-image-saver"] = "alexopus/ComfyUI-Image-Saver",
        ["ComfyUI-DeGrid"] = "lunaaispace-eng/ComfyUI-DeGrid",
        ["z-tipo-extension"] = "KohakuBlueleaf/z-tipo-extension",
        ["ComfyUI-Easy-Use"] = "yolain/ComfyUI-Easy-Use",
        ["ComfyUI-Impact-Pack"] = "ltdrdata/ComfyUI-Impact-Pack",
        ["ComfyUI-Impact-Subpack"] = "ltdrdata/ComfyUI-Impact-Subpack",
        ["ComfyUI-Lora-Manager"] = "willmiao/ComfyUI-Lora-Manager",
        ["ComfyUI_IPAdapter_plus"] = "cubiq/ComfyUI_IPAdapter_plus",
        ["comfyui_controlnet_aux"] = "Fannovel16/comfyui_controlnet_aux",
        ["ComfyUI_UltimateSDUpscale"] = "ssitu/ComfyUI_UltimateSDUpscale",
    };
    private static readonly Dictionary<string, string> Ids =
        Reviewed.Keys.ToDictionary(id => id, StringComparer.OrdinalIgnoreCase);
    internal static string Canonical(string id) => Ids.GetValueOrDefault(id, id);
    internal static string? DefaultRepo(string? hint) => hint == null ? null : Reviewed.GetValueOrDefault(hint);

    private readonly Dictionary<string, HashSet<string>> aliases = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> types = new(StringComparer.Ordinal);
    private readonly WorkspaceItem space;

    internal WorkflowProviders(WorkspaceItem space, Plugin[]? plugins)
    {
        this.space = space;
        Alias("comfy-core", "ComfyUI");
        foreach (var (name, pin) in space.Active.Sources)
        {
            Alias(name, name);
            foreach (string? repo in new[] { pin.Repo, space.Bindings?.GetValueOrDefault(name) })
                if (!string.IsNullOrWhiteSpace(repo))
                {
                    Alias(repo, name);
                    Alias(repo.Split('/').Last(), name);
                }
        }
        foreach (var plugin in plugins ?? [])
        {
            if (!plugin.Enabled) continue;
            Alias(plugin.Name, plugin.Name);
            foreach (var type in plugin.NodeTypes ?? [])
            {
                if (!types.TryGetValue(type, out var names)) types[type] = names = [];
                names.Add(plugin.Name);
            }
        }
    }

    private void Alias(string key, string name)
    {
        if (!aliases.TryGetValue(key, out var set)) aliases[key] = set = [];
        set.Add(name);
    }

    internal string? Unique(string? alias) =>
        aliases.GetValueOrDefault(alias ?? "") is { Count: 1 } names ? names.Single() : null;

    internal bool Ambiguous(string? alias) => aliases.GetValueOrDefault(alias ?? "") is { Count: > 1 };

    internal sealed record Match(string? Hint, string[] Candidates, string? Issue, bool Canvas, bool VersionOnly,
        bool LocalUnbound)
    {
        internal string? Name => Candidates.Length == 1 ? Candidates[0] : null;
        internal bool Advisory => VersionOnly || LocalUnbound;
        internal bool IsCore => Hint == "comfy-core" && Name == "ComfyUI" && (Issue == null || VersionOnly);
    }

    internal static string? CanvasProvider(string type) => type switch
    {
        "Fast Groups Bypasser (rgthree)" or "Fast Groups Muter (rgthree)" or
        "Label (rgthree)" or "Reroute (rgthree)" => "rgthree-comfy",
        "SetNode" or "GetNode" => "ComfyUI-KJNodes",
        _ => null
    };
    internal static bool CanvasExtension(string type) => CanvasProvider(type) != null;

    internal Match Resolve(WorkflowNode node)
    {
        bool canvas = CanvasExtension(node.Type);
        string? hint = WorkflowCheck.Provider(node);
        var names = new HashSet<string>(types.GetValueOrDefault(node.Type) ?? []);
        string? issue = null;
        if (node.Repository != null)
        {
            if (aliases.TryGetValue(node.Repository, out var exact)) names.UnionWith(exact);
            else if (!node.Repository.Equals(DefaultRepo(hint), StringComparison.OrdinalIgnoreCase) || names.Count > 0 ||
                     (node.Package != null && aliases.ContainsKey(node.Package))) issue = $"未匹配到仓库 {node.Repository}";
            if (node.Package != null && aliases.TryGetValue(node.Package, out var declared)) names.UnionWith(declared);
            if (DefaultRepo(hint) is { } reviewed && !node.Repository.Equals(reviewed, StringComparison.OrdinalIgnoreCase))
                issue = $"声明来源 {hint} 与仓库 {node.Repository} 不一致";
        }
        else if (hint != null)
        {
            if (aliases.TryGetValue(hint, out var declared)) names.UnionWith(declared);
            else if (names.Count > 0) issue = $"声明来源 {hint} 与静态映射不一致";
        }
        if ((node.Package != null || node.Repository != null) && WorkflowCheck.InferredProvider(node.Type) is { } inferred &&
            !string.Equals(hint, inferred, StringComparison.OrdinalIgnoreCase))
            issue = $"节点名对应 {inferred}，文件标注 {hint}，请核对来源";
        bool versionOnly = false;
        if (names.Count > 1) issue = "同名节点有多个候选，需核对来源";
        else if (names.Count == 1 && node.Version is { } v)
        {
            var pin = space.Active.Sources.GetValueOrDefault(names.Single());
            if (pin == null || !(pin.Label.TrimStart('v') == v.TrimStart('v') ||
                (v.Length >= 7 && pin.Commit.StartsWith(v, StringComparison.OrdinalIgnoreCase))))
            {
                versionOnly = issue == null;
                issue ??= $"文件标注版本 {v}，当前 {pin?.Label ?? "未知"}，待核对";
            }
        }
        // A local copy registered under the exact reviewed ID still needs a provenance
        // check. Do not downgrade competing providers, conflicting URLs or a different binding.
        bool local = issue != null && names.Count == 1 && hint != null && names.Single() == hint &&
            node.Package != null && node.Repository != null &&
            node.Repository.Equals(DefaultRepo(hint), StringComparison.OrdinalIgnoreCase) &&
            string.Equals(WorkflowCheck.InferredProvider(node.Type), hint, StringComparison.OrdinalIgnoreCase) &&
            space.Active.Sources.GetValueOrDefault(hint) is { Kind: "手动导入", Repo: "" } &&
            string.IsNullOrEmpty(space.Bindings?.GetValueOrDefault(hint));
        return new(hint, names.Order().ToArray(), issue, canvas, versionOnly, local);
    }
}

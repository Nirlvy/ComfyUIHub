namespace Hub;

internal enum WorkflowArea { Core, Output, Option, Node, Canvas, Unknown, Provenance, Skipped }

internal sealed record WorkflowFinding(WorkflowArea Area, string Title, string Reason, string Evidence,
    string? Search = null, string? Component = null, string[]? Types = null, TrialOption? Requirement = null,
    CoreSupport? Support = null, string? OptionOrigin = null)
{
    public string Category => Area switch
    {
        WorkflowArea.Core => Support == CoreSupport.Missing ? "本体缺项" : "本体待核对",
        WorkflowArea.Provenance => "版本来源",
        WorkflowArea.Output => "输出路径",
        WorkflowArea.Option => "节点选项",
        WorkflowArea.Node => "其他节点",
        WorkflowArea.Canvas => "画布控件",
        WorkflowArea.Skipped => "旁路或禁用",
        _ => "待确认"
    };
    public string Action => Component != null ? "查看版本" :
        Search == null ? "" : Area == WorkflowArea.Option ? "查看候选" : "查找插件";
    public string Accent => Area is WorkflowArea.Output or WorkflowArea.Option ? "#935200" : "#375E88";
    public string Tint => Area is WorkflowArea.Output or WorkflowArea.Option ? "#FFF2DD" : "#EAF2FB";
}

internal sealed record WorkflowReport(int Total, int Subgraphs, int Skipped, int MatchedTypes, int Available,
    int CheckedOptions, bool HasOutput, int CanvasControls, WorkflowFinding[] Findings, WorkflowFinding[] Inactive, string[] Details,
    int CoreChecks = 0, string? EncoderUse = null)
{
    internal string Summary
    {
        get
        {
            if (Total == 0) return "工作流里还没有节点";
            int Count(params WorkflowArea[] areas) => Findings.Count(x => areas.Contains(x.Area));
            var parts = new List<string>();
            if (Count(WorkflowArea.Core) is > 0 and var core) parts.Add($"{core} 项本体能力");
            if (Count(WorkflowArea.Output, WorkflowArea.Node) is > 0 and var nodes) parts.Add($"{nodes} 组节点");
            if (Count(WorkflowArea.Option) is > 0 and var options) parts.Add($"{options} 个选项");
            if (Count(WorkflowArea.Canvas) is > 0 and var controls) parts.Add($"{controls} 组画布控件");
            if (Count(WorkflowArea.Unknown) is > 0 and var other) parts.Add($"{other} 项待确认");
            if (Count(WorkflowArea.Provenance) is > 0 and var versions) parts.Add($"{versions} 个插件的版本来源");
            return parts.Count == 0 ? Available > 0 ? "已检查的节点和选项未发现缺项" : "清单未发现明确缺项" :
                "请核对   " + string.Join("  ·  ", parts);
        }
    }
}

// Installation evidence and live registration are deliberately separate. An identifier from
// a workflow can suggest a search term, never a repository URL, install path or command.
internal static class WorkflowCheck
{
    private const string Core = "comfy-core";
    private sealed record Use(WorkflowNode Node, string? Provider, string? Component, bool OnPath, bool Canvas);

    internal static HashSet<string> ConflictingTypes(IEnumerable<WorkflowNode> nodes)
    {
        static bool Multiple(IEnumerable<string?> hints) =>
            hints.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any();
        return nodes.Where(n => !n.Skipped).GroupBy(n => n.Type)
            .Where(group => Multiple(group.Select(Provider)) ||
                Multiple(group.Select(n => n.Repository ?? WorkflowProviders.DefaultRepo(Provider(n)))))
            .Select(group => group.Key).ToHashSet();
    }

    internal static WorkflowReport Analyze(WorkflowGraph graph, WorkspaceItem workspace, NodeRegistry? live,
        Plugin[]? inventory = null, IReadOnlySet<string>? conflicts = null)
    {
        var sources = new WorkflowProviders(workspace, inventory);
        var pin = workspace.Active.Sources.GetValueOrDefault("ComfyUI");
        var path = graph.Trace(live);
        var findings = new List<WorkflowFinding>();
        if (graph.LegacyGroups > 0)
            findings.Add(new(WorkflowArea.Unknown, "旧版分组", "已展开内部节点，组外连线和参数覆盖需在画布核对。",
                $"旧版分组 {graph.LegacyGroups} 个"));
        var inactive = new List<WorkflowFinding>();
        var details = new List<string>();
        var pending = new List<Use>();
        var matched = new HashSet<string>();
        var provided = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var offline = new HashSet<string>();
        var choices = new List<(WorkflowNode Node, WorkflowOption Option, bool Unsupported)>();
        var conflicting = conflicts ?? ConflictingTypes(graph.Nodes);
        int checkedOptions = 0, canvasControls = 0, coreChecks = 0;
        string? encoderUse = null;
        var coreFindings = new Dictionary<WorkflowCoreReview, List<string>>();
        var provenance = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        bool ReviewCore(WorkflowNode n, WorkflowOption? option)
        {
            if (WorkflowCoreReview.Inspect(pin, n, option, live) is not { } review) return false;
            coreChecks++;
            string at = n.Location + Origin(option);
            if (review.State == CoreSupport.Available)
                details.Add($"{at}  {review.Title}  ·  {review.Reason}");
            else
            {
                if (!coreFindings.TryGetValue(review, out var locations)) coreFindings[review] = locations = [];
                locations.Add(at);
            }
            return true;
        }
        foreach (var node in graph.Nodes)
        {
            if (node.Type is "Note" or "MarkdownNote" or "Reroute" or "PrimitiveNode") continue;
            var match = sources.Resolve(node);
            var canvas = match.Canvas;
            string? component = match.Name;
            var provider = match.Hint ?? component;
            var use = new Use(node, provider, component, path.Contains(node.Key), canvas);
            if (node.Skipped) { pending.Add(use); continue; }
            if (Guid.TryParse(node.Type, out _))
            {
                findings.Add(new(WorkflowArea.Unknown, "缺少子图定义", "请检查原工作流是否完整。", node.Location));
                continue;
            }
            var schema = live?.Find(node.Type);
            if (conflicting.Contains(node.Type))
            {
                findings.Add(new(WorkflowArea.Unknown, node.Type, "同名节点声明了不同来源，请先核对。",
                    $"{node.Location}  {provider ?? "未知"}"));
                continue;
            }
            // Pixaroma's MP4 writer resolves FFmpeg at save time, outside its package declarations.
            // Offer only a hint for the reviewed provider, never an install request from workflow text.
            if (node.Type == "PixaromaSaveVideo" && provider == "ComfyUI-Pixaroma" &&
                (node.Package != null || node.Repository != null || component != null) &&
                (match.Issue == null || match.Advisory) &&
                (live == null || schema?.Module?.Split('.') is ["custom_nodes", var name, ..] &&
                    name.Equals(component ?? provider, StringComparison.OrdinalIgnoreCase)))
                encoderUse ??= node.Location;
            // A graph can contain nodes saved by many core releases. Still check every node and selector.
            if (match.VersionOnly && component == "ComfyUI" && provider == Core)
                details.Add($"{node.Location}  {node.Type}  ·  {match.Issue}");
            else if (match.Advisory && component != null)
            {
                if (!provenance.TryGetValue(component, out var records)) provenance[component] = records = [];
                string actual = schema == null ? "" : $"  ·  本次注册 {schema.Module ?? "模块未知"}";
                records.Add($"{node.Location}  {node.Type}  ·  {match.Issue}{actual}");
            }
            else if (match.Issue != null)
            {
                string actual = schema == null ? "" : $"  ·  本次注册 {schema.Module ?? "模块未知"}";
                findings.Add(new(WorkflowArea.Unknown, node.Type, match.Issue,
                    node.Location + "  " + string.Join("、", match.Candidates) + actual));
                if (schema == null) continue;
            }
            if (canvas)
            {
                if (component == null) pending.Add(use);
                else
                {
                    canvasControls++;
                    details.Add($"{node.Location}  {component} 已登记，画布控件需在浏览器中确认。");
                }
                continue;
            }
            bool reviewed = match.IsCore && ReviewCore(node, null);
            if (schema != null)
            {
                matched.Add(node.Type);
                if (schema.Module is { } module && module.StartsWith("custom_nodes.", StringComparison.Ordinal))
                {
                    string actual = module["custom_nodes.".Length..].Split('.')[0];
                    if (!provided.TryGetValue(actual, out var types)) provided[actual] = types = [];
                    types.Add(node.Type);
                    if ((match.Issue == null || match.Advisory) && provider != null && !actual.Equals(component ?? provider, StringComparison.OrdinalIgnoreCase) &&
                        !actual.Equals(node.Repository?.Split('/').Last(), StringComparison.OrdinalIgnoreCase))
                        findings.Add(new(WorkflowArea.Unknown, node.Type, $"工作流标注 {provider}，实际由 {actual} 提供。",
                            node.Location + "  请核对同名节点。", Component: sources.Unique(actual)));
                }
                else if (schema.Module != null && provider != null && provider != Core && (match.Issue == null || match.Advisory))
                    findings.Add(new(WorkflowArea.Unknown, node.Type, $"工作流标注 {provider}，本次模块 {schema.Module}。", node.Location));
            }
            else if (live != null && reviewed) continue;
            else if (live != null || (provider != Core && component == null)) pending.Add(use);
            else offline.Add(component ?? "ComfyUI");

            foreach (var option in node.Options)
            {
                var offered = schema?.Options.GetValueOrDefault(option.Field);
                if (match.IsCore && ReviewCore(node, option))
                {
                    if (offered != null) checkedOptions++;
                    continue;
                }
                if (option.Value != null && offered != null)
                {
                    checkedOptions++;
                    if (offered.Contains(option.Value))
                    {
                        details.Add($"{node.Location}  {node.Type}.{option.Field} = {option.Value}{Origin(option)}   ·   服务已列出");
                        continue;
                    }
                }
                if (live != null && schema == null) continue;
                if (live == null && option.Value != null && Candidate(option) == null)
                {
                    details.Add($"{node.Location}  {node.Type}.{option.Field} = {option.Value}{Origin(option)}   ·   待启动核对");
                    continue;
                }
                choices.Add((node, option, offered != null && option.Value != null));
            }
        }

        foreach (var (name, evidence) in provenance)
            findings.Add(new(WorkflowArea.Provenance, name,
                $"{evidence.Count} 处引用，文件标注与已安装版本或来源尚未核对。",
                string.Join("\n", evidence.Take(40)) + (evidence.Count > 40 ? "\n仅显示前 40 处。" : ""), Component: name));
        foreach (var (issue, locations) in coreFindings)
            findings.Add(new(WorkflowArea.Core, issue.Title, issue.Reason, string.Join("、", locations.Take(4)),
                Component: "ComfyUI", Support: issue.State));

        // A provider can publish both front-end controls and backend nodes. Preserve both
        // kinds of evidence until WorkflowChoice.Merge combines them in one install row.
        foreach (var group in pending.GroupBy(x => (x.Node.Skipped, x.Canvas, Provider: x.Provider?.ToUpperInvariant(),
                     Type: x.Provider == null ? x.Node.Type : "", x.Component)))
        {
            var first = group.First();
            var provider = first.Provider;
            var component = first.Component;
            var references = group.OrderByDescending(x => x.OnPath).Select(x => x.Node).ToArray();
            string title = provider ?? first.Node.Type;
            string evidence = Evidence(references);
            if (first.Node.Skipped)
            {
                inactive.Add(new(WorkflowArea.Skipped, title, $"{references.Length} 个节点，启用后再检查。", evidence,
                    provider != Core && component == null ? provider : null, component,
                    references.Select(n => n.Type).Distinct().ToArray()));
                continue;
            }
            bool core = provider == Core;
            string reason = first.Canvas ? "按节点名推断来源。画布控件需要前端扩展。" :
                core ? "服务未注册这些本体节点，请核对 ComfyUI 版本。" :
                component != null ? $"已安装 {component}，但服务未列出节点。请检查版本和启动日志。" :
                provider == null ? live == null ? "文件未注明来源，启动后可核对。" : "服务未列出该类型，来源待确认。" :
                live == null ? "安装清单中未找到对应插件。" : "服务未列出节点，安装清单也没有该插件。";
            var area = first.Canvas ? WorkflowArea.Canvas :
                provider == null ? WorkflowArea.Unknown : group.Any(x => x.OnPath) ? WorkflowArea.Output : WorkflowArea.Node;
            if (!first.Canvas && provider != null && group.All(x => x.Node.Package == null && x.Node.Repository == null))
                reason += " 来源按节点名推断。";
            findings.Add(new(area, core ? "ComfyUI 本体" : title, reason, evidence,
                core || component != null ? null : provider, core ? "ComfyUI" : component,
                references.Select(n => n.Type).Distinct().ToArray()));
        }

        foreach (var group in choices.GroupBy(x => (x.Node.Type, x.Option.Field, x.Option.Value, x.Unsupported)))
        {
            var (node, option, unsupported) = group.First();
            string? candidate = Candidate(option);
            string? component = sources.Unique(candidate);
            if (sources.Ambiguous(candidate))
            {
                findings.Add(new(WorkflowArea.Unknown, option.Value ?? option.Field, $"多个插件关联 {candidate}，请核对来源。",
                    $"{node.Location}  {node.Type}.{option.Field}"));
                continue;
            }
            string reason = option.Value == null ? "动态输入或控件位置不明确，请在画布中核对。" :
                unsupported ? "当前服务没有这个选项。" :
                live == null ? "启动这个工作区后可核对该选项。" : "服务未给出可核对的选项列表。";
            if (component != null) reason += $" 已登记 {component}，请核对版本和加载情况。";
            else if (candidate != null) reason += $" 候选来源为 {candidate}。";
            string locations = string.Join("、", group.Take(4).Select(x => x.Node.Location + Origin(x.Option)));
            string evidence = $"{locations}  {node.Type}.{option.Field}";
            findings.Add(new(WorkflowArea.Option, option.Value ?? option.Field, reason, evidence, candidate, component,
                Requirement: option.Value != null ? new(node.Type, option.Field, option.Value) : null,
                OptionOrigin: Origin(option)));
        }
        if (offline.Count > 0) details.Insert(0, "已登记，节点待启动核对    " + string.Join("、", offline.Order().Take(24)));
        foreach (var (plugin, types) in provided)
            details.Add($"{plugin}    " + string.Join("、", types.Order().Take(24)));
        var others = matched.Except(provided.Values.SelectMany(t => t)).Order().ToArray();
        if (others.Length > 0) details.Add("服务已注册    " + string.Join("、", others.Take(60)));
        return new(graph.Total, graph.Subgraphs, graph.Nodes.Count(n => n.Skipped), matched.Count, live?.Count ?? 0,
            checkedOptions, path.Count > 0, canvasControls, findings.OrderBy(f => f.Area).ThenBy(f => f.Title).ToArray(),
            inactive.ToArray(), details.ToArray(), coreChecks, encoderUse);
    }

    internal static string Origin(WorkflowOption? option) =>
        (option?.External == true ? "  ·  子图外层传入" : "") + (option?.Linked == true ? "  ·  上游常量" : "");

    private static string Evidence(WorkflowNode[] nodes)
    {
        var types = nodes.GroupBy(n => n.Type).Select(group =>
            string.Join("、", group.Take(4).Select(n => n.Location)) + " " + group.Key).ToArray();
        return string.Join("   ·   ", types.Take(6)) + (types.Length > 6 ? $" 等 {types.Length} 种节点" : "");
    }

    internal static string? Candidate(WorkflowOption option) =>
        option is { Field: "scheduler", Value: "beta57" } ? "RES4LYF" : null;

    internal static string? Provider(WorkflowNode node)
    {
        if (node.Package != null)
            return node.Package.Equals(Core, StringComparison.OrdinalIgnoreCase) ? Core : WorkflowProviders.Canonical(node.Package);
        if (node.Repository != null) return WorkflowProviders.Canonical(node.Repository.Split('/')[1]);
        return InferredProvider(node.Type);
    }

    internal static string? InferredProvider(string type)
    {
        if (WorkflowCoreCompatibility.IsKnownNode(type)) return Core;
        if (WorkflowProviders.CanvasProvider(type) is { } frontend) return frontend;
        // These are static search hints for exporters omitting cnr_id and aux_id.
        // Never infer a download URL from a node type or a document.
        if (type.EndsWith(" (rgthree)", StringComparison.Ordinal)) return "rgthree-comfy";
        if (type.EndsWith("|pysssss", StringComparison.Ordinal)) return "ComfyUI-Custom-Scripts";
        if (type.StartsWith("VHS_", StringComparison.Ordinal)) return "ComfyUI-VideoHelperSuite";
        return type switch
        {
            "FluxResolutionNode" => "controlaltai-nodes",
            "Image Saver" or "Input Parameters (Image Saver)" => "comfyui-image-saver",
            "VAEDeGrid" => "ComfyUI-DeGrid",
            "TIPO" => "z-tipo-extension",
            "ImageResizeKJv2" or "VAELoaderKJ" or "PathchSageAttentionKJ" or "LTXVChunkFeedForward" => "ComfyUI-KJNodes",
            "easy int" or "easy float" or "easy isMaskEmpty" => "ComfyUI-Easy-Use",
            "ImpactSEGSPicker" or "SEGSPreview" or "DetailerForEachPipe" or "MaskToSEGS" or
            "SegmDetectorSEGS" or "BboxDetectorSEGS" or "ToBasicPipe" or "FaceDetailer" => "ComfyUI-Impact-Pack",
            "UltralyticsDetectorProvider" => "ComfyUI-Impact-Subpack",
            "UnetLoaderGGUF" or "UnetLoaderGGUFAdvanced" or "CLIPLoaderGGUF" or "DualCLIPLoaderGGUF" => "ComfyUI-GGUF",
            "PixaromaSeed" or "PixaromaSaveVideo" or "PixaromaGroupSwitch" or "PixaromaMonitor" or "PixaromaRunTimer" => "ComfyUI-Pixaroma",
            "ComfyUI-PerfectVideoResolution" => "ComfyUI-PerfectVideoResolution",
            "QwenVL_Unified" => "ComfyUI-QwenVL-Mod",
            // Built-in nodes from the bundled ComfyUI, including nodes.py and comfy_extras.
            // An installed custom node with the same key remains a competing candidate.
            "CLIPLoader" or "DualCLIPLoader" or "UNETLoader" or "VAELoader" or "LoraLoader" or
            "ConditioningZeroOut" or "LoadImage" or "ImageScale" or "ImageScaleBy" or "VAEEncode" or
            "LatentComposite" or "LatentUpscaleBy" or "SetLatentNoiseMask" or "EmptySD3LatentImage" or
            "LoadAudio" or "TrimAudioDuration" or "JoinImageWithAlpha" or "GetImageSize" or
            "BasicGuider" or "CFGGuider" or "RandomNoise" or "SamplerCustom" or "SamplerCustomAdvanced" or
            "CLIPTextEncodeFlux" or "FluxGuidance" or
            "AdjustBrightness" or "AdjustContrast" or "ComfyNotNode" or "ComfySwitchNode" or
            "LTXVAddGuide" or "LTXVConditioning" or "LTXVCropGuides" or "LTXVImgToVideoInplace" or
            "LTXVPreprocess" or "LTXVSeparateAVLatent" or "LTXVAudioVAEEncode" or "LTXVEmptyLatentAudio" or
            "FeatherMask" or "GrowMask" or "ImageToMask" or "InvertMask" or "MaskComposite" or
            "SolidMask" or "ThresholdMask" or "SAM3_Detect" or
            "TorchCompileModel" or "SaveImage" or "PreviewImage" or "EmptyLatentImage" or "KSampler" or "KSamplerAdvanced" or
            "KSamplerSelect" or "BasicScheduler" or "CLIPTextEncode" or "VAEDecode" or "CheckpointLoaderSimple" or
            "SaveAudioMP3" or "SaveAudioOpus" or "PreviewAudio" or "SaveWEBM" or "EmptyImage" or "ImageInvert" or
            "SaveAudio" or "SaveAnimatedPNG" or "SaveAnimatedWEBP" or
            "LoraLoaderModelOnly" or "ModelSamplingAuraFlow" => Core,
            _ => null
        };
    }

}

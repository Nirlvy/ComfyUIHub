using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace Hub;

public sealed record WorkflowScope(Dictionary<string, string> Files, Dictionary<string, string> Bindings,
    string[] Locked, string[] Protected, string[]? Selected = null, string[]? Candidates = null,
    Dictionary<string, string[]>? References = null);

internal sealed record IndexedFlow(string File, WorkflowGraph? Graph, string? Digest, string? Error);
internal sealed record WorkflowIndex(string Workspace, string Combination, IndexedFlow[] Files, string? Error)
{
    internal bool Complete => Error == null && Files.Length > 0 && Files.All(f => f.Error == null);

    // Preserve every installation association after a move or rename, including pre-batch records.
    internal static ILookup<string, string> ByDigest(WorkspaceItem item) =>
        (item.Active.WorkflowOrigins ?? []).SelectMany(pair =>
            (pair.Value.Files ?? []).Select(f => f.Digest).Append(pair.Value.Digest).Distinct()
                .Where(d => !string.IsNullOrEmpty(d)).Select(d => (digest: d, plugin: pair.Key)))
        .ToLookup(row => row.digest, row => row.plugin);

    internal WorkflowScope RemovalScope(WorkspaceItem item, Analysis inventory, CancellationToken token = default)
    {
        if (Error != null || Files.Any(f => f.Graph == null) || item.Id != Workspace || item.Current != Combination)
            throw new InvalidDataException(Error ?? "有工作流未能解析，已保留全部依赖。");
        var providers = new WorkflowProviders(item, inventory.Plugins);
        var origins = ByDigest(item);
        Dictionary<string, string[]> references = [];
        foreach (var file in Files)
        {
            token.ThrowIfCancellationRequested();
            HashSet<string> names = [.. origins[file.Digest!]];
            if (file.Graph!.LegacyGroups > 0) names.Add("?");
            // Include bypassed nodes and every possible provider. Runtime evidence may be stale.
            foreach (var node in file.Graph!.Nodes)
            {
                if (node.Type is "Note" or "MarkdownNote" or "Reroute" or "PrimitiveNode") continue;
                var match = providers.Resolve(node);
                names.UnionWith(match.Candidates);
                if ((match.Hint == null && match.Candidates.Length == 0) ||
                    (match.Issue != null && !match.VersionOnly && match.Candidates.Length < 2)) names.Add("?");
                foreach (var opt in node.Options)
                    if (opt.Value == null) names.Add("?");
                    else if (WorkflowCheck.Candidate(opt) is { } candidate)
                        names.Add(providers.Unique(candidate) ?? candidate);
            }
            references[file.File] = names.Order().ToArray();
        }
        return new(Files.ToDictionary(f => f.File, f => f.Digest!), item.Bindings ?? [], item.Locked ?? [],
                   item.Protected ?? [], References: references);
    }

    internal WorkflowScope Scope(WorkspaceItem item)
    {
        if (!Complete || item.Id != Workspace || item.Current != Combination)
            throw new InvalidDataException("工作区或工作流清单已变化，请重新分析。");
        return new(Files.ToDictionary(f => f.File, f => f.Digest!), item.Bindings ?? [], item.Locked ?? [], item.Protected ?? []);
    }

    // Ephemeral per-combination index. Re-read on demand; a timestamp alone cannot identify an external save.
    internal static WorkflowIndex Read(WorkspaceItem item, CancellationToken token)
    {
        List<IndexedFlow> rows = [];
        try
        {
            string root = Scanner.CheckedPath(Path.Combine(item.Active.Path, "ComfyUI", "user", "default", "workflows"));
            long bytes = 0;
            int nodes = 0, entries = 0;
            Stack<string> dirs = new([root]);
            while (dirs.TryPop(out var dir))
            {
                foreach (var path in Directory.EnumerateFileSystemEntries(Scanner.CheckedPath(dir)))
                {
                    token.ThrowIfCancellationRequested();
                    if (++entries > 5000 || rows.Count >= 1000)
                        throw new InvalidDataException("已达到目录扫描上限，未覆盖全部文件。");
                    var attrs = File.GetAttributes(path);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidDataException("目录包含链接，无法确认扫描范围。");
                    if ((attrs & FileAttributes.Directory) != 0) { dirs.Push(path); continue; }
                    if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
                    string file = Path.GetRelativePath(root, path).Replace('\\', '/');
                    try
                    {
                        var data = WorkflowFile.Read(path);
                        bytes += data.Length;
                        if (bytes > 128L * 1024 * 1024) throw new InvalidDataException("工作流总量超过 128 MiB。");
                        var graph = WorkflowGraph.Parse(data, token);
                        nodes += graph.Total;
                        if (nodes > 100000) throw new InvalidDataException("展开后超过十万个节点。");
                        rows.Add(new(file, graph, Convert.ToHexStringLower(SHA256.HashData(data)), null));
                    }
                    catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
                    {
                        rows.Add(new(file, null, null, ex is JsonException ? "JSON 格式异常或字段重复" : ex.Message));
                        if (bytes > 128L * 1024 * 1024 || nodes > 100000) throw;
                    }
                }
            }
            return new(item.Id, item.Current, rows.OrderBy(f => f.File).ToArray(), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return new(item.Id, item.Current, rows.ToArray(), ex.Message);
        }
    }
}

internal sealed record WorkflowAdvice(string[] References, string[] Missing, string[] Uncertain,
    string[] Candidates, string[] Retained, string[] Evidence, int CoreGaps = 0)
{
    internal string Summary => (CoreGaps == 0 ? "" : $"本体缺项 {CoreGaps} 项    ") +
        $"缺少依赖 {Missing.Length - CoreGaps} 项    待核对 {Uncertain.Length} 项    已关联插件 {References.Length} 个";

    internal static WorkflowAdvice Analyze(WorkspaceItem item, IndexedFlow[] files, Analysis inventory,
        bool complete, CancellationToken token, NodeRegistry? live = null)
    {
        var sources = new WorkflowProviders(item, inventory.Plugins);
        var corePin = item.Active.Sources.GetValueOrDefault("ComfyUI");
        var origins = WorkflowIndex.ByDigest(item);
        HashSet<string> references = [], missing = [], pending = [], retain = [];
        HashSet<string> coreGaps = [];
        var missingPlugins = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var conflicts = WorkflowCheck.ConflictingTypes(files.Where(f => f.Graph != null).SelectMany(f => f.Graph!.Nodes));
        List<string> lines = [];
        if (!complete) pending.Add("扫描不完整或目录为空");
        if (inventory.Notes.Length != 0) pending.Add("盘点提示 · " + inventory.Notes[0]);
        var enabled = inventory.Plugins.Where(p => p.Enabled).ToDictionary(p => p.Name);
        if (!enabled.Keys.ToHashSet().SetEquals(item.Active.Sources.Keys.Where(k => k != "ComfyUI")))
            pending.Add("实际插件和工作区清单不一致");
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            if (file.Graph is not { } graph) { pending.Add($"{file.File} · {file.Error}"); continue; }
            foreach (var name in origins[file.Digest!])
            {
                references.Add(name);
                if (lines.Count < 250) lines.Add($"{file.File}  ·  按补装记录保留  →  {name}");
            }
            var path = graph.Trace(null);
            void NoteCore(WorkflowNode node, WorkflowOption? option)
            {
                var review = WorkflowCoreReview.Inspect(corePin, node, option, live);
                if (review == null) return;
                string text = $"{file.File} · ComfyUI · {review.Title} · {review.Reason}";
                if (review.State == CoreSupport.Missing) coreGaps.Add(text);
                if (review.State == CoreSupport.Unknown) pending.Add(text);
                if (lines.Count < 250) lines.Add($"{text}  {node.Location}{WorkflowCheck.Origin(option)}");
            }
            if (graph.LegacyGroups > 0) pending.Add($"{file.File} · 旧版分组的参数覆盖需人工核对");
            if (path.Count == 0) pending.Add($"{file.File} · 未识别输出");
            foreach (var group in graph.Nodes.GroupBy(n => (n.Type, n.Package, n.Repository, n.Version, n.Skipped)))
            {
                var n = group.First();
                if (n.Type is "Note" or "MarkdownNote" or "Reroute" or "PrimitiveNode") continue;
                var match = sources.Resolve(n);
                var loc = $"{file.File}  {n.Location}  {n.Type}";
                foreach (var c in match.Candidates)
                    if (c != "ComfyUI") references.Add(c);
                string who = string.Join("、", match.Candidates);
                if (match.IsCore && !n.Skipped && !conflicts.Contains(n.Type))
                {
                    NoteCore(n, null);
                    foreach (var instance in group)
                        foreach (var opt in instance.Options) NoteCore(instance, opt);
                }
                if (match.Advisory && !match.IsCore)
                    pending.Add($"{file.File} · {who} 的版本或来源待核对，详见节点来源");
                else if (match.Issue != null && !match.IsCore) pending.Add($"{loc} · {match.Issue} {who}");
                if (conflicts.Contains(n.Type)) pending.Add($"{loc} · 同名节点声明了不同来源");
                if (match.Canvas) pending.Add($"{file.File} · {match.Hint} 前端控件需浏览器核对");
                if (match.Candidates.Length == 0)
                {
                    if (match.Hint == null || Guid.TryParse(n.Type, out _)) pending.Add($"{loc} · 来源不明");
                    else if (!n.Skipped && match.Issue == null && !conflicts.Contains(n.Type))
                    {
                        if (!missingPlugins.TryGetValue(match.Hint, out var uses)) missingPlugins[match.Hint] = uses = [];
                        uses.Add(file.File);
                    }
                    who = match.Hint ?? "未知";
                }
                var module = live?.Find(n.Type)?.Module;
                if (live != null && live.Find(n.Type) == null && !match.Canvas && !n.Skipped && !match.IsCore)
                    pending.Add($"{loc} · 本次服务未注册");
                if (module != null && module.StartsWith("custom_nodes.", StringComparison.Ordinal))
                {
                    string actual = module["custom_nodes.".Length..].Split('.')[0];
                    references.Add(actual);
                    if (!match.Candidates.Contains(actual)) pending.Add($"{loc} · 本次提供方 {actual} 与静态来源不一致");
                }
                if (lines.Count < 250)
                    lines.Add($"{loc}  ·  {(n.Skipped ? "旁路保留" : group.Any(x => path.Contains(x.Key)) ? "输出路径" : "其他节点")}  →  {who}"
                        + (n.Version == null ? "" : $"  [{n.Version}]")
                        + (module == null ? "" : $"  ·  本次注册 {module}"));
            }
            foreach (var n in graph.Nodes)
                foreach (var opt in n.Options)
                    if (opt.Value == null)
                    {
                        if (!n.Skipped) pending.Add($"{file.File}  {n.Location} · 动态选项 {opt.Field}");
                    }
                    else if (WorkflowCheck.Candidate(opt) is { } candidate)
                    {
                        if (sources.Unique(candidate) is { } name) references.Add(name);
                        var offered = live?.Find(n.Type)?.Options.GetValueOrDefault(opt.Field);
                        if (!n.Skipped && offered != null && !offered.Contains(opt.Value))
                            pending.Add($"{file.File}  {n.Location} · 当前服务缺少 {opt.Value}，请核对 {candidate}");
                        else if (!n.Skipped && offered == null && sources.Unique(candidate) == null)
                            pending.Add($"{file.File}  {n.Location} · {opt.Value} 候选 {candidate}，需服务确认");
                    }
        }
        foreach (var (plugin, uses) in missingPlugins)
            missing.Add($"{plugin}  ←  {string.Join("、", uses.Take(3))}" + (uses.Count > 3 ? $" 等 {uses.Count} 份" : ""));
        foreach (var package in inventory.Packages.Where(p => p.Owners.Any(references.Contains)))
        {
            var label = $"{package.Name} {package.Constraint}  ←  {string.Join("、", package.Owners.Where(references.Contains))}";
            if (package.Flags.Contains("未安装")) missing.Add($"Python 包 · {label}");
            if (package.Flags.Any(f => f is not ("满足已知要求" or "未安装")))
                pending.Add($"Python 包 · {label} · {package.Status}");
        }
        List<string> candidates = [];
        foreach (var (name, plugin) in enabled)
        {
            var packages = inventory.Packages.Where(p => p.Owners.Contains(name)).ToArray();
            if (packages.Length > 0)
                lines.Add($"{name}  →  " + string.Join("、", packages.Take(12).Select(p => $"{p.Name} {p.Version} · {p.Status}"))
                          + (packages.Length > 12 ? $" 等 {packages.Length} 个包" : ""));
            string? why = references.Contains(name) ? "已引用" :
                item.Protected?.Contains("plugin:" + name) == true ? "已保护" :
                item.Locked?.Contains(name) == true ? "已锁定" :
                !item.Active.Plan.Plugins.Contains(name) ? "共享模板" :
                !item.Active.Sources.TryGetValue(name, out var pin) || pin.Kind == "手动导入" ||
                string.IsNullOrEmpty(pin.Repo) ? "本地或来源未知" :
                !string.IsNullOrEmpty(plugin.KeepReason) ? plugin.KeepReason :
                plugin.NodeTypes is not { Length: > 0 } ? "无静态节点证据" :
                pending.Count > 0 || missing.Count > 0 || coreGaps.Count > 0 ? "分析有待确认项" : null;
            if (why != null) retain.Add($"{name} · {why}");
            else candidates.Add(name);
        }
        return new(references.Order().ToArray(), [.. coreGaps.Order(), .. missing.Order()], pending.Order().ToArray(),
            candidates.Order().ToArray(), retain.Order().ToArray(), lines.ToArray(), coreGaps.Count);
    }
}

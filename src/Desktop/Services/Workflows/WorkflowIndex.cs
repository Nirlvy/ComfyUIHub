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

    internal WorkflowScope RemovalScope(WorkspaceItem item, Analysis inventory)
    {
        if (Error != null || Files.Any(f => f.Graph == null) || item.Id != Workspace || item.Current != Combination)
            throw new InvalidDataException(Error ?? "有工作流未能解析，已保留全部依赖。");
        var providers = new WorkflowProviders(item, inventory.Plugins);
        Dictionary<string, string[]> references = [];
        foreach (var file in Files)
        {
            HashSet<string> names = [];
            // Include bypassed nodes and every possible provider. Runtime evidence may be stale.
            foreach (var node in file.Graph!.Nodes)
            {
                if (node.Type is "Note" or "MarkdownNote" or "Reroute" or "PrimitiveNode") continue;
                var match = providers.Resolve(node);
                names.UnionWith(match.Candidates);
                if (match.Hint == null && match.Candidates.Length == 0) names.Add("?");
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
    string[] Candidates, string[] Retained, string[] Evidence)
{
    internal string Summary => $"缺少候选 {Missing.Length}    待核对 {Uncertain.Length}    已关联插件 {References.Length}";

    internal static WorkflowAdvice Analyze(WorkspaceItem item, IndexedFlow[] files, Analysis inventory,
        bool complete, CancellationToken token, NodeRegistry? live = null)
    {
        var sources = new WorkflowProviders(item, inventory.Plugins);
        HashSet<string> references = [], missing = [], pending = [], retain = [];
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
            var path = graph.Trace(null);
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
                if (match.Issue != null) pending.Add($"{loc} · {match.Issue} {who}");
                if (match.Canvas) pending.Add($"{loc} · 前端控件需浏览器核对");
                if (match.Candidates.Length == 0)
                {
                    if (match.Hint == null || Guid.TryParse(n.Type, out _)) pending.Add($"{loc} · 来源不明");
                    else if (!n.Skipped) missing.Add($"{match.Hint}  ←  {loc}");
                    who = match.Hint ?? "未知";
                }
                var module = live?.Find(n.Type)?.Module;
                if (live != null && live.Find(n.Type) == null && !match.Canvas && !n.Skipped)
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
                    if (opt.Value == null) pending.Add($"{file.File}  {n.Location} · 动态选项 {opt.Field}");
                    else if (WorkflowCheck.Candidate(opt) is { } candidate)
                    {
                        if (sources.Unique(candidate) is { } name) references.Add(name);
                        else if (!n.Skipped) pending.Add($"{file.File}  {n.Location} · {opt.Value} 候选 {candidate}，需服务确认");
                    }
        }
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
                pending.Count > 0 || missing.Count > 0 ? "分析有待确认项" : null;
            if (why != null) retain.Add($"{name} · {why}");
            else candidates.Add(name);
        }
        return new(references.Order().ToArray(), missing.Order().ToArray(), pending.Order().ToArray(),
            candidates.Order().ToArray(), retain.Order().ToArray(), lines.ToArray());
    }
}

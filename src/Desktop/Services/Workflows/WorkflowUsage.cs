using System.Text;
using System.Text.RegularExpressions;

namespace Hub;

internal static class WorkflowUsage
{
    // Inventory exposes the plugin's requirement strings and the complete, resolved owner graph.
    // Only the distribution name is needed here. Specifiers, extras and markers are handled by Python.
    private static string Distribution(string requirement) =>
        Regex.Replace(Regex.Match(requirement, @"^[a-zA-Z0-9_.-]+").Value, @"[-_.]+", "-").ToLowerInvariant();

    private static string ShortList(string[] items, int limit = 10) =>
        string.Join("、", items.Take(limit).Select(s => s.Length <= 140 ? s : s[..137] + "…")) +
        (items.Length > limit ? $" 等 {items.Length} 项" : "");

    internal static string Describe(WorkspaceItem space, IndexedFlow[] files, Analysis inventory,
        bool complete, CancellationToken token, WorkflowAdvice? advice = null)
    {
        token.ThrowIfCancellationRequested();
        var valid = files.Where(f => f.Graph != null && f.Error == null).ToArray();
        complete &= valid.Length > 0 && valid.Length == files.Length;
        // Use the same candidate and retention rules as the copy and removal previews.
        advice ??= WorkflowAdvice.Analyze(space, files, inventory, complete, token);
        var scope = new WorkflowIndex(space.Id, space.Current, valid, null).RemovalScope(space, inventory, token);
        var byPlugin = scope.References!.SelectMany(pair => pair.Value.Select(name => (name, file: pair.Key)))
            .ToLookup(row => row.name, row => row.file);
        var packages = inventory.Packages.SelectMany(p => p.Owners.Select(owner => (owner, package: p)))
            .ToLookup(row => row.owner, row => row.package);
        var rev = space.Active;
        var manual = rev.Plan.Extra.ToHashSet();
        if (rev.Requested != null) manual.UnionWith(rev.Requested.Keys);
        var keep = (space.Protected ?? []).ToHashSet();
        bool IsManual(Package p) => manual.Contains(p.Name) || p.Owners.Any(o => o is "手动安装" or "额外保留");
        bool IsProtected(Package p) => keep.Contains("package:" + p.Name);
        string Label(Package p)
        {
            string reason = p.Problem ? p.Status : IsManual(p) ? "手动保留" : IsProtected(p) ? "已保护" :
                !rev.Packages.ContainsKey(p.Name) ? "共享环境" : p.Owners.Length > 1 ? "共用" : "";
            return reason.Length == 0 ? p.Name : $"{p.Name}（{reason}）";
        }

        var candidates = advice.Candidates.ToHashSet();
        bool uncertain = !complete || byPlugin.Contains("?") || advice.Uncertain.Length > 0 || advice.Missing.Length > 0;
        if (uncertain) candidates.Clear();
        var plugins = inventory.Plugins.Where(p => p.Enabled)
            .OrderByDescending(p => candidates.Contains(p.Name)).ThenBy(p => p.Name).ToArray();
        var summary = new StringBuilder();
        var details = new StringBuilder();
        int count = 0, displayed = 0;
        foreach (var plugin in plugins)
        {
            token.ThrowIfCancellationRequested();
            var name = plugin.Name;
            var uses = byPlugin[name].ToArray();
            var owned = packages[name].OrderByDescending(p => p.Problem)
                .ThenByDescending(p => rev.Packages.ContainsKey(p.Name)).ThenBy(p => p.Name).ToArray();
            bool candidate = candidates.Contains(name) && uses.Length == 0;
            if (candidate)
            {
                count++;
                // Protected packages can retain their children even when they are not explicit
                // roots in the scanned graph. Avoid counting those children as removable.
                bool unresolved = owned.Any(p => p.Problem ||
                    (rev.Packages.ContainsKey(p.Name) && (IsProtected(p) || manual.Contains(p.Name))
                     && !p.Owners.Any(o => o is "手动安装" or "额外保留")));
                var exclusive = owned.Where(p => p.Owners.Length == 1 && rev.Packages.ContainsKey(p.Name)
                    && !IsManual(p) && !IsProtected(p)).ToArray();
                if (count <= 24)
                {
                    string estimate = unresolved ? "需复核保留依赖，体积未知" : exclusive.Length == 0 ? "无独占私有包" :
                        $"独占私有包 {exclusive.Length} 个 · " +
                        (exclusive.Any(p => p.RecordBytes == null) ? "体积未知" :
                        Package.FormatSize(exclusive.Sum(p => p.RecordBytes!.Value))) + " · " + ShortList(exclusive.Select(p => p.Name).ToArray());
                    summary.AppendLine($"{name}  ·  {estimate}");
                }
            }
            if (details.Length >= 32000) continue;
            displayed++;
            List<string> reasons = [];
            if (keep.Contains("plugin:" + name)) reasons.Add("已保护");
            if (space.Locked?.Contains(name) == true) reasons.Add("已锁定");
            if (!rev.Plan.Plugins.Contains(name)) reasons.Add("共享模板");
            if (rev.Sources.GetValueOrDefault(name)?.Kind == "手动导入") reasons.Add("本地导入");
            details.AppendLine().Append(name);
            if (reasons.Count > 0) details.Append("  ·  ").AppendJoin("、", reasons);
            details.AppendLine(uses.Length == 0 ? "  ·  未见引用" : $"  ·  {uses.Length} 份工作流");
            if (uses.Length > 0) details.AppendLine("引用    " + ShortList(uses, 6));
            var direct = plugin.Requires.Select(Distribution).ToHashSet();
            var roots = owned.Where(p => direct.Contains(p.Name)).Select(Label).ToArray();
            var children = owned.Where(p => !direct.Contains(p.Name)).Select(Label).ToArray();
            if (owned.Length == 0) details.AppendLine("未发现可解析的包依赖");
            if (roots.Length > 0) details.AppendLine("直接    " + ShortList(roots));
            if (children.Length > 0) details.AppendLine("间接    " + ShortList(children));
        }
        if (displayed < plugins.Length) details.AppendLine($"仅展示前 {displayed} 个插件，完整依赖可在「Python 包」中查询。");
        if (count == 0) summary.AppendLine(uncertain ? "工作流或来源仍需核对，暂不建议精简。" : "暂无可建议精简的插件。");
        else
        {
            summary.Insert(0, $"未见引用，建议核对 {count} 个插件" + (count > 24 ? "（仅展示前 24 个）" : "") + "\n");
            summary.AppendLine("按独占私有包的安装记录估算。快照、历史和共享仓库仍保留，实际可释放空间取决于后续清理。");
        }
        if (manual.Count > 0) summary.AppendLine("手动安装或额外保留    " + ShortList(manual.Order().ToArray()));
        return summary.AppendLine().Append($"已启用插件 {plugins.Length} 个 · 引用包含旁路节点及同名候选")
            .AppendLine().Append(details).ToString().TrimEnd();
    }
}

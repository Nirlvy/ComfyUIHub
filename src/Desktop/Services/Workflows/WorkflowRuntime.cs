namespace Hub;

// Compare the configured runtime with saved selectors. This never imports a backend.
internal static class WorkflowRuntime
{
    internal static string Describe(RuntimeGroup group, Revision revision, LaunchProfile profile,
        IEnumerable<WorkflowGraph> graphs, HardwareReport? hardware, string? runtimeProblem)
    {
        string device = LaunchProfile.IsCpu(group) ? "cpu" : group.Device ?? group.Torch.Split('+').Last();
        var attention = LaunchProfile.AttentionOptions.GetValueOrDefault(profile.Attention, "未知");
        List<string> lines = [
            $"Python {group.Python}  ·  PyTorch {group.Torch}  ·  {HardwareReport.Label(device)}  ·  启动预设 {attention}"
        ];
        if (runtimeProblem != null) lines.Add(runtimeProblem);
        if (device.StartsWith("cu", StringComparison.Ordinal) && hardware?.Incompatible(device) is { } warning)
            lines.Add(warning);
        if (profile.Problem(group, revision) is { } issue) lines.Add(issue);
        var choices = graphs.SelectMany(g => g.Nodes)
            .Where(n => !n.Skipped && n.Type is "ModelAttentionBackend" or "BlockSparseAttention")
            .SelectMany(n => n.Options.Select(o => o.Value ?? "动态输入")).Distinct().Take(5).ToArray();
        if (choices.Length > 0)
        {
            lines.Add($"工作流注意力选项  ·  {string.Join("、", choices.Take(4))}{(choices.Length > 4 ? " 等" : "")}" +
                (device == "cpu" ? "。当前为 CPU 环境，请核对 GPU 专用选项。" : "。实际支持情况请在服务中核对。"));
        }
        return string.Join("\n", lines);
    }
}

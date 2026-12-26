namespace Hub;

internal enum CoreSupport { Unknown, Available, Missing }
internal sealed record CoreCapability(CoreSupport State, string? Version, string VerifiedVersion);

// Evidence about an official release's declarations, not what a running server registered.
// The caller resolves node ownership first and gives live /object_info evidence precedence.
internal static class WorkflowCoreCompatibility
{
    private static readonly Dictionary<(string Type, string? Field, string? Value), Version> FirstSeen = new();

    static WorkflowCoreCompatibility()
    {
        foreach (var (version, type, field, names) in WorkflowCoreData.Additions)
            foreach (string name in names)
                FirstSeen.Add(type == null ? (name, null, null) : (type, field, name), version);
    }

    internal static bool IsKnownNode(string type) => FirstSeen.ContainsKey((type, null, null));

    // No rule means no version advice. Unknown means the feature is known but the
    // workspace is outside the set of checked releases. Never compare workflow ver.
    internal static CoreCapability? Check(SourcePin? core, string type, WorkflowOption? option = null)
    {
        if (!FirstSeen.TryGetValue((type, option?.Field, option?.Value), out var minimum)) return null;
        var current = Release(core);
        var state = current == null ? CoreSupport.Unknown :
            current < minimum ? CoreSupport.Missing : CoreSupport.Available;
        return new(state, current == null ? null : $"v{current}", $"v{minimum}");
    }

    internal static string DisplayVersion(SourcePin? core)
    {
        if (Release(core) is { } release) return $"v{release}";
        if (core?.Label is { Length: > 0 and <= 32 } label &&
            Version.TryParse(label.StartsWith('v') ? label[1..] : label, out var declared) &&
            declared is { Build: >= 0, Revision: -1 }) return $"v{declared}（未核对）";
        return core?.Commit is { Length: 40 } commit && commit.All(char.IsAsciiHexDigit)
            ? $"{commit[..10]}（未核对）" : "未知";
    }

    private static Version? Release(SourcePin? core)
    {
        if (core is not { Kind: "GitHub" or "随附版本" } ||
            !string.Equals(core.Repo, "Comfy-Org/ComfyUI", StringComparison.OrdinalIgnoreCase)) return null;
        var label = core.Label ?? "";
        var commit = string.IsNullOrEmpty(core.Commit) ? label : core.Commit;
        if (!WorkflowCoreData.Releases.TryGetValue(commit, out var version)) return null;
        // A commit-only pin may display its own abbreviated hash. A conflicting
        // version label or a branch name is insufficient for an offline verdict.
        return label.Length == 0 || label == $"v{version}" || label == version.ToString() ||
            label.Length >= 7 && commit.StartsWith(label, StringComparison.OrdinalIgnoreCase) ? version : null;
    }
}

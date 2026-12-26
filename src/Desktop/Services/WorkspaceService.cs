using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Hub;

public sealed record WorkspaceRequest(string Parent, string Action, string? Name = null, string? Device = null,
    PlanOptions? Plan = null, string? Group = null, string? Workspace = null, string? Expected = null,
    string? Version = null, string? Wheel = null, bool Share = false,
    string? Python = null, string? Torch = null, NetworkSettings? Network = null,
    string? Component = null, string? Repo = null, string? Ref = null, string? Local = null,
    string? Review = null, bool? Locked = null, string? Job = null, string? Template = null,
    string? Note = null, BatchChoice[]? Choices = null, WorkflowTarget? Workflow = null, string? Artifact = null,
    WorkflowScope? Scope = null, bool ManageLocal = false, WorkflowBatch[]? Workflows = null);
public sealed record NetworkSettings(string Mode, string Proxy, string? Task = null,
    string[]? PypiMirrors = null, string[]? TorchMirrors = null);
public sealed record Transfer(string Stage, string Item, string Source, long Offset, long Size,
    int Done, int Total, long Received, long Speed);

public sealed record RuntimeGroup(string Id, string Name, string Source, string Python, string Torch,
    string PythonId, string TorchId, string CommonId, PlanOptions Plan, Dictionary<string, string> Packages,
    long SharedBytes, string? AddonsId, long AddonsBytes, string? Device, SourcePin? CorePin = null, string? Family = null,
    bool Variant = false)
{
    public string Core => CorePin?.Label ?? Source.Replace("ComfyUI ", "v");
    public string Label => $"Python {Python}  ·  PyTorch {Torch}" +
        (Plan.Plugins.Length > 0 ? "  ·  附 " + string.Join(" / ", Plan.Plugins) : "");
}
public sealed record Revision(string Id, string Group, string Path, PlanOptions Plan, Dictionary<string, string> Packages,
    string Created, long PrivateBytes, string Manifest, Dictionary<string, SourcePin> Sources, string? Reason,
    TrialResult? Trial = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RevisionId = null,
    Dictionary<string, string>? Requested = null, Dictionary<string, WorkflowOrigin>? WorkflowOrigins = null)
{
    [JsonIgnore] public string Declaration => RevisionId ?? Id;
    public string Label => $"{Created}   {Reason?.Replace("切换基础组", "切换运行环境") ?? "历史版本"}";
}
public sealed record WorkspaceItem(string Id, string Name, string Current, Revision[] Versions, LocalSnapshot[]? Snapshots,
    Dictionary<string, string>? Bindings, string[]? Locked, Dictionary<string, string>? LegacyAssets,
    string[]? Protected = null)
{
    public Revision Active => Versions.Single(v => v.Id == Current);
}
public sealed record SourcePin(string Repo, string Commit, string Label, string Digest, string Kind);
public sealed record ReleaseOption(string Label, string Commit, string Date, string Description)
{
    public string Title => $"{Label}    {Date}    {Description}";
}
public sealed record MatchInfo(string Name, string Repo, string Label, string Registry, int Downloads)
{
    public string Title => $"{Label}    {Repo}    {Downloads:N0} 次下载";
}
public sealed record ChangeReview(string Id, string Component, SourcePin Source, SourcePin? Original,
    string Suggestion, string Warning, string[] Packages, long DownloadBytes,
    int Added, int Removed, int Changed, string[] Files);
public sealed record LocalSnapshot(string Id, string Title, string Created, string Revision,
    bool Manual, long Size, int Files, string Content, string Digest,
    Dictionary<string, string>? Bindings, string[]? Locked, string? Note = null, string[]? Protected = null)
{
    public string Label => $"{(Manual ? "手动" : "自动")}   {Created}    {Title}";
    public string Kind => Manual ? "手动" : "自动";
    public string When => Created.Length > 16 ? Created[..16] : Created;
    public string ShortId => Id[..Math.Min(8, Id.Length)];
    public string Stamp => $"{Created}  ·  {ShortId}";
}
public sealed record SnapshotRow(string Label, string Before, string After, string[] Changes, int Count)
{
    public bool Changed => Count > 0;
    public string Detail => string.Join("\n", Changes) + (Count > Changes.Length ? $"\n共 {Count} 条，仅显示前 {Changes.Length} 条" : "");
}
public sealed record SnapshotCheck(string Id, bool ArchiveOk, bool SharedOk, string[] Issues, string[] Warnings,
    long Required, long Available, SnapshotRow[] Rows, long CopyRequired, string[] CopyIssues);
public sealed record TrialOption(string Type, string Field, string Value);
public sealed record WorkflowTarget(string File, string Digest, string[] Nodes, TrialOption[] Options, int Pending);
public sealed record BatchChoice(string Component, string? Repo, string? Ref, string? Local,
    string[] Nodes, TrialOption[] Options, bool Canvas);
public sealed record TrialResult(string File, string Digest, int Registered, int Matched, int Options,
    int Extensions, string[] Missing, int Pending);
public sealed record BatchPlugin(string Component, SourcePin Source, string Suggestion, string[] Requires)
{
    public string Details => $"{Origin}\nSHA-256   {Source.Digest}\n" + string.Join("\n", Requires);
    public string Origin => Source.Repo.Length > 0 ? $"{Source.Repo}  ·  {Source.Label}" :
        $"本地副本  ·  {Source.Digest[..10]}" + (Suggestion.Length > 0 ? $"  ·  {Suggestion}" : "");
}
public sealed record BatchPackage(string Name, string Version, bool Added, long Size, string[] Owners, string[] Requires)
{
    public string Detail => Owners.Length > 0 ? string.Join("、", Owners) : "间接依赖，安装后可查看依赖链";
    public string Rules => string.Join("\n", Requires);
    public string State => Added ? "新增" : "已安装";
}
public sealed record BatchReview(string Id, BatchPlugin[] Plugins, BatchPackage[] Packages, string[] Warnings,
    string[] Issues, long DownloadBytes, long Required);
public sealed record CacheInfo(int Files, long Size, int Partial);
public sealed record PackageDelta(string Name, string Before, string After, bool Cached)
{
    [JsonIgnore] public string Summary => string.IsNullOrEmpty(After) ? "移出  " + Before :
        (Before.Length == 0 ? "新增  " : Before + "  →  ") + After + (Cached ? "    本地复用" : "");
}
public sealed record PackageReview(string Id, string Name, string Request, string Installed, string Target,
    bool Shared, bool Remove, string[] Owners, PackageDelta[] Changes, long DownloadBytes, long Required,
    string[] Possible);
public sealed record RepositoryItem(string Kind, string Key, string Name, string Version, string Origin, long Size,
    string[] Current, string[] History, string[] Snapshots, string[] Protected, bool Bundled, bool Removable,
    bool SharedArchive = false)
{
    [JsonIgnore] public string InUse => Current.Length > 0 ? string.Join("、", Current) :
        History.Length > 0 || Snapshots.Length > 0 ? "仅历史引用" : "未选用";
    [JsonIgnore] public string State => Bundled ? "随附" : Protected.Length > 0 ? "已保留" :
        Removable ? "可移除" : Size > 0 ? "已入库" : Key.Length > 0 ? "归档缺失" : "已安装";
    [JsonIgnore] public string SizeText => Size == 0 ? "—" : Package.FormatSize(Size);
    [JsonIgnore] public string VersionText => Version == "本地副本" && Key.Length > 8 ? "本地 · " + Key[..8] : Version;
    [JsonIgnore] public string References => $"{History.Length} / {Snapshots.Length}";
}
public sealed record RepositorySpace(long Current, long History, long Shared, long Snapshots, long Archives, long Reclaimable);
public sealed record RepositoryInfo(RepositoryItem[] Items, int Pending, RepositorySpace? Space = null);
public sealed record WorkflowBatch(string File, string Digest, BatchChoice[] Choices);
public sealed record OriginFile(string File, string Digest);
public sealed record WorkflowOrigin(string File, string Digest, string[] Packages, OriginFile[]? Files = null);
public sealed record RemovalReview(string Id, string[] Plugins, string[] Packages, string[] Retained);
public sealed record QueryResult(ReleaseOption[]? Options, string? Warning, MatchInfo[]? Matches,
    ChangeReview? Review, CacheInfo? Cache, BatchReview? Batch = null, SnapshotCheck? SnapshotCheck = null,
    PackageReview? Package = null, RepositoryInfo? Repository = null, RemovalReview? Removal = null);
public sealed record Catalog(RuntimeGroup[] Groups, WorkspaceItem[] Workspaces,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] QueryResult? Result = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Receipts = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, SourcePin>? Cores = null);

internal static class WorkspaceService
{
    internal static Transfer? ProgressLine(string line)
    {
        if (!line.StartsWith("@hub ", StringComparison.Ordinal)) return null;
        try
        {
            var value = JsonSerializer.Deserialize<Transfer>(line[5..], Scanner.Json);
            return value is { Stage: not null, Item: not null, Source: not null } ? value : null;
        }
        catch (JsonException) { return null; }
    }

    public static async Task<Catalog> Execute(WorkspaceRequest request, CancellationToken ct, Func<Transfer, Task> publish)
    {
        var parent = Scanner.CheckedPath(request.Parent);
        if (!Directory.Exists(parent)) throw new InvalidDataException("找不到应用所在目录。");
        if (request.Action == "upgrade")
            Scanner.CheckedPath(request.Wheel ?? "");

        if (request.Local != null) Scanner.CheckedPath(request.Local);
        foreach (var choice in (request.Choices ?? []).Concat((request.Workflows ?? []).SelectMany(f => f.Choices)))
            if (choice.Local != null) Scanner.CheckedPath(choice.Local);
        string home = Path.Combine(AppContext.BaseDirectory, "analysis");
        var info = new ProcessStartInfo(Path.Combine(home, "python.exe"))
        {
            WorkingDirectory = home, UseShellExecute = false, CreateNoWindow = true,
            ArgumentList = { "-I", "-B", "-X", "utf8", Path.Combine(home, "workspace.py") },
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        info.Environment.Clear();
        foreach (var key in new[] { "SystemRoot", "WINDIR", "TEMP", "TMP", "COMSPEC", "SystemDrive",
                                    "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE" })
            info.Environment[key] = Environment.GetEnvironmentVariable(key);
        info.Environment["PATH"] = Environment.SystemDirectory;
        using var child = Process.Start(info) ?? throw new IOException("无法启动工作区工具。");
        using var stop = ct.Register(() => Ipc.Stop(child));
        var output = child.StandardOutput.ReadToEndAsync(ct);
        var error = new StringBuilder();
        try
        {
            var payload = JsonSerializer.Serialize(request with { Parent = parent }, Scanner.Json);
            if (Encoding.UTF8.GetByteCount(payload) >= 1024 * 1024)
                throw new InvalidDataException("工作流检查内容过大，请减少单次选择的插件数。");
            await child.StandardInput.WriteLineAsync(payload);
            child.StandardInput.Close();
            while (await child.StandardError.ReadLineAsync(ct) is { } line)
            {
                if (ProgressLine(line) is { } update)
                    await publish(update);
                else if (error.Length < 16384) error.AppendLine(line);
            }
            await child.WaitForExitAsync(ct);
            if (child.ExitCode != 0) throw new InvalidDataException(error.ToString().Trim());
            return JsonSerializer.Deserialize<Catalog>(await output, Scanner.Json) ??
                   throw new InvalidDataException("工作区记录缺失，请刷新。");
        }
        finally { Ipc.Stop(child); }
    }
}

#if DEBUG
using System.IO;
using System.Text;
using System.Text.Json;

namespace Hub;

public partial class MainWindow
{
    private static void WorkflowIndexChecks()
    {
        using var temp = new TempFixture();
        var root = temp.Root;
        var pin = new SourcePin("author/alpha", "abcdef01", "v1", "digest", "GitHub");
        var rev = new Revision("v", "g", root, new(["alpha", "beta"], [], true), [], "", 0, "",
            new() { ["ComfyUI"] = pin with { Repo = "core/ComfyUI" }, ["alpha"] = pin,
                ["beta"] = pin with { Repo = "b/beta" } }, null);
        var space = new WorkspaceItem("S", "测试", "v", [rev], null, null, null, null);
        Plugin Make(string name, string type) => new(name, "GitHub", true, "", "", "", [], [], [type], "");
        var inv = new Analysis(1, [Make("alpha","Same"), Make("beta","Extra")], [], []);
        var folder = Path.Combine(root,"ComfyUI/user/default/workflows");
        Directory.CreateDirectory(Path.Combine(folder, "video"));
        WorkflowIndex Read() => WorkflowIndex.Read(space, default);
        WorkflowAdvice Check(WorkflowIndex index, Analysis? data = null) =>
            WorkflowAdvice.Analyze(space, index.Files, data ?? inv, index.Complete, default);
        Require(!Read().Complete && Check(Read()).Candidates.Length == 0, "Empty folder offered removals");
        var api = Path.Combine(folder,"api.json");
        const string prompt = """{"prompt":{"1":{"class_type":"Same","inputs":{}},"2":{"class_type":"SaveImage","inputs":{"images":["1",0]}}}}""";
        File.WriteAllText(api, prompt);
        var first = Read();
        Require(first.Files.Single().Graph!.Api && Check(first).References.SequenceEqual(["alpha"])
            && Check(first).Candidates.SequenceEqual(["beta"]), "API envelope and single provider");
        var ambiguous = inv with { Plugins = [Make("alpha","Same"), Make("beta","Same")] };
        var missingPackage = new Package("paint", "", "未安装", ["未安装"], ">=2", [], ["alpha"], [], null);
        var needs = Check(first, inv with { Packages = [missingPackage] });
        Require(needs.Missing.Single().Contains("paint") && needs.Candidates.Length == 0, "Dependency gap");
        var newer = space with { Locked = ["beta"] };
        Require(WorkflowAdvice.Analyze(newer, first.Files, inv, true, default).Candidates.Length == 0, "Lock ignored");
        var conflict = Check(first,ambiguous);
        Require(conflict.References.Length == 2 && conflict.Candidates.Length == 0 &&
            conflict.Uncertain.Any(x => x.Contains("同名")), "Conflicting static sources");
        var registry = NodeRegistry.Parse("""{"Same":{"input":{},"python_module":"custom_nodes.beta"},"SaveImage":{"input":{},"output_node":true}}"""u8.ToArray());
        var check = WorkflowCheck.Analyze(first.Files[0].Graph!, space, registry, ambiguous.Plugins);
        Require(check.Findings.Any(f => f.Evidence.Contains("本次注册 custom_nodes.beta") && f.Search == null)
            && !WorkflowCheck.Analyze(first.Files[0].Graph!, space, null, ambiguous.Plugins)
                .Findings.Any(f => f.Evidence.Contains("本次注册")), "Live evidence crossed into static results");
        var sub = Path.Combine(folder,"video/api.json");
        File.WriteAllText(sub, """{"nodes":[{"id":1,"type":"sub"}],"definitions":{"subgraphs":[{"id":"sub","nodes":[{"id":2,"type":"Extra"},{"id":3,"type":"SaveAudioMP3"}]}]}}""");
        var both=Read();
        Require(both.Complete && both.Files.Length==2 && Check(both).References.Length==2 &&
            Check(both).Evidence.Any(s=>s.Contains("video/api.json") && s.Contains("#1 › #2")), "Folder union or subgraph source");
        File.WriteAllText(sub,"{");
        Require(!Read().Complete && Check(Read()).Candidates.Length == 0, "Invalid JSON offered removals");
        File.Delete(sub);
        var time=File.GetLastWriteTimeUtc(api);
        File.WriteAllText(api, prompt.Replace("Same","Else"));
        File.SetLastWriteTimeUtc(api,time);
        Require(Read().Files[0].Digest!=first.Files[0].Digest && Check(Read()).Uncertain.Length!=0, "Stale digest");
        File.WriteAllText(api, """{"nodes":[{"id":1,"type":"Same","properties":{"cnr_id":"alpha","ver":"2"}},{"id":2,"type":"SaveImage"}]}""");
        Require(Check(Read()).Uncertain.Any(s=>s.Contains("版本")), "Version mismatch");
        File.WriteAllText(api, """{"1":{"class_type":"Same"},"1":{"class_type":"Extra"}}""");
        Require(!Read().Complete,"Duplicate JSON key");
        File.WriteAllText(api, """{"nodes":[],"1":{"class_type":"Same"}}""");
        Require(!Read().Complete,"Mixed API and canvas");
        try { first.Scope(space with { Current="next" }); throw new Exception("Stale index accepted"); }
        catch (InvalidDataException) {}
        using var cancel=new CancellationTokenSource();
        cancel.Cancel();
        try { WorkflowIndex.Read(space,cancel.Token); throw new Exception("Index cancellation ignored"); }
        catch (OperationCanceledException) {}
    }

    private sealed class TempFixture : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("hub-workflow-").FullName;
        public void Dispose() => Directory.Delete(Root,true);
    }
}
#endif

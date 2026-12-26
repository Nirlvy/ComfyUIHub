using System.Text;

namespace Hub;

internal static class UsageChecks
{
    internal static void Run()
    {
        static Plugin PluginRow(string name, string node, params string[] requires) =>
            new(name, "GitHub", true, "1", "", "test/" + name, ["requirements.txt"], requires, [node]);
        static Package Pkg(string name, long? bytes, params string[] owners) =>
            new(name, "1", "满足已知要求", ["满足已知要求"], "", [], owners, [], bytes);
        static IndexedFlow Flow(string file, string json) =>
            new(file, WorkflowGraph.Parse(Encoding.UTF8.GetBytes(json)), file, null);
        static void Check(bool ok, string subject)
        {
            if (!ok) throw new InvalidOperationException("Workflow usage · " + subject);
        }

        Plugin[] plugins = [PluginRow("Brush", "Paint", "common", "keep"),
            PluginRow("Cinema", "Film", "Codec_Kit[media]>=1", "common", "torch", "manual"),
            PluginRow("Locked", "Spare")];
        Package[] packages = [Pkg("codec-kit", 1024, "Cinema"), Pkg("child", 2048, "Cinema"),
            Pkg("common", 4096, "Brush", "Cinema"), Pkg("torch", 8192, "Cinema"),
            Pkg("manual", 16384, "Cinema", "手动安装"), Pkg("keep", 512, "Brush")];
        var data = new Analysis(1, plugins, packages, []);
        var pins = plugins.ToDictionary(p => p.Name, p => new SourcePin(p.Repository, "", "1", "", p.Kind));
        pins["ComfyUI"] = new("test/core", "", "1", "", "GitHub");
        var rev = new Revision("r", "g", "", new(["Brush", "Cinema", "Locked"], ["manual"], true),
            packages.Where(p => p.Name != "torch").ToDictionary(p => p.Name, p => p.Version),
            "", 0, "", pins, "");
        var space = new WorkspaceItem("id", "test", "r", [rev], null, null, ["Locked"], null, ["package:keep"]);
        var a = Flow("one/a.json", """{"nodes":[{"id":1,"type":"Paint","mode":4},{"id":2,"type":"SaveImage"}]}""");
        var b = Flow("two/a.json", """{"1":{"class_type":"Paint"},"2":{"class_type":"SaveImage"}}""");
        string Describe(Analysis inventory) => WorkflowUsage.Describe(space, [a, b], inventory, true, default);
        string text = Describe(data);
        Check(text.Contains("one/a.json、two/a.json") && text.Contains("Locked  ·  已锁定"), "API, bypass and lock");
        Check(text.Contains("直接    codec-kit") && text.Contains("间接    child"), "direct and indirect");
        Check(text.Contains("common（共用）") && text.Contains("manual（手动保留）") &&
              text.Contains("keep（已保护）") && text.Contains("torch（共享环境）"), "retention reasons");
        Check(text.Contains("Cinema  ·  独占私有包 2 个 · " + Package.FormatSize(3072)), "size excludes shared and manual");
        Check(Describe(data with { Packages = packages.Select(p => p.Name == "child" ? p with { RecordBytes = null } : p)
            .ToArray() }).Contains("体积未知"), "unknown bytes");
        Check(WorkflowUsage.Describe(space with { Protected = ["package:codec-kit"] }, [a, b], data, true, default)
            .Contains("Cinema  ·  需复核保留依赖，体积未知"), "protected root retains children");
        var origin = new WorkflowOrigin("previous.json", "previous", [], [new("before-rename.json", a.Digest!)]);
        var moved = rev with { WorkflowOrigins = new() { ["Cinema"] = origin } };
        var renamed = space with { Versions = [moved] };
        var advice = WorkflowAdvice.Analyze(renamed, [a, b], data, true, default);
        var scope = new WorkflowIndex(space.Id, space.Current, [a, b], null).RemovalScope(renamed, data);
        Check(advice.References.Contains("Cinema") && !advice.Candidates.Contains("Cinema") &&
            scope.References![a.File].Contains("Cinema") && !scope.References[b.File].Contains("Cinema") &&
            !WorkflowUsage.Describe(renamed, [a, b], data, true, default, advice).Contains("独占私有包"),
            "renamed batch origin");
        var ambiguous = PluginRow("Cinema", "Paint");
        Check(!Describe(data with { Plugins = [plugins[0], ambiguous, plugins[2]] }).Contains("独占私有包"),
            "ambiguous provider");
        Check(!WorkflowUsage.Describe(space, [a, new("bad.json", null, null, "error")], data, false, default)
            .Contains("独占私有包"), "incomplete scan");
    }
}

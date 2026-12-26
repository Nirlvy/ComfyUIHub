using System.IO;
using System.Text;
using System.Text.Json;

namespace Hub;

internal static class WorkflowEffectiveChecks
{
    internal static readonly SourcePin Core041 =
        new("Comfy-Org/ComfyUI", "98cc0bf84b7cb1383654c5b402e7612d875d6d22", "v0.41.0", "", "随附版本");
    internal static readonly SourcePin Core042 =
        new("Comfy-Org/ComfyUI", "355cd6b14c92c19ac3188fe528e47a3f21ef5178", "v0.42.0", "", "GitHub");

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidDataException(message);
    }

    private static WorkflowGraph Read(string json) => WorkflowGraph.Parse(Encoding.UTF8.GetBytes(json));

    private static WorkflowOption Option(WorkflowGraph graph, string key, string field = "scheduler") =>
        graph.Nodes.Single(n => n.Key == key).Options.Single(o => o.Field == field);

    private static WorkspaceItem Workspace(SourcePin core)
    {
        var revision = new Revision("v", "g", "", new([], [], true), [], "", 0, "", new() { ["ComfyUI"] = core }, null);
        return new("w", "test", "v", [revision], null, null, null, null);
    }

    internal static void Run()
    {
        Instances(Workspace(Core041));
        Connections(Workspace(Core041));
        NumericParameters();
        Compatibility(Core041, Core042);
        VideoWriter(Workspace(Core042));
    }

    private static void VideoWriter(WorkspaceItem space)
    {
        var both = Read("""
            {"nodes":[{"id":7,"type":"PixaromaSaveVideo","mode":4,"properties":{"cnr_id":"ComfyUI-Pixaroma"}},
                      {"id":8,"type":"PixaromaSaveVideo","properties":{"cnr_id":"ComfyUI-Pixaroma","ver":"unverified"}}]}
            """);
        var result = WorkflowCheck.Analyze(both, space, null);
        Check(result.EncoderUse == "#8" && WorkflowChoice.Merge(result.Findings.Select(f => new WorkflowChoice(f)))
            is [{ Component: "ComfyUI-Pixaroma" }], "The tool is not a plugin or a bypassed node");
        var off = Read("""{"nodes":[{"id":1,"type":"PixaromaSaveVideo","mode":4,"properties":{"cnr_id":"ComfyUI-Pixaroma"}}]}""");
        var fork = Read("""{"nodes":[{"id":2,"type":"PixaromaSaveVideo","properties":{"cnr_id":"other"}}]}""");
        var unknown = Read("""{"1":{"class_type":"PixaromaSaveVideo","inputs":{}}}""");
        Check(new[] { off, fork, unknown }.All(g => WorkflowCheck.Analyze(g, space, null).EncoderUse == null),
            "Bypass or unconfirmed source should not prompt for tools");
        var other = NodeRegistry.Parse("""{"PixaromaSaveVideo":{"python_module":"custom_nodes.other","input":{}}}"""u8.ToArray());
        Check(WorkflowCheck.Analyze(both, space, other).EncoderUse == null, "Wrong live provider");
    }

    private static void Instances(WorkspaceItem space)
    {
        // The instance may expose fewer input sockets than saved widget values.
        var graph = Read("""
            {"nodes":[
              {"id":105,"type":"video","inputs":[{"name":"width","link":null}],
               "widgets_values":[640,"private text",8,"euler","beta57"],
               "widgets_values_named":{"scheduler":"beta57","sampler_name":"euler"}},
              {"id":106,"type":"video","widgets_values_named":{"scheduler":"normal","sampler_name":"heun"}},
              {"id":107,"type":"video","widgets_values":{"scheduler":"simple","sampler_name":"euler"}},
              {"id":108,"type":"video","widgets_values":[640,"",8,"euler","beta57"],
               "widgets_values_named":{"scheduler":"simple","sampler_name":"euler"}}],
             "definitions":{"subgraphs":[{"id":"video","inputs":[
               {"name":"width","type":"INT"},{"name":"prompt","type":"STRING"},{"name":"steps","type":"INT"},
               {"name":"sampler_name","type":"COMBO","linkIds":[453]},{"name":"scheduler","type":"COMBO","linkIds":[454]}],
              "nodes":[{"id":9,"type":"BasicScheduler","inputs":[{"name":"scheduler","link":454}],
                        "widgets_values":["simple",8,1],"widgets_values_named":{"scheduler":"simple"}},
                       {"id":155,"type":"KSamplerSelect","inputs":[{"name":"sampler_name","link":453}],"widgets_values":["euler"]}],
              "links":[{"id":454,"origin_id":-10,"origin_slot":4,"target_id":9,"target_slot":0},
                       {"id":453,"origin_id":-10,"origin_slot":3,"target_id":155,"target_slot":0}]}]}}
            """);
        Check(Option(graph, "105/9") is { Value: "beta57", External: true } &&
              Option(graph, "106/9").Value == "normal" && Option(graph, "106/155", "sampler_name").Value == "heun" &&
              Option(graph, "107/9").Value == "simple" && Option(graph, "108/9").Value == null, "Per-instance selector precedence");
        var report = WorkflowCheck.Analyze(graph, space, null);
        var evidence = report.Findings.Single(x => x.Search == "RES4LYF").Evidence;
        Check(evidence.Contains("#105") && !evidence.Contains("#108") && !JsonSerializer.Serialize(report).Contains("private text"),
            "Only the selected option may become a plugin suggestion");
        var choices = WorkflowChoice.Merge(report.Findings.Select(x => new WorkflowChoice(x) { Picked = true }));
        Check(choices is [{ Component: "RES4LYF", Options: [{ Type: "BasicScheduler", Field: "scheduler", Value: "beta57" }] }],
            "The install plan must contain the effective scheduler");

        // An older proxy list mixes internal controls with named inputs in a different order.
        var proxy = Read("""
            {"nodes":[
              {"id":1,"type":"stage","widgets_values":[null,null,20,4,"heun"],
               "properties":{"proxyWidgets":[["3","noise_seed"],["3","control_after_generate"],["-1","steps"],["-1","cfg"],["-1","sampler_name"]]}},
              {"id":2,"type":"stage","widgets_values":["euler",10,1]},
              {"id":3,"type":"direct","widgets_values":["normal"],"properties":{"proxyWidgets":[["5","scheduler"]]}}],
             "definitions":{"subgraphs":[
              {"id":"stage","inputs":[{"name":"model","type":"MODEL"},{"name":"sampler_name","type":"COMBO","linkIds":[10]},
                {"name":"steps","type":"INT"},{"name":"cfg","type":"FLOAT"}],
               "nodes":[{"id":3,"type":"RandomNoise"},
                        {"id":4,"type":"KSamplerSelect","inputs":[{"name":"sampler_name","link":10}],"widgets_values":["dpm_2"]}],
               "links":[[10,-10,1,4,0]]},
              {"id":"direct","nodes":[{"id":5,"type":"BasicScheduler","widgets_values":["beta57"]}]}]}}
            """);
        Check(Option(proxy, "1/4", "sampler_name").Value == "heun" && Option(proxy, "2/4", "sampler_name").Value == "euler" &&
              Option(proxy, "3/5") is { Value: "normal", External: true }, "Proxy mapping and compact input list");
    }

    private static void Connections(WorkspaceItem space)
    {
        const string wired = """
            {"nodes":[
              {"id":1,"type":"outer","widgets_values":["beta57"],"inputs":[{"name":"plan","link":2}]},
              {"id":2,"type":"Reroute","inputs":[{"name":"","link":1}]},
              {"id":3,"type":"PrimitiveNode","widgets_values":["normal"]}],
             "links":[[1,3,0,2,0],[2,2,0,1,0]],
             "definitions":{"subgraphs":[
              {"id":"outer","inputs":[{"name":"plan","type":"COMBO","linkIds":[4]}],
               "nodes":[{"id":5,"type":"inner","inputs":[{"name":"option","link":4}],"widgets_values":["beta57"]}],
               "links":[[4,-10,0,5,0]]},
              {"id":"inner","inputs":[{"name":"option","type":"COMBO","linkIds":[6]}],
               "nodes":[{"id":7,"type":"BasicScheduler","inputs":[{"name":"scheduler","link":6}],"widgets_values":["beta57"]}],
               "links":[[6,-10,0,7,0]]}]}}
            """;
        var graph = Read(wired);
        Check(Option(graph, "1/5/7") is { Value: "normal", External: true, Linked: true },
            "Nested link should beat cached instance and node values");
        var dynamic = Read(wired.Replace("PrimitiveNode", "easy showAnything").Replace("normal", "beta57"));
        Check(Option(dynamic, "1/5/7").Value == null &&
              !WorkflowCheck.Analyze(dynamic, space, null).Findings.Any(x => x.Search == "RES4LYF"),
            "A dynamic node's cached text is not a scheduler dependency");
        var index = new WorkflowIndex(space.Id, space.Current,
            [new("known.json", graph, "a", null), new("dynamic.json", dynamic, "b", null)], null);
        var refs = index.RemovalScope(space, new(1, [], [], [])).References!;
        Check(!refs["known.json"].Contains("RES4LYF") && refs["dynamic.json"].Contains("?"),
            "Unknown connected selectors must keep cleanup conservative");

        // Trace the requested output slot, even when its sibling exports a different constant.
        var exported = Read("""
            {"nodes":[{"id":7,"type":"BasicScheduler","inputs":[{"name":"scheduler","link":9}],"widgets_values":["beta57"]},
                      {"id":3,"type":"pair"}],
             "links":[[9,3,1,7,0]],
             "definitions":{"subgraphs":[{"id":"pair","nodes":[
                {"id":1,"type":"PrimitiveNode","widgets_values":["beta57"]},
                {"id":2,"type":"PrimitiveNode","widgets_values":["normal"]}],
                "links":[[1,1,0,-20,0],[2,2,0,-20,1]]}]}}
            """);
        Check(Option(exported, "7") is { Value: "normal", Linked: true }, "Wrong subgraph output slot");

        // Instance sockets omit the flag. Definition slot 1 is the first visible image,
        // not the second one. Only the first output reaches SaveImage.
        var hidden = Read("""
            {"nodes":[{"id":1,"type":"LoadImage"},{"id":2,"type":"LoadImage"},
                      {"id":3,"type":"pair","widgets_values":[true],"inputs":[
                         {"name":"main","link":100},{"name":"spare","link":101}]},
                      {"id":4,"type":"SaveImage"}],
             "links":[[100,1,0,3,0],[101,2,0,3,1],[102,3,0,4,0]],
             "definitions":{"subgraphs":[{"id":"pair","inputs":[
                {"name":"flag","type":"BOOLEAN"},{"name":"main","type":"IMAGE","linkIds":[5]},
                {"name":"spare","type":"IMAGE","linkIds":[6]}],
                "nodes":[{"id":10,"type":"ImageInvert"},{"id":11,"type":"ImageInvert"}],
                "links":[[5,-10,1,10,0],[6,-10,2,11,0],[7,10,0,-20,0],[8,11,0,-20,1]]}]}}
            """);
        var path = hidden.Trace(null);
        Check(path.Contains("1") && path.Contains("3/10") && !path.Contains("2") && !path.Contains("3/11"),
            "A hidden widget shifted the required subgraph input to its unused sibling");

        var api = Read("""
            {"prompt":{
                "1":{"class_type":"BasicScheduler","inputs":{"scheduler":["3",0]}},
                "2":{"class_type":"BasicScheduler","inputs":{"scheduler":["4",0]}},
                "3":{"class_type":"PrimitiveString","inputs":{"value":"beta57"}},
                "4":{"class_type":"Computed","inputs":{"value":"beta57"}},
                "5":{"class_type":"KSampler","inputs":{"scheduler":["3",0]}},
                "6":{"class_type":"KSamplerAdvanced","inputs":{"sampler_name":"euler"}}}}
            """);
        Check(Option(api, "1") is { Value: "beta57", Linked: true } && Option(api, "2").Value == null,
            "API constant versus a similarly shaped dynamic node");
        Check(api.Nodes.Single(x => x.Key == "5").Options is [{ Field: "scheduler", Value: "beta57" }] &&
              api.Nodes.Single(x => x.Key == "6").Options is [{ Field: "sampler_name", Value: "euler" }],
            "Partial API inputs should not add null or phantom selectors");
    }

    private static void NumericParameters()
    {
        static WorkflowOption Value(WorkflowGraph graph, string key, string field) =>
            graph.Nodes.Single(n => n.Key == key).Parameters.Single(p => p.Field == field);

        var canvas = Read("""
            {"nodes":[
              {"id":105,"type":"stage","widgets_values":[10,8,12,3],"widgets_values_named":{"duration":10.0,"audio":3}},
              {"id":106,"type":"stage","widgets_values":[7,16,5,1],"inputs":[{"name":"audio","link":11}]},
              {"id":20,"type":"Computed","widgets_values":[3]},
              {"id":21,"type":"KSampler","widgets_values":[123456,"fixed",12,2.5,"heun","normal"]},
              {"id":22,"type":"KSamplerAdvanced","widgets_values":["enable",123456,25,3,"euler","simple"]}],
             "links":[[11,20,0,106,0]],
             "definitions":{"subgraphs":[{"id":"stage","inputs":[
                 {"name":"duration","type":"FLOAT","linkIds":[1]},{"name":"steps","type":"INT","linkIds":[2]},
                 {"name":"video","type":"FLOAT","linkIds":[3]},{"name":"audio","type":"FLOAT","linkIds":[4]}],
               "nodes":[
                 {"id":111,"type":"PrimitiveFloat","widgets_values":[2],"inputs":[{"name":"value","link":1}]},
                 {"id":9,"type":"BasicScheduler","widgets_values":["beta57",4,0.75],"inputs":[{"name":"steps","link":2}]},
                 {"id":206,"type":"MiniMaxH3SigmaShift","widgets_values":[12,4],"inputs":[
                   {"name":"shift_video","link":3},{"name":"shift_audio","link":4}]}],
               "links":[[1,-10,0,111,0],[2,-10,1,9,0],[3,-10,2,206,0],[4,-10,3,206,1]]}]}}
            """);
        Check(Value(canvas, "105/111", "value") is { Value: "10", External: true } &&
              Value(canvas, "105/9", "steps") is { Value: "8", External: true } &&
              Value(canvas, "105/9", "denoise") is { Value: "0.75", External: false } &&
              Value(canvas, "105/206", "shift_video").Value == "12" && Value(canvas, "105/206", "shift_audio").Value == "3" &&
              Value(canvas, "106/111", "value").Value == "7" && Value(canvas, "106/206", "shift_audio").Value == null,
            "Numeric overrides must be resolved per instance and never fall back through dynamic links");
        Check(Value(canvas, "21", "cfg").Value == "2.5" && Value(canvas, "22", "steps").Value == "25" &&
              canvas.Nodes.SelectMany(n => n.Parameters).All(p => p.Value != "123456") &&
              canvas.Nodes.SelectMany(n => n.Options).All(p => p.Field is "scheduler" or "sampler_name"),
            "Seed control offsets or parameter separation");

        var api = Read("""
            {"1":{"class_type":"PrimitiveInt","inputs":{"value":20}},
             "2":{"class_type":"PrimitiveFloat","inputs":{"value":0.5}},
             "3":{"class_type":"BasicScheduler","inputs":{"steps":["1",0],"denoise":["2",0],"scheduler":["1",0]}},
             "4":{"class_type":"KSampler","inputs":{"steps":"private text","cfg":1e999,"seed":123456}},
             "5":{"class_type":"PrimitiveFloat","inputs":{"value":"beta57"}},
             "6":{"class_type":"BasicScheduler","inputs":{"scheduler":["5",0]}}}
            """);
        Check(Value(api, "3", "steps") is { Value: "20", Linked: true } && Value(api, "3", "denoise").Value == "0.5" &&
              Value(api, "4", "steps").Value == null && Value(api, "4", "cfg").Value == null &&
              Value(api, "5", "value").Value == null && Value(api, "6", "steps").Value == null &&
              Option(api, "3").Value == null && Option(api, "6").Value == null,
            "Static numeric links must not accept arbitrary text, nonfinite values or expose selector choices");
    }

    private static void Compatibility(SourcePin old, SourcePin newer)
    {
        var graph = Read("""
            {"nodes":[
              {"id":1,"type":"CLIPLoader","properties":{"cnr_id":"comfy-core","ver":"0.41.0"},
               "widgets_values":["private-clip.safetensors","moss_image","default"],"widgets_values_named":{"type":"moss_image"}},
              {"id":2,"type":"DualCLIPLoader","widgets_values":["moss_image","private-clip.safetensors","flux","default"]},
              {"id":3,"type":"CLIPLoader","mode":4,"widgets_values_named":{"type":"moss_image"}}]}
            """);
        var type = Option(graph, "1", "type");
        Check(type.Value == "moss_image" && Option(graph, "2", "type").Value == "flux" &&
              Option(Read("""{"api":{"class_type":"CLIPLoader","inputs":{"type":"moss_image"}}}"""), "api", "type").Value == type.Value,
            "CLIP type must come from the selector, never the asset name");
        Check(WorkflowCoreCompatibility.Check(old, "CLIPLoader", type)?.State == CoreSupport.Missing &&
              WorkflowCoreCompatibility.Check(newer, "CLIPLoader", type)?.State == CoreSupport.Available &&
              WorkflowCoreCompatibility.Check(old with { Label = newer.Label }, "CLIPLoader", type)?.State == CoreSupport.Unknown &&
              WorkflowCoreCompatibility.Check(old with { Repo = "fork/ComfyUI" }, "CLIPLoader", type)?.State == CoreSupport.Unknown,
            "Known release, conflicting label and unverified fork");
        Check(WorkflowCoreCompatibility.Check(old, "MOSSImageLayoutPrompt")?.State == CoreSupport.Missing &&
              WorkflowCoreCompatibility.Check(newer, "MOSSImageLayoutPrompt")?.State == CoreSupport.Available &&
              WorkflowCoreCompatibility.Check(newer, "MOSSImageControl")?.State == CoreSupport.Missing,
            "A later patch release may add another core node");
        var offline = WorkflowCheck.Analyze(graph, Workspace(old), null);
        var unknown = Workspace(old);
        unknown.Active.Sources.Clear();
        Check(WorkflowCheck.Analyze(graph, unknown, null).Findings.Any(x =>
                x is { Area: WorkflowArea.Core, Support: CoreSupport.Unknown, Search: null }),
            "A missing source pin cannot establish compatibility or a version gap");
        Check(offline.Findings.Single(x => x.Area == WorkflowArea.Core) is
                  { Support: CoreSupport.Missing, Component: "ComfyUI", Search: null, Requirement: null } &&
              !JsonSerializer.Serialize(offline).Contains("private-clip"), "Core incompatibility offered as an installable plugin");
        Check(!WorkflowCheck.Analyze(graph, Workspace(newer), null).Findings.Any(x => x.Area == WorkflowArea.Core),
            "Older saved version should not hide current support");
        var collision = Read("""
            {"nodes":[{"id":1,"type":"CLIPLoader","properties":{"cnr_id":"another-provider"},
                       "widgets_values":["example.safetensors","moss_image"]}]}
            """);
        Check(!WorkflowCheck.Analyze(collision, Workspace(old), null).Findings.Any(x => x.Area == WorkflowArea.Core),
            "A disputed node source cannot prove that ComfyUI needs an upgrade");
        var live = NodeRegistry.Parse("""
            {"CLIPLoader":{"input":{"required":{"type":["COMBO",{"options":["moss_image"]}]}},"python_module":"nodes"},
             "DualCLIPLoader":{"input":{"required":{"type":[["flux"]]}},"python_module":"nodes"}}
            """u8.ToArray());
        var current = WorkflowCheck.Analyze(graph, Workspace(old), live);
        Check(current.CheckedOptions == 2 && current.Findings.Length == 0, "Live option list takes precedence over release metadata");
        var missing = NodeRegistry.Parse("""
            {"CLIPLoader":{"input":{"required":{"type":[["sd3"]]}},"python_module":"nodes"},
             "DualCLIPLoader":{"input":{"required":{"type":[["flux"]]}},"python_module":"nodes"}}
            """u8.ToArray());
        Check(WorkflowCheck.Analyze(graph, Workspace(newer), missing).Findings is
                  [{ Area: WorkflowArea.Core, Support: CoreSupport.Missing, Component: "ComfyUI", Search: null }],
            "An installed release cannot override a missing runtime option");
    }
}

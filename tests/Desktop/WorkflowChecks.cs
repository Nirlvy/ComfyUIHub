using System.IO;
using System.Text;
using System.Text.Json;

namespace Hub;

public partial class MainWindow
{
    private static void WorkflowChecks()
    {
        var source = new SourcePin("city96/ComfyUI-GGUF", "", "", "", "插件");
        var revision = new Revision("v", "g", "", new([], [], true), [], "", 0, "",
            new() { ["ComfyUI"] = WorkflowEffectiveChecks.Core041,
                ["本机量化"] = source, ["ComfyUI-QwenVL"] = source with { Repo = "other/ComfyUI-QwenVL" } }, null);
        var item = new WorkspaceItem("w", "测试", "v", [revision], null, null, null, null);
        var live = NodeRegistry.Parse("""
            {
              "BasicScheduler":{"input":{"required":{"scheduler":[["simple","normal"],{}]}}},
              "KSamplerSelect":{"input":{"required":{"sampler_name":["COMBO",{"options":["euler"]}]}}},
              "BlockSparseAttention":{"input":{"optional":{"selection":["DYNAMICCOMBO",{"options":[{"key":"sol-attn"}]}]}}},
              "KSampler":{"input":{"required":{"scheduler":[["beta57"]],"sampler_name":[["euler"]]}}},
              "KSamplerAdvanced":{"input":{"required":{"scheduler":[["beta57"]],"sampler_name":[["euler"]]}}},
              "SaveImage":{"input":{},"output_node":true},
              "QwenVL_Unified":{"input":{},"python_module":"custom_nodes.ComfyUI-QwenVL"},
              "VAELoader":{"input":{"required":{"vae_name":[["private-weight"]]}}}
            }
            """u8.ToArray());
        WorkflowReport Check(string raw, bool online = true) =>
            WorkflowCheck.Analyze(WorkflowGraph.Parse(Encoding.UTF8.GetBytes(raw)), item, online ? live : null);
        static void Reject(Action action, string description)
        {
            try { action(); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException(description);
        }

        const string subgraph = """
            {"nodes":[
                {"id":7,"type":"scene","widgets_values":["beta57"]},
                {"id":8,"type":"scene","widgets_values":{"plan":"simple"}},
                {"id":9,"type":"scene","mode":2,"widgets_values":["disabled"]},
                {"id":2,"type":"SaveImage"},
                {"id":3,"type":"Note"},{"id":4,"type":"Reroute"},{"id":5,"type":"MarkdownNote"}],
             "links":[[600,7,0,2,0,"IMAGE"]],
             "definitions":{"subgraphs":[
                {"id":"scene","inputs":[{"name":"plan","type":"COMBO","linkIds":[900]}],
                 "nodes":[{"id":10,"type":"inner","inputs":[{"name":"schedule","link":900}],"widgets_values":["simple"]}],
                 "links":[{"id":900,"origin_id":-10,"origin_slot":0,"target_id":10,"target_slot":0},
                          {"id":901,"origin_id":10,"origin_slot":0,"target_id":-20,"target_slot":0}]},
                {"id":"inner","inputs":[{"name":"schedule","type":"COMBO","linkIds":[700]}],
                 "nodes":[{"id":11,"type":"BasicScheduler","properties":{"cnr_id":"comfy-core"},
                           "inputs":[{"name":"scheduler","link":700}],"widgets_values":["default"]},
                          {"id":12,"type":"Missing","properties":{"cnr_id":"plug-one"}},
                          {"id":13,"type":"Other","properties":{"cnr_id":"plug-two"}}],
                 "links":[[700,-10,0,11,1],[701,12,0,-20,0],[702,13,0,-20,1]]},
                {"id":"unused","nodes":[{"id":1,"type":"NotUsed"}]}]}}
            """;
        var nested = Check("\uFEFF" + subgraph);
        Require(nested.Subgraphs == 6 && nested.Skipped == 3 && nested.CheckedOptions == 2, "Nested graph or inherited mode");
        Require(nested.Findings.Length == 3 && nested.Findings.Single(x => x.Area == WorkflowArea.Output).Title == "plug-one" &&
            nested.Findings.Single(x => x.Area == WorkflowArea.Node).Title == "plug-two", "Output socket reachability");
        var beta = nested.Findings.Single(x => x.Area == WorkflowArea.Option);
        Require(beta.Evidence.Contains("#7 › #10 › #11") && beta.Search == "RES4LYF" && beta.Title == "beta57",
            "Exposed selector order, links and candidate");
        var dynamicInput = Check(subgraph.Replace("\"id\":7,", "\"id\":7,\"inputs\":[{\"name\":\"plan\",\"link\":123}],"));
        Require(dynamicInput.Findings.Single(f => f.Area == WorkflowArea.Option).Search == null, "Connected widget fallback");
        var known = Check("""
            {"1":{"class_type":"KSampler","inputs":{"scheduler":"beta57","sampler_name":"euler"}},
             "2":{"class_type":"KSamplerSelect","inputs":{"sampler_name":"euler"}},
             "3":{"class_type":"BlockSparseAttention","inputs":{"selection":"sol-attn"}},
             "4":{"class_type":"VAELoader","inputs":{"vae_name":"not-on-disk"}},
             "5":{"class_type":"SaveImage","inputs":{"images":["4",0]}}}
            """);
        Require(known.Findings.Length == 0 && known.CheckedOptions == 4 && known.MatchedTypes == 5 &&
            !JsonSerializer.Serialize(known).Contains("not-on-disk"), "API options, installed scheduler or asset filtering");
        var positions = Check("""
            {"nodes":[
                {"id":1,"type":"KSampler","widgets_values":[11,"fixed",10,1,"euler","beta57",1]},
                {"id":2,"type":"KSampler","widgets_values":[11,10,1,"euler","beta57",1]},
                {"id":3,"type":"KSamplerAdvanced","widgets_values":["enable",11,"fixed",10,1,"euler","beta57"]},
                {"id":4,"type":"KSamplerAdvanced","widgets_values":["enable",11,10,1,"euler","beta57"]},
                {"id":5,"type":"SaveImage"}]}
            """);
        Require(positions.CheckedOptions == 8 && positions.Findings.Length == 0,
            $"KSampler seed control offset. Checked {positions.CheckedOptions}, {positions.Summary}");
        var original = item with { Versions = [revision with { Sources = new() { ["ComfyUI"] = source with { Label = "v1.0" } } }] };
        var advisory = WorkflowCheck.Analyze(WorkflowGraph.Parse("""
            {"nodes":[{"id":1,"type":"BasicScheduler","properties":{"cnr_id":"comfy-core","ver":"0.3"},"widgets_values":["beta57"]},
            {"id":2,"type":"PixaromaSeed","properties":{"aux_id":"pixaroma/ComfyUI-Pixaroma"}},
            {"id":3,"type":"PixaromaMonitor","properties":{"aux_id":"other/ComfyUI-Pixaroma"}}]}
            """u8.ToArray()), original, null);
        Require(advisory.Details.Any(d => d.Contains("0.3")) && advisory.Findings.Any(f => f.Search == "RES4LYF") &&
            advisory.Findings.Single(f => f.Search == "ComfyUI-Pixaroma").Types is ["PixaromaSeed"] &&
            advisory.Findings.Any(f => f.Search == null && f.Evidence.Contains("#3")),
            "Version notices must not hide selectors or trust an unreviewed repository");
        var labels = Check("""
            {"nodes":[{"id":1,"type":"Label (rgthree)"},{"id":2,"type":"Label (rgthree)"},
            {"id":3,"type":"ResolutionSelector"},{"id":4,"type":"SeedNode"},
            {"id":5,"type":"ModelAttentionBackend","widgets_values":["comfy kitchen attention"]},{"id":6,"type":"ModelSamplingAuraFlow"}]}
            """, false);
        Require(labels.Findings is [{ Area: WorkflowArea.Canvas, Search: "rgthree-comfy" }] &&
            WorkflowProviders.CanvasExtension("Label (rgthree)"), "Canvas labels should suggest one extension, not Python nodes");
        var unknown = Check("""
            {"nodes":[{"id":1,"type":"6d77be40-0311-43d9-ba52-27841cb4fddf","properties":{"cnr_id":"comfy-core"}},
              {"id":2,"type":"Unknown","properties":{"cnr_id":"../untrusted","aux_id":"https://invalid/a"}},
              {"id":3,"type":"Fast Groups Bypasser (rgthree)"},{"id":4,"type":"Fast Groups Bypasser (rgthree)"},
              {"id":5,"type":"Unknown","mode":4},{"id":6,"type":"UnetLoaderGGUF"}]}
            """, false);
        Require(unknown.Findings.Length == 3 && unknown.Findings.Count(x => x.Search != null) == 1 &&
            unknown.Findings.Single(x => x.Area == WorkflowArea.Canvas).Search == "rgthree-comfy" &&
            unknown.Skipped == 1, "Controls, invalid provider, UUID or repository alias");
        var missing = Check("""{"nodes":[{"id":1,"type":"UnetLoaderGGUF"},{"id":2,"type":"MissingCore","properties":{"cnr_id":"comfy-core"}}]}""");
        Require(missing.Findings.Select(x => x.Component).ToHashSet().SetEquals(["本机量化", "ComfyUI"]),
            "Installed plugin without registered type should go to version management");
        const string collision = """{"nodes":[{"id":42,"type":"QwenVL_Unified","properties":{"cnr_id":"ComfyUI-QwenVL-Mod"}}]}""";
        Require(Check(collision, false).Findings.Single().Search == "ComfyUI-QwenVL-Mod" &&
            Check(collision).Findings.Single().Component == "ComfyUI-QwenVL", "Ambiguous providers");
        Reject(() => Check("""{"nodes":[{"id":1,"type":"a"}],"definitions":{"subgraphs":[{"id":"a","nodes":[{"id":1,"type":"a"}]}]}}"""),
            "Recursive definitions");
        Reject(() => Check("""{"nodes":[{"id":1,"type":"A"},{"id":1,"type":"B"}]}"""), "Duplicate node");
        Reject(() => Check("""{"other":3}"""), "Non-workflow file");
        Reject(() => NodeRegistry.Parse("""{"error":"unavailable"}"""u8.ToArray()), "Invalid registry");
        Reject(() => Check("{\"nodes\":[" + string.Join(",", Enumerable.Range(1, 12001)
            .Select(i => "{\"id\":" + i + ",\"type\":\"Note\"}")) + "]}"), "Node expansion limit");
        Reject(() => NodeRegistry.ReadAsync(new Uri("http://example.invalid/object_info"), default).GetAwaiter().GetResult(),
            "Only loopback node lists may be read");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try
        {
            WorkflowGraph.Parse(Encoding.UTF8.GetBytes(subgraph), cancelled.Token);
            throw new InvalidOperationException("Cancelled check should not run");
        }
        catch (OperationCanceledException) { }
    }
}

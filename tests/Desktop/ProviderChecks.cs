using System.IO;
using System.Text;

namespace Hub;

internal static class ProviderChecks
{
    internal static void Run()
    {
        var revision = new Revision("v", "g", "", new([], [], true), [], "", 0, "",
            new() { ["ComfyUI"] = new("Comfy-Org/ComfyUI", "", "0.41.0", "", "本体") }, null);
        var item = new WorkspaceItem("w", "test", "v", [revision], null, null, null, null);
        WorkflowChoice[] Read(string raw) => WorkflowCheck.Analyze(
            WorkflowGraph.Parse(Encoding.UTF8.GetBytes(raw)), item, null).Findings.Select(x => new WorkflowChoice(x)).ToArray();
        static void Test(bool ok, string detail)
        {
            if (!ok) throw new InvalidDataException(detail);
        }
        Test(Read("""
            {"nodes":[{"id":1,"type":"VAELoader"},{"id":2,"type":"UNETLoader"},{"id":3,"type":"DualCLIPLoader"},
                {"id":4,"type":"BasicGuider"},{"id":5,"type":"SamplerCustomAdvanced"},{"id":6,"type":"SaveImage"},
                {"id":7,"type":"CFGGuider"},{"id":8,"type":"CLIPTextEncodeFlux"},{"id":9,"type":"FluxGuidance"}]}
            """).Length == 0, "Missing labels on core nodes must not trigger plugin installation.");
        var candidates = Read("""
            {"nodes":[{"id":1,"type":"GetNode","properties":{"aux_id":"kijai/ComfyUI-KJNodes"}},
                {"id":2,"type":"ImageResizeKJv2","properties":{"cnr_id":"comfyui-kjnodes"}},
                {"id":3,"type":"VHS_LoadVideo"},{"id":4,"type":"FluxResolutionNode"},
                {"id":5,"type":"Reroute (rgthree)"},{"id":6,"type":"Power Lora Loader (rgthree)"}]}
            """);
        var kj = candidates.Where(x => x.Name == "ComfyUI-KJNodes").ToArray();
        Test(kj.Length == 2 && kj.All(x => !x.Picked && x.Repo == "kijai/ComfyUI-KJNodes") &&
            candidates.Single(x => x.Name == "ComfyUI-VideoHelperSuite") is { Picked: false, Ready: true } &&
            candidates.Single(x => x.Name == "controlaltai-nodes").Repo == "gseth/ControlAltAI-Nodes",
            "Reviewed IDs must keep source identity and explicit selection.");
        foreach (var row in kj) row.Picked = true;
        var merged = WorkflowChoice.Merge(candidates);
        Test(merged.Single(x => x.Component == "ComfyUI-KJNodes") is { Canvas: true, Nodes: ["ImageResizeKJv2"] } &&
            merged.Single(x => x.Component == "rgthree-comfy") is { Canvas: true, Nodes: ["Power Lora Loader (rgthree)"] },
            "A provider can include both backend nodes and canvas-only controls.");
        kj[1].SetSource("another/ComfyUI-KJNodes", null, null);
        bool rejected = false;
        try { WorkflowChoice.Merge(kj); }
        catch (InvalidDataException) { rejected = true; }
        Test(rejected, "Different sources were collapsed.");
        var conflicts = Read("""
            {"nodes":[{"id":1,"type":"Same","properties":{"cnr_id":"comfyui-gguf"}},
                {"id":2,"type":"Same","properties":{"cnr_id":"RES4LYF"}},
                {"id":3,"type":"UnetLoaderGGUF","properties":{"aux_id":"another/ComfyUI-GGUF"}},
                {"id":4,"type":"UnetLoaderGGUF","properties":{"cnr_id":"comfyui-gguf"}},
                {"id":5,"type":"FluxGuidance","properties":{"cnr_id":"comfyui-gguf"}},
                {"id":6,"type":"DualCLIPLoaderGGUF","properties":{"cnr_id":"comfy-core"}}]}
            """);
        Test(conflicts.Length == 6 && conflicts.All(c => c.Item.Area == WorkflowArea.Unknown && !c.Selectable && !c.Ready),
            "Ambiguous providers should require manual review.");
        var first = WorkflowGraph.Parse("""{"nodes":[{"id":1,"type":"Overlap","properties":{"cnr_id":"RES4LYF"}}]}"""u8.ToArray());
        var optional = Read("""
            {"nodes":[{"id":1,"type":"Image Saver","properties":{"cnr_id":"comfyui-image-saver","aux_id":"alexopus/ComfyUI-Image-Saver"}},
                {"id":2,"type":"Input Parameters (Image Saver)"},{"id":3,"type":"VAEDeGrid"},
                {"id":4,"type":"TIPO","properties":{"aux_id":"KohakuBlueleaf/z-tipo-extension"}}]}
            """);
        Test(optional.Length == 3 && optional.All(c => c.Ready && !c.Picked), "Expected explicit source confirmation.");
        var other = WorkflowGraph.Parse("""{"1":{"class_type":"Overlap","_meta":{}}}"""u8.ToArray());
        var second = WorkflowGraph.Parse("""{"nodes":[{"id":1,"type":"Overlap","properties":{"cnr_id":"comfyui-gguf"}}]}"""u8.ToArray());
        var collision = WorkflowCheck.ConflictingTypes(first.Nodes.Concat(second.Nodes).Concat(other.Nodes));
        foreach (var graph in new[] { first, second, other })
            Test(WorkflowCheck.Analyze(graph, item, null, null, collision).Findings is [{ Area: WorkflowArea.Unknown, Search: null }],
                "Different documents must not preselect conflicting providers.");
    }
}

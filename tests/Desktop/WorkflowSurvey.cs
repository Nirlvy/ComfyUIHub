using System.IO;
using System.Text.Json;

namespace Hub;

public partial class MainWindow
{
    private static void SurveyWorkflows()
    {
        UsageChecks.Run();
        ProviderChecks.Run();
        string lab = Path.GetFullPath("build/checks/civitai-lab");
        var rev = new Revision("clean", "cpu", lab, new([], [], true), [], "", 0, "",
            new() { ["ComfyUI"] = new("Comfy-Org/ComfyUI", "", "v0.41.0", "", "随附版本") }, "");
        WorkspaceItem space = new("w", "blank", rev.Id, [rev], [], [], [], [], []);
        var rows = new List<object>();
        foreach (var path in Directory.GetFiles(Path.Combine(lab, "json"), "*.json").Order())
        {
            var sample = Path.GetFileNameWithoutExtension(path);
            try
            {
                var graph = WorkflowGraph.Parse(WorkflowFile.Read(path));
                var report = WorkflowCheck.Analyze(graph, space, null);
                var options = report.Findings.Select(f => new WorkflowChoice(f)).ToArray();
                rows.Add(new { sample, graph.Total, graph.Subgraphs, report.HasOutput,
                    ready = options.Where(c => c.Picked).Select(c => c.Name),
                    manual = options.Where(c => !c.Picked && c.Selectable).Select(c => c.Name),
                    unknown = options.Where(c => !c.Selectable).Select(c => c.Item.Title) });
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException)
            {
                rows.Add(new { sample, error = ex.Message });
            }
        }
        Require(rows.Count > 0, "No test samples.");
        File.WriteAllText(Path.Combine(lab, "survey.json"), JsonSerializer.Serialize(rows, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }
}

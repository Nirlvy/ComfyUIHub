using System.IO;
using System.Text.Json;

namespace Hub;

internal static class WorkflowFile
{
    internal static byte[] Read(string path)
    {
        var file = new FileInfo(Scanner.CheckedPath(path));
        using var input = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!file.Extension.Equals(".json", StringComparison.OrdinalIgnoreCase) || input.Length is <= 0 or > 32 * 1024 * 1024)
            throw new InvalidDataException("请选择 32 MiB 以内的工作流 JSON。");
        var content = new byte[input.Length];
        input.ReadExactly(content);
        return content;
    }

    internal static JsonDocument Open(byte[] content)
    {
        var doc = JsonDocument.Parse(content.AsMemory(content.AsSpan().StartsWith("\uFEFF"u8) ? 3 : 0),
            new JsonDocumentOptions { MaxDepth = 256, AllowDuplicateProperties = false });
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Object &&
            (root.Get("nodes").ValueKind == JsonValueKind.Array ||
             root.EnumerateObject().Any(x => x.Value.Get("class_type").Text() != null) ||
             root.Get("prompt").ValueKind == JsonValueKind.Object &&
             root.Get("prompt").EnumerateObject().Any(x => x.Value.Get("class_type").Text() != null))) return doc;
        doc.Dispose();
        throw new InvalidDataException("没有找到工作流节点或 API 节点。");
    }
}

internal sealed record WorkflowOption(string Field, string? Value, bool External, bool Linked = false,
    string? LocalValue = null);
internal sealed record WorkflowNode(string Key, string Type, string? Package, string? Repository,
    bool Skipped, WorkflowOption[] Options, string? Version = null)
{
    internal string Location => "#" + Key.Replace("/", " › #");
    // Read-only numeric evidence. Keep this separate from installable selector choices.
    internal WorkflowOption[] Parameters { get; init; } = [];
}

internal sealed partial class WorkflowGraph
{
    private readonly Dictionary<string, JsonElement> definitions = new();
    private readonly Dictionary<string, List<string>> upstream = new();
    private readonly HashSet<string> expanding = [];
    private readonly CancellationToken token;
    private int links;
    private int ports;

    internal List<WorkflowNode> Nodes { get; } = [];
    internal int Total { get; private set; }
    internal int Subgraphs { get; private set; }
    internal int LegacyGroups { get; private set; }
    internal bool Api { get; private set; }

    private WorkflowGraph(CancellationToken token) => this.token = token;

    internal static WorkflowGraph Parse(byte[] content, CancellationToken token = default)
    {
        using var doc = WorkflowFile.Open(content);
        var graph = new WorkflowGraph(token);
        var selectors = new SelectorValues();
        var root = doc.RootElement;
        if (root.Get("prompt").ValueKind == JsonValueKind.Object &&
            root.Get("prompt").EnumerateObject().Any(x => x.Value.Get("class_type").Text() != null))
        {
            if (root.Get("nodes").ValueKind == JsonValueKind.Array ||
                root.EnumerateObject().Any(x => x.Value.Get("class_type").Text() != null))
                throw new InvalidDataException("文件包含多份工作流，请分别导出。");
            root = root.Get("prompt");
        }
        if (root.Get("nodes").ValueKind == JsonValueKind.Array)
        {
            if (root.EnumerateObject().Any(x => x.Value.Get("class_type").Text() != null))
                throw new InvalidDataException("画布与 API 工作流混在同一个文件，请分别导出。");
            graph.Collect(root, 0);
            graph.Visit(root, "", false, selectors, new());
        }
        else graph.ReadApi(root, selectors);
        selectors.Resolve();
        graph.definitions.Clear();
        return graph;
    }

    private static string Key(JsonElement value) =>
        value.Id() is { Length: > 0 and <= 96 } id && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':')
            ? id : throw new InvalidDataException("节点、连线或子图的编号无效，请核对工作流。");

    private static string Name(JsonElement value) =>
        value.Text() is { Length: > 0 and <= 180 } name && !name.Any(char.IsControl)
            ? name : throw new InvalidDataException("节点类型为空或格式异常。");

    private static string? SafeLabel(JsonElement value, bool repository = false)
    {
        var label = value.Text();
        if (label is not { Length: > 0 and <= 140 }) return null;
        string[] parts = label.Split('/');
        return parts.Length == (repository ? 2 : 1) &&
            parts.All(p => p.Length is > 0 and <= 90 && char.IsAsciiLetterOrDigit(p[0]) &&
                p.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-')) ? label : null;
    }

    private void Collect(JsonElement graph, int depth)
    {
        if (depth > 16) throw new InvalidDataException("子图定义嵌套过深。");
        var groups = graph.Get("extra").Get("groupNodes");
        if (groups.ValueKind == JsonValueKind.Object)
            foreach (var pair in groups.EnumerateObject())
            {
                if (definitions.Count >= 1024 || !definitions.TryAdd("workflow/" + pair.Name, pair.Value))
                    throw new InvalidDataException("旧版分组过多或存在重复名称。");
                Collect(pair.Value, depth + 1);
            }
        foreach (var child in graph.Get("definitions").Get("subgraphs").Items())
        {
            if (definitions.Count >= 1024 || !definitions.TryAdd(Key(child.Get("id")), child))
                throw new InvalidDataException("子图定义过多或存在重复编号。");
            Collect(child, depth + 1);
        }
    }

    private void CountNode()
    {
        token.ThrowIfCancellationRequested();
        if (++Total > 12000) throw new InvalidDataException("展开后超过 12,000 个节点，请拆分工作流再检查。");
    }

    private void Connect(string target, string from)
    {
        if (++links > 64000) throw new InvalidDataException("展开后连线过多，无法完整检查。");
        if (!upstream.TryGetValue(target, out var list)) upstream[target] = list = [];
        list.Add(from);
    }

    // Trace backwards through individual subgraph sockets. A disconnected output must not
    // promote the other branches of the same subgraph to required dependencies.
    internal HashSet<string> Trace(NodeRegistry? runtime)
    {
        var used = new HashSet<string>();
        var next = new Stack<string>(Nodes.Where(n => !n.Skipped &&
            (runtime?.Find(n.Type)?.Output ?? n.Type is "SaveImage" or "PreviewImage" or "SaveAnimatedWEBP"
                or "SaveAnimatedPNG" or "SaveVideo" or "SaveAudio" or "SaveAudioMP3" or "SaveAudioOpus"
                or "PreviewAudio" or "SaveWEBM" or "VHS_VideoCombine" or "PixaromaSaveVideo"))
            .Select(n => n.Key));
        while (next.TryPop(out var key))
            if (used.Add(key) && upstream.TryGetValue(key, out var inputs))
                foreach (string input in inputs) next.Push(input);
        return used;
    }

    private void ReadApi(JsonElement root, SelectorValues selectors)
    {
        Api = true;
        var ids = new HashSet<string>();
        foreach (var entry in root.EnumerateObject())
        {
            var node = entry.Value;
            if (node.Get("class_type").ValueKind == JsonValueKind.Undefined)
            {
                if (entry.Name is "extra_data" or "client_id" or "prompt_id") continue;
                throw new InvalidDataException("API 工作流含缺少 class_type 的条目。");
            }
            CountNode();
            var type = Name(node.Get("class_type"));
            var key = entry.Name;
            if (key.Length is 0 or > 96 || key.Any(char.IsControl) || !ids.Add(key))
                throw new InvalidDataException("API 工作流有无效或重复的节点编号。");
            var inputs = node.Get("inputs");
            if (inputs.ValueKind == JsonValueKind.Object)
                foreach (var input in inputs.EnumerateObject())
                {
                    var link = input.Value;
                    if (link.ValueKind == JsonValueKind.Array && link.GetArrayLength() == 2 &&
                        link[0].Id() is { } from && link[1].Index() >= 0) Connect(key, from);
                }
            var meta = node.Get("_meta");
            Nodes.Add(new(key, type, SafeLabel(meta.Get("cnr_id")), SafeLabel(meta.Get("aux_id"), true), false,
                selectors.Api(key, type, inputs, meta, out var parameters), SafeLabel(meta.Get("ver"))) { Parameters = parameters });
        }
    }

    private readonly record struct Edge(string? Id, string From, int Output, string To, int Input);

    private List<Edge> ReadEdges(JsonElement graph, bool legacy)
    {
        var result = new List<Edge>();
        foreach (var link in graph.Get("links").Items())
        {
            if (links + result.Count >= 64000) throw new InvalidDataException("展开后连线过多，无法完整检查。");
            bool tuple = link.ValueKind == JsonValueKind.Array && link.GetArrayLength() >= (legacy ? 4 : 5);
            // External sockets in old groups aren't internal nodes.
            if (legacy && tuple && (link[0].ValueKind == JsonValueKind.Null || link[2].ValueKind == JsonValueKind.Null))
                continue;
            int start = legacy ? 0 : 1;
            result.Add(new(legacy ? null : (tuple ? link[0] : link.Get("id")).Id(),
                Key(tuple ? link[start] : link.Get("origin_id")), (tuple ? link[start + 1] : link.Get("origin_slot")).Index(),
                Key(tuple ? link[start + 2] : link.Get("target_id")), (tuple ? link[start + 3] : link.Get("target_slot")).Index()));
        }
        return result;
    }

    private void Visit(JsonElement graph, string prefix, bool disabled, SelectorValues selectors, Scope scope, bool legacy = false)
    {
        var instances = new Dictionary<string, Dictionary<string, int>>();
        var ids = new HashSet<string>();
        if (graph.Get("nodes").ValueKind != JsonValueKind.Array) throw new InvalidDataException("子图缺少节点列表。");
        var edges = ReadEdges(graph, legacy);
        if (!legacy) scope.Index(edges, prefix, graph.Get("inputNode").Get("id").Id() ?? "-10");
        int position = 0;
        foreach (var node in graph.Get("nodes").Items())
        {
            CountNode();
            // Legacy members can all have id = -1. Link tuples refer to their index.
            string id = legacy ? node.Get("index").Index(position).ToString() : Key(node.Get("id"));
            position++;
            if (!ids.Add(id)) throw new InvalidDataException("同一层工作流包含重复节点编号。");
            string key = prefix + id;
            string type = Name(node.Get("type"));
            bool skipped = disabled || node.Get("mode").Index(0) is 2 or 4;
            if (definitions.TryGetValue(type, out var definition))
            {
                if (expanding.Count >= 16 || !expanding.Add(type))
                    throw new InvalidDataException("发现循环引用或嵌套超过 16 层的子图，请检查工作流。");
                Subgraphs++;
                bool oldGroup = type.StartsWith("workflow/", StringComparison.Ordinal);
                if (oldGroup) LegacyGroups++;
                var child = oldGroup ? new Scope() : Exposed(definition, node, scope);
                instances.Add(id, child.InstanceSlots);
                Visit(definition, key + "/", skipped, selectors, child, oldGroup);
                expanding.Remove(type);
                continue;
            }

            var props = node.Get("properties");
            WorkflowOption[] parameters = [];
            Nodes.Add(new(key, type, SafeLabel(props.Get("cnr_id")), SafeLabel(props.Get("aux_id"), true),
                skipped, legacy ? [] : selectors.Canvas(key, type, node, scope, skipped, out parameters), SafeLabel(props.Get("ver")))
                { Parameters = parameters });
        }

        string entry = graph.Get("inputNode").Get("id").Id() ?? "-10";
        string exit = graph.Get("outputNode").Get("id").Id() ?? "-20";
        foreach (var (link, from, output, to, input) in edges)
        {
            if (!legacy && !disabled && prefix != "" && to == exit && input >= 0 && link != null)
                selectors.Export(prefix[..^1], input, scope.Link(link, to, input));
            var source = prefix != "" && from == entry ? prefix + "$in" + output :
                prefix + from + (instances.ContainsKey(from) ? "/$out" + output : "");
            var target = prefix != "" && to == exit ? prefix + "$out" + input :
                prefix + to + (instances.TryGetValue(to, out var slots) ? "/$in" + slots.GetValueOrDefault(link ?? "", input) : "");
            Connect(target, source);
        }
    }
}

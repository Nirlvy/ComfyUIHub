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

internal sealed record WorkflowOption(string Field, string? Value, bool External);
internal sealed record WorkflowNode(string Key, string Type, string? Package, string? Repository,
    bool Skipped, WorkflowOption[] Options, string? Version = null)
{
    internal string Location => "#" + Key.Replace("/", " › #");
}

internal sealed class WorkflowGraph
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
            graph.Visit(root, "", false, []);
        }
        else graph.ReadApi(root);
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

    private void ReadApi(JsonElement root)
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
            Nodes.Add(new(key, type, SafeLabel(meta.Get("cnr_id")), SafeLabel(meta.Get("aux_id"), true), false, Selector.For(type)
                .Where(s => inputs.Get(s.Field).ValueKind != JsonValueKind.Undefined)
                .Select(s => new WorkflowOption(s.Field, Choice(inputs.Get(s.Field)), false)).ToArray(), SafeLabel(meta.Get("ver"))));
        }
    }

    private static string? Choice(JsonElement value)
    {
        var s = value.Text() ?? value.Get("key").Text();
        return s is { Length: > 0 and <= 100 } && !s.Any(char.IsControl) ? s : null;
    }

    private static string? Widget(JsonElement values, string name, int slot) =>
        values.ValueKind == JsonValueKind.Object ? Choice(values.Get(name)) :
        values.ValueKind == JsonValueKind.Array && slot >= 0 && slot < values.GetArrayLength() ? Choice(values[slot]) : null;

    private static string? InputLink(JsonElement node, string field) =>
        node.Get("inputs").Items().FirstOrDefault(i => i.Get("name").Text() == field).Get("link").Id();

    private static WorkflowOption Option(string type, JsonElement node, Selector selector, Dictionary<string, string?> exposed)
    {
        if (InputLink(node, selector.Field) is { } link)
            return new(selector.Field, exposed.GetValueOrDefault(link), exposed.ContainsKey(link));
        var values = node.Get("widgets_values");
        int slot = selector.Widget;
        // Some exporters omit the extra seed control widget in KSampler.
        int seedControl = type == "KSamplerAdvanced" ? 2 : 1;
        if (type is "KSampler" or "KSamplerAdvanced" && values.ValueKind == JsonValueKind.Array &&
            values.GetArrayLength() > seedControl && values[seedControl].ValueKind == JsonValueKind.Number) slot--;
        return new(selector.Field, Widget(values, selector.Field, slot), false);
    }

    private Dictionary<string, string?> Exposed(JsonElement definition, JsonElement instance, Dictionary<string, string?> outer)
    {
        var values = instance.Get("widgets_values");
        var portsByName = instance.Get("inputs").Items().Where(x => x.Get("name").Text() != null)
            .ToLookup(x => x.Get("name").Text()!);
        var inputs = definition.Get("inputs").Items().ToArray();
        ports += inputs.Length;
        if (ports > 64000) throw new InvalidDataException("子图输入数量过多。");
        bool HasWidget(JsonElement input) =>
            input.Get("type").Text() is "INT" or "FLOAT" or "STRING" or "BOOLEAN" or "COMBO" ||
            portsByName[input.Get("name").Text() ?? ""].Any(x => x.Get("widget").ValueKind == JsonValueKind.Object);
        bool complete = values.ValueKind == JsonValueKind.Array && values.GetArrayLength() == inputs.Length;
        bool compact = !complete && values.ValueKind == JsonValueKind.Array && values.GetArrayLength() == inputs.Count(HasWidget);
        var result = new Dictionary<string, string?>();
        int slot = 0;
        foreach (var input in inputs)
        {
            string name = input.Get("name").Text() ?? "";
            var connected = portsByName[name].FirstOrDefault().Get("link").Id();
            int index = complete || (compact && HasWidget(input)) ? slot++ : -1;
            string? value = connected == null ? Widget(values, name, index) : outer.GetValueOrDefault(connected);
            foreach (var link in input.Get("linkIds").Items())
            {
                if (++ports > 64000 || !result.TryAdd(Key(link), value))
                    throw new InvalidDataException("子图输入连线重复或数量过多。");
            }
        }
        return result;
    }

    private void Visit(JsonElement graph, string prefix, bool disabled, Dictionary<string, string?> exposed, bool legacy = false)
    {
        var instances = new HashSet<string>();
        var ids = new HashSet<string>();
        if (graph.Get("nodes").ValueKind != JsonValueKind.Array) throw new InvalidDataException("子图缺少节点列表。");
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
                instances.Add(id);
                Subgraphs++;
                if (type.StartsWith("workflow/", StringComparison.Ordinal))
                {
                    LegacyGroups++;
                    Visit(definition, key + "/", skipped, [], true);
                }
                else Visit(definition, key + "/", skipped, Exposed(definition, node, exposed));
                expanding.Remove(type);
                continue;
            }

            var props = node.Get("properties");
            Nodes.Add(new(key, type, SafeLabel(props.Get("cnr_id")), SafeLabel(props.Get("aux_id"), true),
                skipped, legacy ? [] : Selector.For(type).Select(s => Option(type, node, s, exposed)).ToArray(), SafeLabel(props.Get("ver"))));
        }

        string entry = graph.Get("inputNode").Get("id").Id() ?? "-10";
        string exit = graph.Get("outputNode").Get("id").Id() ?? "-20";
        foreach (var link in graph.Get("links").Items())
        {
            bool tuple = link.ValueKind == JsonValueKind.Array && link.GetArrayLength() >= 5;
            // External sockets in old groups aren't internal nodes. Do not guess widget overrides.
            if (legacy && tuple && (link[0].ValueKind == JsonValueKind.Null || link[2].ValueKind == JsonValueKind.Null))
                continue;
            int start = legacy ? 0 : 1;
            var from = Key(tuple ? link[start] : link.Get("origin_id"));
            var to = Key(tuple ? link[start + 2] : link.Get("target_id"));
            int output = (tuple ? link[start + 1] : link.Get("origin_slot")).Index();
            int input = (tuple ? link[start + 3] : link.Get("target_slot")).Index();
            var source = prefix != "" && from == entry ? prefix + "$in" + output :
                prefix + from + (instances.Contains(from) ? "/$out" + output : "");
            var target = prefix != "" && to == exit ? prefix + "$out" + input :
                prefix + to + (instances.Contains(to) ? "/$in" + input : "");
            Connect(target, source);
        }
    }
}

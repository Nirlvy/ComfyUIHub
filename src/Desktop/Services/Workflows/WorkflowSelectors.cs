using System.Globalization;
using System.IO;
using System.Text.Json;

namespace Hub;

internal sealed partial class WorkflowGraph
{
    // Keep source references until all nodes in this instance have been seen. A producer
    // may be serialized after its consumer, and each instance has its own widget values.
    private readonly record struct Signal(string? Value, string? Node = null, int Slot = 0, bool External = false, bool Numeric = false)
    {
        internal string? Read(bool numeric) => Numeric == numeric ? Value : null;
    }

    // Only known numeric controls are suitable for display. Never capture a whole widget array.
    private static Selector[] ParametersFor(string type) => type switch
    {
        "PrimitiveFloat" or "PrimitiveInt" => [new("value", 0)],
        "BasicScheduler" => [new("steps", 1), new("denoise", 2)],
        "MiniMaxH3SigmaShift" => [new("shift_video", 0), new("shift_audio", 1)],
        "KSampler" => [new("steps", 2), new("cfg", 3)],
        "KSamplerAdvanced" => [new("steps", 3), new("cfg", 4)],
        _ => []
    };

    private sealed class SelectorValues
    {
        private readonly Dictionary<(string, int), (Signal Source, bool? Numeric)> outputs = [];
        private readonly List<(WorkflowOption[] Options, int Index, Signal Source, bool Numeric)> pending = [];

        internal void Export(string key, int output, Signal source, bool? numeric = null)
        {
            if (!outputs.TryAdd((key, output), (source, numeric))) outputs[(key, output)] = default;
        }

        internal void Resolve()
        {
            foreach (var (options, index, start, numeric) in pending)
            {
                var s = start;
                bool external = s.External;
                // Stop on broken links, cycles and arbitrary code. Only built-in constants,
                // reroutes and subgraph boundaries publish an output here.
                for (int depth = 0; s.Node != null && depth < 64; depth++)
                {
                    var output = outputs.GetValueOrDefault((s.Node, s.Slot));
                    s = output.Numeric == null || output.Numeric == numeric ? output.Source : default;
                    external |= s.External;
                }
                var value = s.Read(numeric);
                options[index] = options[index] with { Value = value, External = external, Linked = value != null };
            }
        }

        private WorkflowOption[] Read(Selector[] fields, Func<Selector, Signal?> source, bool numeric = false,
            Func<Selector, Signal?>? local = null)
        {
            if (fields.Length == 0) return [];
            var sources = fields.Select(source).ToArray();
            var options = new WorkflowOption[sources.Count(s => s != null)];
            int count = 0;
            for (int i = 0; i < fields.Length; i++)
            {
                if (sources[i] is not { } s) continue;
                options[count] = new(fields[i].Field, s.Read(numeric), s.External,
                    LocalValue: s.External || s.Node != null ? local?.Invoke(fields[i])?.Read(numeric) : null);
                if (s.Node != null) pending.Add((options, count, s, numeric));
                count++;
            }
            return options;
        }

        private static bool BuiltIn(JsonElement properties) =>
            properties.Get("aux_id").Text() == null && properties.Get("cnr_id").Text() is null or "comfy-core";

        private static Signal ApiValue(JsonElement value) =>
            value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 2 &&
            value[0].Id() is { Length: > 0 and <= 96 } id && value[1].Index() >= 0
                ? new(null, id, value[1].Index()) : Literal(value);

        private static bool? NumericOutput(string type) => type switch
        {
            "PrimitiveFloat" or "PrimitiveInt" => true,
            "PrimitiveString" => false,
            _ => null
        };

        internal WorkflowOption[] Api(string key, string type, JsonElement inputs, JsonElement meta, out WorkflowOption[] parameters)
        {
            if (BuiltIn(meta))
            {
                if (type == "PrimitiveNode" || NumericOutput(type) != null)
                    Export(key, 0, ApiValue(inputs.Get("value")), NumericOutput(type));
                else if (type == "Reroute" && inputs.ValueKind == JsonValueKind.Object &&
                    inputs.EnumerateObject().Take(2).ToArray() is [var input])
                    Export(key, 0, ApiValue(input.Value));
            }
            parameters = Read(ParametersFor(type), s => ApiValue(inputs.Get(s.Field)), numeric: true);
            return Read(Selector.For(type), s => inputs.Get(s.Field).ValueKind == JsonValueKind.Undefined ? null : ApiValue(inputs.Get(s.Field)));
        }

        internal WorkflowOption[] Canvas(string key, string type, JsonElement node, Scope scope, bool skipped, out WorkflowOption[] parameters)
        {
            var fields = Selector.For(type);
            var numbers = ParametersFor(type);
            parameters = [];
            if (fields.Length == 0 && numbers.Length == 0 && type is not ("PrimitiveNode" or "PrimitiveString" or "Reroute")) return [];
            var inputs = new NodeInputs(node, scope);
            if (!skipped && BuiltIn(node.Get("properties")))
            {
                if (type == "PrimitiveNode" || NumericOutput(type) != null)
                    Export(key, 0, inputs.Input("value") ?? inputs.Widget("value", 0) ?? default, NumericOutput(type));
                else if (type == "Reroute" && node.Get("inputs").Items().Take(2).ToArray() is [var input] &&
                    input.Get("link").Id() is { } link)
                    Export(key, 0, scope.Link(link, node.Get("id").Id()!, 0));
            }

            Signal? Local(Selector s)
            {
                var values = node.Get("widgets_values");
                int slot = s.Widget;
                // Some exporters omit the extra seed control widget in KSampler.
                int control = type == "KSamplerAdvanced" ? 2 : 1;
                if (type is "KSampler" or "KSamplerAdvanced" && values.ValueKind == JsonValueKind.Array &&
                    values.GetArrayLength() > control && values[control].ValueKind == JsonValueKind.Number) slot--;
                return inputs.Widget(s.Field, slot) ?? (s.Field == "type" ? null : new Signal());
            }
            Signal? Source(Selector s) => inputs.Input(s.Field) ?? Local(s);
            parameters = Read(numbers, Source, numeric: true, local: Local);
            return Read(fields, Source, local: Local);
        }
    }

    private static Signal Literal(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Number) return new(Choice(value));
        return value.TryGetDouble(out var number) && double.IsFinite(number)
            ? new(number.ToString("R", CultureInfo.InvariantCulture), Numeric: true) : default;
    }

    // A selector must contain an option identifier, never a path, filename, prompt or URL.
    private static string? Choice(JsonElement value)
    {
        var s = value.Text() ?? value.Get("key").Text();
        if (s is "comfy kitchen attention" or "pytorch attention") return s;
        return s is { Length: > 0 and <= 100 } && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '+') ? s : null;
    }

    // A missing input may use a local widget. A present but unresolved wire must never
    // fall back to a cached value. Index once per instance, even for large subgraphs.
    private sealed class NodeInputs
    {
        private readonly Scope owner;
        private readonly string id;
        private readonly Dictionary<string, (Signal? Source, string? Link)> sockets = [];
        private readonly Dictionary<string, JsonElement> named;
        private readonly Dictionary<string, JsonElement> byName;
        private readonly JsonElement[] values;

        private static Dictionary<string, JsonElement> Fields(JsonElement obj) =>
            obj.ValueKind == JsonValueKind.Object ? obj.EnumerateObject().ToDictionary(p => p.Name, p => p.Value) : [];

        internal NodeInputs(JsonElement node, Scope owner)
        {
            this.owner = owner;
            id = node.Get("id").Id()!;
            var inputs = node.Get("inputs");
            int slot = 0;
            foreach (var port in inputs.Items())
            {
                if (port.Get("name").Text() is { } name)
                {
                    Signal? source = null;
                    var link = port.Get("link");
                    if (link.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                        source = link.Id() is { } key ? owner.Link(key, id, slot, inputs.GetArrayLength()) : new Signal();
                    if (!sockets.TryAdd(name, (source, link.Id()))) sockets[name] = (new Signal(), null);
                }
                slot++;
            }
            var widgets = node.Get("widgets_values");
            named = Fields(node.Get("widgets_values_named"));
            byName = Fields(widgets);
            values = widgets.Items().ToArray();
        }

        internal string? LinkId(string name) => sockets.GetValueOrDefault(name).Link;

        internal Signal? Input(string name)
        {
            if (sockets.GetValueOrDefault(name).Source is { } connected) return connected;
            return owner.Proxies.TryGetValue((id, name), out var proxy) ? proxy : null;
        }

        internal Signal? Widget(string name, int index)
        {
            var key = named.GetValueOrDefault(name);
            var positional = index >= 0 && index < values.Length ? values[index] : byName.GetValueOrDefault(name);
            if (key.ValueKind == JsonValueKind.Undefined && positional.ValueKind == JsonValueKind.Undefined) return null;
            // Frontends can restore either representation. A disagreement isn't a safe choice.
            if (key.ValueKind != JsonValueKind.Undefined && positional.ValueKind != JsonValueKind.Undefined &&
                Literal(key) != Literal(positional)) return new Signal();
            return Literal(key.ValueKind == JsonValueKind.Undefined ? positional : key);
        }
    }

    private sealed class Scope
    {
        internal readonly Dictionary<(string Id, string Name), Signal> Proxies = [];
        internal readonly Dictionary<string, int> ExposedSockets = [];
        internal readonly Dictionary<string, int> InstanceSlots = [];
        internal Signal[] Ports = [];
        private readonly Dictionary<string, (string? To, int Input, Signal Value)> links = [];

        internal void Index(List<Edge> edges, string prefix, string entry)
        {
            foreach (var edge in edges)
            {
                if (edge.Id is not { } id) continue;
                Signal value = default;
                if (prefix != "" && edge.From == entry)
                {
                    if (edge.Output >= 0 && edge.Output < Ports.Length &&
                        ExposedSockets.GetValueOrDefault(id, edge.Output) == edge.Output)
                        value = Ports[edge.Output];
                    else value = new(null, External: true);
                }
                else if (!ExposedSockets.ContainsKey(id) && edge.Output >= 0)
                    value = new(null, prefix + edge.From, edge.Output);
                if (!links.TryAdd(id, (edge.To, edge.Input, value))) links[id] = default;
            }
        }

        internal Signal Link(string link, string node, int slot, int visible = int.MaxValue)
        {
            // Serialized inputs can omit hidden model sockets. The wire's target slot
            // then refers to the full schema, outside the serialized input list.
            if (links.TryGetValue(link, out var wire))
                return wire.To == node && (wire.Input == slot || wire.Input >= visible) ? wire.Value : default;
            return ExposedSockets.TryGetValue(link, out int port) ? Ports[port] : default;
        }
    }

    private Scope Exposed(JsonElement definition, JsonElement instance, Scope outer)
    {
        var scope = new Scope();
        var host = new NodeInputs(instance, outer);
        var values = instance.Get("widgets_values");
        var proxyList = instance.Get("properties").Get("proxyWidgets").Items().ToArray();
        var inputs = definition.Get("inputs").Items().ToArray();
        ports += inputs.Length + proxyList.Length;
        if (ports > 64000) throw new InvalidDataException("子图输入数量过多。");

        // Older canvases order values by proxyWidgets, mixing exposed input names (-1)
        // with promoted widgets on specific inner nodes. Never zip this array to sockets.
        for (int i = 0; i < proxyList.Length; i++)
        {
            var item = proxyList[i];
            if (item.ValueKind != JsonValueKind.Array || item.GetArrayLength() is < 2 or > 3 ||
                item[0].Id() is not { } node || item[1].Text() is not { } field) continue;
            var proxy = (host.Widget(field, i) ?? new Signal()) with { External = true };
            if (!scope.Proxies.TryAdd((node, field), proxy)) scope.Proxies[(node, field)] = new(null, External: true);
        }

        var widgets = instance.Get("inputs").Items().Where(x => x.Get("widget").ValueKind == JsonValueKind.Object)
            .Select(x => x.Get("name").Text()).ToHashSet();
        bool HasWidget(JsonElement input) =>
            input.Get("type").Text() is "INT" or "FLOAT" or "STRING" or "BOOLEAN" or "COMBO" ||
            widgets.Contains(input.Get("name").Text());
        bool positional = proxyList.Length == 0 && values.ValueKind == JsonValueKind.Array;
        bool complete = positional && values.GetArrayLength() == inputs.Length;
        bool compact = positional && !complete && values.GetArrayLength() == inputs.Count(HasWidget);
        int slot = 0;
        scope.Ports = new Signal[inputs.Length];
        var names = inputs.GroupBy(x => x.Get("name").Text()).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        for (int i = 0; i < inputs.Length; i++)
        {
            var input = inputs[i];
            string name = input.Get("name").Text() ?? "";
            int index = complete || (compact && HasWidget(input)) ? slot++ : -1;
            Signal value = default;
            if (name.Length > 0 && !names.Contains(name))
            {
                // Visible host sockets omit some promoted widgets. Trace the host's wire
                // to its named definition input, not to the same position in that list.
                if (host.LinkId(name) is { } id) scope.InstanceSlots.TryAdd(id, i);
                value = host.Input(name) ?? (scope.Proxies.TryGetValue(("-1", name), out var proxy)
                    ? proxy : host.Widget(name, index) ?? default);
            }
            scope.Ports[i] = value with { External = true };
            foreach (var link in input.Get("linkIds").Items())
                if (++ports > 64000 || !scope.ExposedSockets.TryAdd(Key(link), i))
                    throw new InvalidDataException("子图输入连线重复或数量过多。");
        }
        return scope;
    }
}

using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace Hub;

internal static class WorkflowJson
{
    internal static JsonElement Get(this JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var item) ? item : default;

    internal static IEnumerable<JsonElement> Items(this JsonElement value) =>
        value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [];

    internal static string? Text(this JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static string? Id(this JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var id) ? id.ToString() : value.Text();

    internal static int Index(this JsonElement value, int fallback = -1) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var index) ? index : fallback;
}

// Only non-asset selectors with a known widget layout are checked. Never guess from arbitrary text.
internal sealed record Selector(string Field, int Widget)
{
    internal static Selector[] For(string type) => type switch
    {
        "CLIPLoader" => [new("type", 1)],
        "DualCLIPLoader" => [new("type", 2)],
        "BasicScheduler" => [new("scheduler", 0)],
        "KSamplerSelect" => [new("sampler_name", 0)],
        "KSampler" => [new("sampler_name", 4), new("scheduler", 5)],
        "KSamplerAdvanced" => [new("sampler_name", 5), new("scheduler", 6)],
        "ModelAttentionBackend" => [new("attention", 0)],
        "BlockSparseAttention" => [new("selection", 0)],
        _ => []
    };
}

internal sealed record NodeSchema(string? Module, bool Output, Dictionary<string, HashSet<string>> Options);

// The endpoint is supplied only by the Hub-owned, ready RunPanel session.
internal sealed class NodeRegistry
{
    private static readonly HttpClient Local = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 32 * 1024 * 1024 };
    private readonly Dictionary<string, NodeSchema> nodes = new(StringComparer.Ordinal);

    internal int Count => nodes.Count;
    internal NodeSchema? Find(string type) => nodes.GetValueOrDefault(type);

    internal static async Task<NodeRegistry> ReadAsync(Uri endpoint, CancellationToken token)
    {
        if (endpoint.Scheme != "http" || endpoint.Host != "127.0.0.1" || endpoint.AbsolutePath != "/object_info" ||
            endpoint.UserInfo != "" || endpoint.Query != "" || endpoint.Fragment != "")
            throw new InvalidDataException("只能读取本工作区的本机节点列表。");
        var response = await Local.GetByteArrayAsync(endpoint, token).ConfigureAwait(false);
        return Parse(response);
    }

    internal static NodeRegistry Parse(ReadOnlyMemory<byte> bytes)
    {
        using var document = JsonDocument.Parse(bytes);
        var result = new NodeRegistry();
        if (document.RootElement.ValueKind == JsonValueKind.Object)
        {
            foreach (var item in document.RootElement.EnumerateObject())
            {
                var schema = item.Value;
                var input = schema.Get("input");
                if (input.ValueKind != JsonValueKind.Object) continue;
                var options = new Dictionary<string, HashSet<string>>();
                foreach (var selector in Selector.For(item.Name))
                {
                    var field = input.Get("required").Get(selector.Field);
                    if (field.ValueKind == JsonValueKind.Undefined) field = input.Get("optional").Get(selector.Field);
                    if (field.ValueKind != JsonValueKind.Array || field.GetArrayLength() == 0) continue;
                    var list = field[0];
                    if (list.ValueKind != JsonValueKind.Array && field.GetArrayLength() > 1)
                        list = field[1].Get("options");
                    // Legacy combos list strings. Dynamic combos use { key, inputs } objects.
                    var values = list.Items().Select(v => v.Text() ?? v.Get("key").Text()).OfType<string>()
                        .ToHashSet(StringComparer.Ordinal);
                    if (values.Count > 0) options.Add(selector.Field, values);
                }
                result.nodes[item.Name] = new(schema.Get("python_module").Text(),
                    schema.Get("output_node").ValueKind == JsonValueKind.True, options);
            }
        }
        if (result.Count == 0) throw new InvalidDataException("服务没有返回可识别的节点列表。");
        return result;
    }
}

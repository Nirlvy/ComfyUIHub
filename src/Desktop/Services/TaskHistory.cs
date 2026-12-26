namespace Hub;

// Keep only structured progress from the current attempt. No stdout, local paths or proxy URLs.
internal sealed class TaskHistory
{
    private readonly Queue<string> entries = new();
    private string? previous;
    private readonly HashSet<string> started = [];
    private const int Limit = 48;

    internal string[] Snapshot() => entries.ToArray();

    internal void Start()
    {
        entries.Clear();
        started.Clear();
        previous = null;
        Add("开始处理");
    }

    internal bool Add(string line)
    {
        if (line == previous) return false;
        previous = line;
        if (entries.Count == Limit) entries.Dequeue();
        entries.Enqueue($"{DateTime.Now:HH:mm:ss}    {line}");
        return true;
    }

    internal static bool IsDownload(string stage) => stage is "连接中" or "下载中" or "重试" or "复用缓存" or
        "校验通过" or "来源不可用" or "镜像低速，切换官方";

    internal static string Stage(string stage) => IsDownload(stage) || stage is "安装依赖" or "保存快照" or
        "创建工作区" or "复制工作区" or "复用已安装的运行环境" or "核对 Python 和包版本" or "核对插件来源" or
        "核对节点和选项" or "核对快照" or "核验共享环境" or "核验共享文件" or "检查依赖" or "解析依赖" or
        "启动副本" or "添加插件" or "验证副本" or "验证私有依赖" or "验证运行时" or "准备 Python" or
        "准备工作区依赖" or "准备共享文件" or "核验工作区依赖" or "准备本体" ? stage : "处理中";

    internal bool Record(Transfer t)
    {
        var stage = Stage(t.Stage);
        if (stage == "处理中") return false;
        var fields = new List<string> { stage };
        if (IsDownload(stage))
        {
            if (stage == "下载中" && !started.Add(t.Item)) return false;
            if (stage is "校验通过" or "重试" or "来源不可用") started.Remove(t.Item);
            if (t.Source.Length > 0)
                fields.Add(t.Source is "本地" or "官方" or "清华 TUNA" or "上海交大" or "GitHub" ? t.Source : "自定义镜像");
        }
        if ((IsDownload(stage) || stage is "准备 Python" or "验证运行时" or "验证私有依赖" or
            "准备共享文件" or "核验共享文件" or "添加插件" or "核对 Python 和包版本") && t.Item.Length is > 0 and <= 64 &&
            t.Item.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or '+'))
            fields.Add(t.Item);
        if (stage == "校验通过" && t.Total > 0) fields.Add($"{t.Done}/{t.Total}");
        return Add(string.Join("  ·  ", fields));
    }
}

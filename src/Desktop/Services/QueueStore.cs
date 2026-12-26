using System.IO;
using System.Text.Json;

namespace Hub;

internal sealed record QueueEntry(string Id, string Title, string Detail, string Created, string Updated,
    string Status, string Message, WorkspaceRequest Request, string[]? Steps = null)
{
    public bool CanRun => Status is "等待中" or "待恢复" or "已取消" or "失败";
    public string Color => Status switch
    {
        "处理中" => "#0067C0",
        "已完成" => "#147346",
        "失败" => "#B3261E",
        "待恢复" => "#9A5400",
        _ => "#465D73"
    };
    public string Summary => Message.Length == 0 ? Detail : Message;
    public string When => Updated.Length >= 16 ? Updated[5..16] : Updated;
}

// Job IDs are recorded in the same SQLite commit as workspace changes. A crash after that
// commit but before the UI receives the reply must never apply the same change twice.
internal sealed class QueueStore(string parent)
{
    private readonly string path = Path.Combine(parent, "HubTasks.json");
    private string? previous;
    public List<QueueEntry> Entries { get; private set; } = [];
    public static string Now() => DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
    public static bool Supports(string action) => action is "install" or "create" or "clone" or "switch"
        or "flow-apply" or "flow-copy"
        or "plugins" or "change" or "trial" or "restore" or "package-apply" or "core-add" or "plugin-add" or "package-add";

    public void Read(Catalog catalog)
    {
        if (!File.Exists(path)) return;
        if (new FileInfo(path).Length > 4 * 1024 * 1024)
            throw new InvalidDataException("任务记录过大，请核对 HubTasks.json。");
        previous = File.ReadAllText(path);
        var rows = JsonSerializer.Deserialize<List<QueueEntry>>(previous, Scanner.Json)
            ?? throw new InvalidDataException("任务记录为空。");
        var ids = new HashSet<string>();
        foreach (var row in rows)
        {
            if (row?.Request == null || !Guid.TryParseExact(row.Id, "N", out _) || !ids.Add(row.Id) ||
                row.Request.Local != null || row.Request.Wheel != null || row.Request.Choices != null ||
                row.Request.Workflow != null || row.Request.Workflows != null || !Supports(row.Request.Action) ||
                row.Title == null || row.Detail == null || row.Message == null || row.Updated == null)
                throw new InvalidDataException("任务记录无效，已停止排队。请核对 HubTasks.json。");
            bool committed = catalog.Receipts?.Contains(row.Id) == true;
            var status = committed ? "已完成" : row.Status is "处理中" or "等待中" ? "待恢复" : row.Status;
            var message = committed ? "" : status == "待恢复" ? "上次未完成，选择任务后可从缓存继续。" : row.Message;
            Entries.Add(row with { Request = row.Request with { Network = null, Parent = parent, Job = row.Id },
                Status = status, Message = message });
        }
    }

    public void Save(IEnumerable<QueueEntry> rows)
    {
        var next = rows.ToList();
        // Keep all unresolved requests, but bound successful history.
        var old = next.Where(x => x.Status == "已完成").OrderByDescending(x => x.Updated).Skip(80).ToHashSet();
        next.RemoveAll(old.Contains);
        var payload = JsonSerializer.Serialize(next.Select(x => x with
            { Request = x.Request with { Parent = "", Network = null } }).ToArray(), Scanner.Json);
        if (System.Text.Encoding.UTF8.GetByteCount(payload) > 4 * 1024 * 1024)
            throw new InvalidDataException("任务记录已满，请先移除不需要的记录。");
        string staging = path + "." + Guid.NewGuid().ToString("N");
        using var guard = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite,
            FileShare.None, 1, FileOptions.DeleteOnClose);
        if ((File.Exists(path) ? File.ReadAllText(path) : null) != previous)
            throw new IOException("任务列表已在其他窗口中更改，请重新打开 Hub。");
        try
        {
            File.WriteAllText(staging, payload);
            File.Move(staging, path, true);
        }
        finally { if (File.Exists(staging)) File.Delete(staging); }
        previous = payload;
        Entries = next;
    }

    public QueueEntry Add(WorkspaceRequest request, string title, string details, bool first)
    {
        string id = Guid.NewGuid().ToString("N");
        var entry = new QueueEntry(id, title, details, Now(), Now(), "等待中", "",
            request with { Parent = parent, Network = null, Job = id });
        Save(first ? Entries.Prepend(entry) : Entries.Append(entry));
        return entry;
    }

    public void Set(QueueEntry row, string status, string message = "", string[]? steps = null)
    {
        Save(Entries.Select(x => x.Id != row.Id ? x : x with
            { Status = status, Steps = steps ?? x.Steps, Updated = Now(), Message = message.Length > 900 ? message[..900] : message }));
    }
}

using System.IO;
using System.Text.Json;

namespace Hub;

// Browser handoff and explicitly viewed Hub details are separate from selection or disk mtime.
internal sealed class ResumeHistory
{
    private sealed record State(string? BrowserWorkspace, Dictionary<string, View> Viewed);
    internal sealed record View(string RelativePath, DateTimeOffset At);

    private State state = new(null, []);
    private readonly string? file;
    internal string? BrowserWorkspace => state.BrowserWorkspace;
    internal View? ViewedIn(string id) => state.Viewed.GetValueOrDefault(id);

    internal ResumeHistory(string? library = null)
    {
        if (library == null) return;
        try
        {
            string path = Path.Combine(Scanner.CheckedPath(library), "HubRecents.json");
            if (File.Exists(path))
            {
                if (new FileInfo(Scanner.CheckedPath(path)).Length > 1024 * 1024) return;
                var saved = JsonSerializer.Deserialize<State>(File.ReadAllText(path), Scanner.Json);
                if (saved?.Viewed == null) return;
                state = saved;
            }
            file = path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException) { }
    }

    internal void OpenedBrowser(string workspace)
    {
        if (workspace == state.BrowserWorkspace) return;
        state = state with { BrowserWorkspace = workspace };
        Save();
    }

    internal void ViewedDetails(string workspace, string relativePath)
    {
        state.Viewed[workspace] = new(relativePath, DateTimeOffset.UtcNow);
        Save();
    }

    private void Save()
    {
        if (file == null) return;
        string temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            try
            {
                using (var output = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    JsonSerializer.Serialize(output, state, Scanner.Json);
                File.Move(temp, file, true);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Session history still works. */ }
    }
}

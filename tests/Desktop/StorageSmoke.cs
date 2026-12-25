#if DEBUG
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Hub;

public partial class WorkspacePage
{
    internal async Task StorageSmoke()
    {
        if (Library != Path.GetFullPath("build/checks/工作区验收")) throw new InvalidDataException("Missing disposable library");
        var active = catalog.Workspaces[0];
        var other = catalog.Workspaces.Last(w => w.Name.StartsWith("GGUF 试用 "));
        var first = new WorkspaceFiles(Library, active);
        var second = new WorkspaceFiles(Library, other);
        var prior = new WorkspaceFiles(Library, active with { Current = active.Versions.Last().Id });
        if (first.Folder("models") != second.Folder("models")) throw new InvalidDataException("Model path not shared");
        foreach (string key in new[] { "input", "output" })
        {
            if (first.Folder(key) == second.Folder(key) || first.Folder(key) != prior.Folder(key))
                throw new InvalidDataException("Files did not stay with the workspace");
        }
        string tag = Guid.NewGuid().ToString("N");
        string checkpoint = tag + ".safetensors";
        string picture = tag + ".png";
        string oldFile = "legacy-" + checkpoint;
        string legacyPath = Path.Combine(other.Active.Path, "ComfyUI", "models", "checkpoints");
        Directory.CreateDirectory(legacyPath);
        var markers = new List<string>();
        string Add(string folder, string name)
        {
            string path = Path.Combine(folder, name);
            if (File.Exists(path)) throw new IOException("Fixture conflict");
            markers.Add(path);
            return path;
        }
        try
        {
            File.WriteAllText(Add(Path.Combine(first.Folder("models"), "checkpoints"), checkpoint), "path enumeration only");
            File.WriteAllText(Add(legacyPath, oldFile), "path enumeration only");
            byte[] png = File.ReadAllBytes(Path.GetFullPath("build/screenshots/first-install.png"));
            foreach (string key in new[] { "input", "output" })
                File.WriteAllBytes(Add(first.Folder(key), picture), png);
            string a = await CheckService(active, first, png, picture, checkpoint, oldFile, false);
            markers.Add(a);
            var original = File.ReadAllBytes(a);
            other = other with { LegacyAssets = new() { ["models"] = other.Current } };
            string b = await CheckService(other, new WorkspaceFiles(Library, other), png, picture, checkpoint, oldFile, true);
            markers.Add(b);
            if (Path.GetFileName(a) != Path.GetFileName(b) || a == b ||
                !original.SequenceEqual(File.ReadAllBytes(a)) || original.SequenceEqual(File.ReadAllBytes(b)))
                throw new InvalidDataException("ComfyUI did not isolate identically named outputs");
        }
        finally
        {
            foreach (var file in markers) File.Delete(file);
        }
    }

    private static async Task<string> SaveSwatch(HttpClient http, WorkspaceFiles files, string prefix, bool blue)
    {
        var prompt = new Dictionary<string, object> {
            ["1"] = new { class_type = "EmptyImage", inputs = new { width = 16, height = 16, batch_size = 1,
                color = blue ? 0x0000FF : 0xFF0000 } },
            ["2"] = new { class_type = "SaveImage", inputs = new { images = new object[] { "1", 0 }, filename_prefix = prefix } }
        };
        using var response = await http.PostAsJsonAsync("prompt", new { prompt });
        response.EnsureSuccessStatusCode();
        string id = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("prompt_id").GetString()!;
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed.TotalSeconds < 40)
        {
            var recent = await http.GetFromJsonAsync<JsonElement>("history/" + id);
            if (!recent.TryGetProperty(id, out var result)) { await Task.Delay(200); continue; }
            if (result.GetProperty("status").GetProperty("status_str").GetString() != "success")
                throw new InvalidDataException("ComfyUI test workflow failed " + result.GetProperty("status"));
            var image = result.GetProperty("outputs").GetProperty("2").GetProperty("images")[0];
            string name = image.GetProperty("filename").GetString()!;
            if (name != Path.GetFileName(name) || !name.StartsWith(prefix + "_", StringComparison.Ordinal) ||
                image.GetProperty("type").GetString() != "output" || image.GetProperty("subfolder").GetString() != "")
                throw new InvalidDataException("Unexpected output " + image);
            string file = Path.Combine(files.Folder("output"), name);
            using var stream = File.OpenRead(file);
            var bitmap = new PngBitmapDecoder(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
            if (bitmap.PixelWidth != 16 || bitmap.PixelHeight != 16) throw new InvalidDataException("Test image size");
            byte[] pixels = new byte[16 * 16 * 3];
            new FormatConvertedBitmap(bitmap, PixelFormats.Rgb24, null, 0).CopyPixels(pixels, 16 * 3, 0);
            if (pixels[0] != (blue ? 0 : 255) || pixels[1] != 0 || pixels[2] != (blue ? 255 : 0))
                throw new InvalidDataException("Test image color mismatch");
            return file;
        }
        throw new TimeoutException("No output from test workflow");
    }

    private async Task<string> CheckService(WorkspaceItem item, WorkspaceFiles files, byte[] png, string picture,
                                    string model, string legacy, bool old)
    {
        var group = catalog.Groups.Single(g => g.Id == item.Active.Group);
        if (group.Device != "cpu") throw new InvalidOperationException("Only CPU fixtures are supported");
        int port;
        using (var socket = new TcpListener(IPAddress.Loopback, 0))
        {
            socket.Start();
            port = ((IPEndPoint)socket.LocalEndpoint).Port;
        }
        var start = files.Launch(group, port, false);
        start.ArgumentList.Add("--offline");
        start.ArgumentList.Add("--disable-assets");
        start.ArgumentList.Add("--disable-all-custom-nodes");
        start.RedirectStandardOutput = start.RedirectStandardError = true;
        string cache = Path.Combine(item.Active.Path, "cache");
        Directory.CreateDirectory(cache);
        foreach (string env in new[] { "USERPROFILE", "APPDATA", "LOCALAPPDATA", "TMP", "TEMP" })
            start.Environment[env] = cache;
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        try
        {
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false })
                { BaseAddress = new Uri($"http://127.0.0.1:{port}/"), Timeout = TimeSpan.FromSeconds(10) };
            var watch = Stopwatch.StartNew();
            for (;;)
            {
                if (process.HasExited)
                {
                    var log = (await output) + (await errors);
                    throw new InvalidOperationException(log[Math.Max(0, log.Length - 900)..]);
                }
                if (watch.Elapsed.TotalSeconds > 120) throw new TimeoutException("ComfyUI did not start");
                try
                {
                    var status = await http.GetStringAsync("system_stats");
                    if (!status.Contains(port.ToString())) throw new InvalidDataException("Unexpected listener");
                    break;
                }
                catch (HttpRequestException) { await Task.Delay(400); }
            }
            var names = JsonSerializer.Deserialize<string[]>(await http.GetStringAsync("models/checkpoints"))!;
            if (!names.Contains(model) || names.Contains(legacy) != old)
                throw new InvalidDataException("Model lookup failed " + group.Source);
            foreach (var kind in new[] { "input", "output" })
            {
                using var reply = await http.GetAsync($"view?type={kind}&filename={picture}");
                if (old ? reply.StatusCode != HttpStatusCode.NotFound :
                    !reply.IsSuccessStatusCode || !(await reply.Content.ReadAsByteArrayAsync()).SequenceEqual(png))
                    throw new InvalidDataException($"Unexpected {kind} response {reply.StatusCode} in {group.Source}");
            }
            return await SaveSwatch(http, files, "hub_" + Path.GetFileNameWithoutExtension(picture), old);
        }
        finally
        {
            Ipc.Stop(process);
            await process.WaitForExitAsync();
        }
    }
}
#endif

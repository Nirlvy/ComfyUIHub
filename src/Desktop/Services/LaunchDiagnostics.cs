using System.Diagnostics;
using System.Globalization;

namespace Hub;

internal static class LaunchDiagnostics
{
    internal static string Selection(RuntimeGroup group) => LaunchProfile.IsCpu(group) ? "CPU" : "GPU";

    // Never serialize the environment, interpreter paths, profile names, raw exception or server text.
    internal static string Command(ProcessStartInfo start)
    {
        var args = start.ArgumentList;
        var parts = new List<string> { "python.exe" };
        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i];
            string Value() => ++i < args.Count ? args[i] : "";
            switch (arg)
            {
                case "--input-directory": case "--output-directory": case "--temp-directory":
                case "--models-directory": case "--extra-model-paths-config":
                    Value();
                    parts.Add(arg + " <本地路径>");
                    break;
                case "--port": case "--cuda-device": case "--reserve-vram":
                    string value = Value();
                    bool numeric = value.Length <= 12 && decimal.TryParse(value, NumberStyles.AllowDecimalPoint,
                        CultureInfo.InvariantCulture, out _);
                    parts.Add(arg + " " + (arg == "--port" && value == "0" ? "<自动分配>" : numeric ? value : "<隐藏>"));
                    break;
                case "--preview-method":
                    var method = Value();
                    parts.Add(arg + " " + (LaunchProfile.PreviewOptions.ContainsKey(method) ? method : "<隐藏>"));
                    break;
                case "-B": case "-s": case "-E": case "-X": case "utf8": case "-u": case "main.py":
                case "--listen": case "127.0.0.1": case "--disable-auto-launch": case "--auto-launch":
                case "--cpu": case "--offline":
                    parts.Add(arg);
                    break;
                default:
                    parts.Add(LaunchProfile.MemoryOptions.ContainsKey(arg) || LaunchProfile.AttentionOptions.ContainsKey(arg)
                        || LaunchProfile.CacheOptions.ContainsKey(arg) || LaunchProfile.PrecisionOptions.ContainsKey(arg)
                        ? arg : "<隐藏>");
                    break;
            }
        }
        return string.Join(" ", parts);
    }
}

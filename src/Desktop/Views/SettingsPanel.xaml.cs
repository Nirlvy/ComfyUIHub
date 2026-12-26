using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace Hub;

internal sealed record Preferences(string Mode, string Proxy, string? Workspace,
    LaunchProfile[]? Profiles = null, int Selected = 0, ModelDirectory[]? Models = null,
    int Port = 0, bool Browser = true, string[]? PypiMirrors = null, string[]? TorchMirrors = null)
{
    internal LaunchProfile[] Options => Profiles ?? LaunchProfile.Defaults;
    internal NetworkSettings Downloads => new(Mode, Proxy, PypiMirrors: PypiMirrors, TorchMirrors: TorchMirrors);
}

public partial class SettingsPanel : UserControl
{
    private string file = "";
    private bool loading, invalidConfig;
    private readonly List<LaunchProfile> drafts = [];
    private int editing = -1;
    internal Preferences Saved { get; private set; } = new("cn", "", null);
    internal WorkspacePage Host { get; set; } = null!;

    public SettingsPanel()
    {
        InitializeComponent();
        StartTab.IsChecked = true;
        Vram.ItemsSource = LaunchProfile.MemoryOptions;
        Precision.ItemsSource = LaunchProfile.PrecisionOptions;
        Attention.ItemsSource = LaunchProfile.AttentionOptions;
        Preview.ItemsSource = LaunchProfile.PreviewOptions;
        Cache.ItemsSource = LaunchProfile.CacheOptions;
        var choices = new Dictionary<string, string> { ["*"] = "模型根目录" };
        foreach (var name in WorkspaceFiles.Categories) choices[name] = name;
        Category.ItemsSource = choices;
        Category.SelectedIndex = 0;
        foreach (var control in new[] { Vram, Precision, Attention, Preview, Cache })
            control.SelectionChanged += (_, _) => ShowArgs();
        Gpu.TextChanged += (_, _) => ShowArgs();
        Reserve.TextChanged += (_, _) => ShowArgs();
        Offline.Click += (_, _) => ShowArgs();
        Mirror.SelectionChanged += (_, _) => NetworkHint();
        Proxy.SelectionChanged += (_, _) => NetworkHint();
    }

    private void SwitchTab(object sender, RoutedEventArgs e)
    {
        if (sender != NetworkTab) EndInstallNetwork();
        Startup.Visibility = sender == StartTab ? Visibility.Visible : Visibility.Collapsed;
        Folders.Visibility = sender == FolderTab ? Visibility.Visible : Visibility.Collapsed;
        Network.Visibility = sender == NetworkTab ? Visibility.Visible : Visibility.Collapsed;
        About.Visibility = sender == AboutTab ? Visibility.Visible : Visibility.Collapsed;
        SaveBar.Visibility = sender == AboutTab ? Visibility.Collapsed : Visibility.Visible;
        Viewport.ScrollToHome();
    }

    private void Tell(string text, bool error = false)
    {
        Feedback.Text = text;
        Feedback.Foreground = error ? Brushes.Firebrick : Brushes.DarkSlateGray;
    }

    internal void Load(string parent)
    {
        file = Path.Combine(parent, "HubSettings.json");
        invalidConfig = false;
        Saved = new("cn", "", null);
        try
        {
            if (File.Exists(file))
            {
                var p = JsonSerializer.Deserialize<Preferences>(File.ReadAllText(file), Scanner.Json);
                if (p?.Proxy == null || p.Mode is not ("cn" or "official") || p.Port is < 0 or > 65535 ||
                    p.Selected < 0 || p.Selected >= p.Options.Length ||
                    p.Options.Any(x => x is null || x.Gpu == null || x.Reserve == null) ||
                    p.Models?.Any(x => x == null || x.Category == null || string.IsNullOrWhiteSpace(x.Path)) == true)
                    throw new JsonException();
                foreach (var option in p.Options) option.Arguments(false);
                Saved = p;
            }
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            invalidConfig = true;
            Tell("无法读取 HubSettings.json，暂用默认值。请检查配置后重新打开。", true);
        }
        LoadNetwork();
        Browser.IsChecked = Saved.Browser;
        Port.Text = Saved.Port.ToString();
        var previous = Path.Combine(parent, "ComfyUI-HubData", "models");
        DefaultModels.Text = Directory.Exists(previous) ? previous : Path.Combine(parent, "models");
        AboutRoot.Text = Path.Combine(parent, "ComfyUI-HubData");
        Paths.Items.Clear();
        foreach (var path in Saved.Models ?? []) Paths.Items.Add(path);
        drafts.Clear();
        drafts.AddRange(Saved.Options);
        ShowProfile(Saved.Selected);
    }

    private void LoadNetwork()
    {
        Mirror.SelectedIndex = Saved.Mode == "official" ? 1 : 0;
        Proxy.SelectedIndex = Saved.Proxy switch { "" => 0, "system" => 1, _ => 2 };
        ProxyAddress.Text = Proxy.SelectedIndex == 2 ? Saved.Proxy : "";
        Pypi.Text = string.Join(Environment.NewLine, Saved.PypiMirrors ?? []);
        TorchSources.Text = string.Join(Environment.NewLine, Saved.TorchMirrors ?? []);
        NetworkHint();
    }

    private bool installNetwork;

    internal void EditInstallNetwork()
    {
        NetworkTab.IsChecked = true;
        installNetwork = true;
        BackToInstall.Visibility = Visibility.Visible;
        SavePreferences.Content = "保存并返回安装";
        Tell("仅保存镜像和代理，保留本次安装选择。");
        Viewport.ScrollToHome();
        Mirror.Focus();
    }

    internal void EndInstallNetwork()
    {
        if (!installNetwork) return;
        installNetwork = false;
        BackToInstall.Visibility = Visibility.Collapsed;
        SavePreferences.Content = "保存设置";
        Tell("启动设置与模型目录在下次启动时生效。");
    }

    private void DiscardNetwork(object sender, RoutedEventArgs e)
    {
        LoadNetwork();
        Host.ReturnFromNetwork();
    }

    private void NetworkHint()
    {
        ProxyAddress.Visibility = Proxy.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        Custom.Visibility = Mirror.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        SourceHint.Text = Mirror.SelectedIndex == 0
            ? "按行尝试自定义镜像，再尝试内置镜像和官方源。安装前按发行清单校验文件。"
            : "从 PyPI 和 PyTorch 官方源下载。忽略下面保存的镜像地址。";
    }

    private LaunchProfile Draft() => new(drafts[editing].Name, (string)Vram.SelectedValue,
        (string)Precision.SelectedValue, (string)Attention.SelectedValue, (string)Preview.SelectedValue,
        (string)Cache.SelectedValue, Reserve.Text.Trim(), Gpu.Text.Trim(), Offline.IsChecked == true);

    internal void ShowArgs()
    {
        if (loading || editing < 0 || Host == null) return;
        var profile = Draft();
        try
        {
            var group = Host.ActiveRuntime;
            bool cpu = group != null && LaunchProfile.IsCpu(group);
            var args = profile.Arguments(cpu);
            Args.Text = args.Length > 0 ? "附加参数   " + string.Join(' ', args) : "使用 ComfyUI 默认参数";
            var problem = group != null && Host.Item != null ? profile.Problem(group, Host.Item.Active) : null;
            AttentionState.Foreground = problem == null ? Brushes.DarkSlateGray : Brushes.Firebrick;
            AttentionState.Text = problem ?? (group == null ? "安装后会检查注意力后端所需的包。" :
                $"当前工作区   {Host.Item?.Name}    ·    {LaunchProfile.AttentionOptions[profile.Attention]}");
        }
        catch (InvalidDataException ex) { Args.Text = ex.Message; }
    }

    private void ShowProfile(int index)
    {
        loading = true;
        editing = index;
        Profiles.ItemsSource = drafts.Select(x => x.Name).ToArray();
        Profiles.SelectedIndex = index;
        var p = drafts[index];
        Vram.SelectedValue = p.Vram;
        Precision.SelectedValue = p.Precision;
        Attention.SelectedValue = p.Attention;
        Preview.SelectedValue = p.Preview;
        Cache.SelectedValue = p.Cache;
        Reserve.Text = p.Reserve;
        Gpu.Text = p.Gpu;
        Offline.IsChecked = p.Offline;
        loading = false;
        ShowArgs();
    }

    private void ProfileChanged(object sender, SelectionChangedEventArgs e)
    {
        if (loading || Profiles.SelectedIndex < 0) return;
        if (editing >= 0) drafts[editing] = Draft();
        ShowProfile(Profiles.SelectedIndex);
    }

    private void CopyProfile(object sender, RoutedEventArgs e)
    {
        var name = Host.Prompt("复制预设", "复制当前参数，为新预设取一个名称（最多 40 个字符）。");
        if (name == null) return;
        if (name.Length > 40 || drafts.Any(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        { Tell("预设名称重复或过长。", true); return; }
        drafts[editing] = Draft();
        drafts.Add(Draft() with { Name = name });
        ShowProfile(drafts.Count - 1);
    }

    private void ResetProfile(object sender, RoutedEventArgs e)
    {
        drafts[editing] = LaunchProfile.Defaults.FirstOrDefault(x => x.Name == drafts[editing].Name)
            ?? new LaunchProfile(drafts[editing].Name);
        ShowProfile(editing);
        Tell("已恢复当前预设的默认参数。点击保存后生效。");
    }

    private void AddFolder(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "添加模型目录", Multiselect = true };
        if (picker.ShowDialog(Window.GetWindow(this)) != true) return;
        try
        {
            foreach (var path in picker.FolderNames)
            {
                string full = Scanner.CheckedPath(path);
                string type = (string)Category.SelectedValue;
                if (string.Equals(DefaultModels.Text, full, StringComparison.OrdinalIgnoreCase) ||
                    Paths.Items.Cast<ModelDirectory>().Any(x => x.Category == type &&
                        string.Equals(x.Path, full, StringComparison.OrdinalIgnoreCase)))
                { Tell("已跳过重复目录。", true); continue; }
                Paths.Items.Add(new ModelDirectory(full, type));
            }
        }
        catch (Exception ex) { Tell(ex.Message, true); }
    }

    private void RemoveFolder(object sender, RoutedEventArgs e)
    {
        if (Paths.SelectedIndex >= 0) Paths.Items.RemoveAt(Paths.SelectedIndex);
    }

    private void OpenModels(object sender, RoutedEventArgs e) => Host.OpenPath("models");
    private void OpenAppRoot(object sender, RoutedEventArgs e) => Host.OpenPath("root");

    private static string[] Mirrors(string text)
    {
        var values = text.Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.TrimEnd('/')).Distinct().ToArray();
        if (values.Length > 8 || values.Any(s => s.Length > 1024 || s.Contains('\\') || s.Contains('@') ||
                s.Any(char.IsWhiteSpace) || !Uri.TryCreate(s, UriKind.Absolute, out var url) ||
                url.Scheme != "https" || url.Port <= 0 || url.UserInfo != "" || url.Query != "" || url.Fragment != ""))
            throw new InvalidDataException("每类最多 8 个 HTTPS 镜像地址，请移除账号、密码、空格与查询参数。");
        return values;
    }

    internal NetworkSettings ReadNetwork()
    {
        string proxy = Proxy.SelectedIndex switch { 1 => "system", 2 => ProxyAddress.Text.Trim(), _ => "" };
        if (Proxy.SelectedIndex == 2 &&
            (!Uri.TryCreate(proxy, UriKind.Absolute, out var address) || address.Scheme != "http" ||
             address.Port <= 0 || address.UserInfo != "" || address.PathAndQuery != "/" ||
             address.Fragment != "" || proxy.Any(char.IsWhiteSpace) || proxy.Contains('@') || proxy.Contains('\\') ||
             !System.Text.RegularExpressions.Regex.IsMatch(proxy, @":\d{1,5}/?$")))
            throw new InvalidDataException("请填写无账号密码的 HTTP 地址和端口，例如 http://127.0.0.1:7890。");
        return new(Mirror.SelectedIndex == 0 ? "cn" : "official", proxy,
            PypiMirrors: Mirrors(Pypi.Text), TorchMirrors: Mirrors(TorchSources.Text));
    }

    internal void Save(object sender, RoutedEventArgs e)
    {
        try
        {
            var n = ReadNetwork();
            if (installNetwork)
            {
                Write(Saved with { Mode = n.Mode, Proxy = n.Proxy, PypiMirrors = n.PypiMirrors, TorchMirrors = n.TorchMirrors });
                Host.ReturnFromNetwork();
                return;
            }
            if (!ushort.TryParse(Port.Text, out ushort port)) throw new InvalidDataException("端口应为 0 至 65535。");
            drafts[editing] = Draft();
            foreach (var p in drafts) p.Arguments(false);
            var directories = Paths.Items.Cast<ModelDirectory>().ToArray();
            foreach (var m in directories)
            {
                if (!Directory.Exists(m.Path)) throw new DirectoryNotFoundException("无法读取模型目录 " + m.Path);
                Scanner.CheckedPath(m.Path);
            }
            Write(new(n.Mode, n.Proxy, Host.Item?.Id, drafts.ToArray(), editing, directories, port,
                Browser.IsChecked == true, n.PypiMirrors, n.TorchMirrors));
            Host.Render();
            Tell("设置已保存。下次启动将使用新的配置。");
        }
        catch (Exception ex) { Tell(ex.Message, true); }
    }

    internal void Remember(string? id)
    {
        if (id == null || invalidConfig || id == Saved.Workspace || file == "") return;
        try { Write(Saved with { Workspace = id }); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Tell(ex.Message, true); }
    }

    private void Write(Preferences next)
    {
        if (invalidConfig) throw new InvalidDataException("原设置文件无法读取。为避免覆盖，请先检查 HubSettings.json。");
        string temp = file + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(next, Scanner.Json));
            File.Move(temp, file, true);
            Saved = next;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}

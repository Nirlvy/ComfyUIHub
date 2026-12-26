#if DEBUG
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace Hub;

public partial class MainWindow
{
    private async Task<string> InstallStep(string input)
    {
        var page = WorkspaceView;
        var settings = page.Settings;
        switch (input)
        {
            case "install": GoTo(InstallNav); break;
            case "settings": GoTo(SettingsNav); break;
            case "queue": GoTo(QueueNav); break;
            case "task": GlobalTaskShortcut(Key.J, ModifierKeys.Control); break;
            case "top": GlobalTaskButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); break;
            case "down": (settings.IsVisible ? settings.Viewport : page.WorkspaceBody).PageDown(); break;
            case "up": (settings.IsVisible ? settings.Viewport : page.WorkspaceBody).PageUp(); break;
            case "details" when page.MachineDetails.IsVisible:
                page.MachineDetails.IsExpanded = !page.MachineDetails.IsExpanded; break;
            case "cpu" when page.Device.IsVisible: page.Device.SelectedValue = "cpu"; break;
            case "clean" when page.TemplateChoice.IsVisible: page.TemplateChoice.SelectedIndex = 0; break;
            case "common" when page.TemplateChoice.IsVisible: page.TemplateChoice.SelectedIndex = 1; break;
            case "official" when settings.Mirror.IsVisible: settings.Mirror.SelectedIndex = 1; break;
            case "cn" when settings.Mirror.IsVisible: settings.Mirror.SelectedIndex = 0; break;
            case "wait":
                while (page.Running || page.WaitingForCache) await Task.Delay(200);
                break;
            case "defaults" when settings.Pypi.IsVisible:
                settings.Pypi.Clear(); settings.TorchSources.Clear(); break;
            case "mirror" when settings.Pypi.IsVisible: settings.Pypi.Text = "https://demo.example.org/wheels"; break;
            case var edit when edit.StartsWith("name ") && page.InstallName.IsVisible:
                page.InstallName.Text = edit[5..]; break;
            case var row when row.StartsWith("row ") && page.Tasks.IsVisible:
                page.Tasks.SelectedIndex = int.Parse(row[4..]) - 1; break;
            default:
                var b = Descendants(this).OfType<ButtonBase>().FirstOrDefault(x =>
                    x.IsVisible && x.IsEnabled && x.Content?.ToString() == input);
                if (b == null || input is not ("用纯净模板创建" or "用常用模板创建" or "查看进度" or "新建工作区" or "更改镜像" or "保存并返回安装" or
                    "不保存返回" or "加入队列" or "安装并创建" or "查看日志" or "收起日志" or "开始此项" or "查看工作区" or "收起" or "添加环境安装"))
                    return "Choose a visible action";
                if (b == page.NewGroup || b == page.AddToQueue || b == page.RunTask)
                {
                    bool cached = page.TemplateChoice.SelectedIndex == 0 && page.Estimate.Text.Contains("均在本机");
                    bool bundled = page.Library == System.IO.Path.GetFullPath("build/checks/install-test") &&
                        page.TemplateChoice.SelectedIndex == 1 && page.Estimate.Text.Contains("复用已安装") &&
                        settings.Saved is { Proxy: "", PypiMirrors: null or [], TorchMirrors: null or [] };
                    if (page.Device.SelectedValue is not "cpu" || page.PythonChoice.Text != "3.13.17" ||
                        page.TorchChoice.Text != "2.9.1" || !(cached || bundled))
                        return "Choose the cached clean CPU template";
                }
                b.BringIntoView();
                b.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, b));
                break;
        }
        return "";
    }
}
#endif

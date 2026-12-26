using System.IO;
using System.Text.Json;
using System.Windows;
using Microsoft.Win32;

namespace Hub;

public partial class HomePage
{
    private LocalProjects? projects;
    private string? projectLibrary, folder;
    private ProjectPreview? preview;

    private static string ProjectError(Exception ex) => ex switch
    {
        BadImageFormatException => "解释器不是有效的 Windows 程序，请选择实际的 python.exe。",
        FileNotFoundException or DirectoryNotFoundException => "项目或解释器已移动，请重新选择。",
        UnauthorizedAccessException => "没有读取或登记权限，请检查目录访问权限。",
        InvalidDataException => ex.Message,
        JsonException => "本机项目记录无法读取，已保留原文件。",
        _ => "文件正在使用或路径无效，请检查后重试。"
    };

    private void ProjectFeedback(string message)
    {
        ProjectMessage.Text = message;
        ProjectMessage.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void LoadProjects(string root)
    {
        if (root == projectLibrary) return;
        projectLibrary = root;
        projects = new LocalProjects(root);
        preview = null;
        folder = null;
        ProjectPane.Visibility = RegisteredPane.Visibility = Visibility.Collapsed;
        Registered.ItemsSource = null;
        ProjectFeedback("");
        try { ShowEntries(projects.Read()); }
        catch (Exception ex) { ProjectFeedback(ProjectError(ex)); }
    }

    private void ShowEntries(LocalProject[] entries)
    {
        Registered.ItemsSource = entries;
        RegisteredPane.Visibility = entries.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        RegisteredPane.Header = $"本机项目  ·  已登记 {entries.Length} 项  ·  只读";
    }

    internal void ChooseProject()
    {
        var dialog = new OpenFolderDialog { Title = "选择 ComfyUI 本体目录或上一级目录", Multiselect = false };
        if (dialog.ShowDialog(WindowHost) == true) PreviewProject(dialog.FolderName);
    }

    private void ReselectProject(object sender, RoutedEventArgs e) => ChooseProject();

    private void SelectInterpreter(object sender, RoutedEventArgs e)
    {
        if (folder == null) return;
        var dialog = new OpenFileDialog { Title = "选择本机 Python 解释器", Filter = "Python 解释器|python.exe", CheckFileExists = true };
        if (dialog.ShowDialog(WindowHost) == true) PreviewProject(folder, dialog.FileName);
    }

    internal void PreviewProject(string path, string? interpreter = null)
    {
        if (projects == null) return;
        folder = path;
        preview = null;
        ProjectFeedback("");
        ProjectPane.Visibility = Visibility.Visible;
        RegisteredPane.IsExpanded = false;
        RegisterButton.IsEnabled = PythonButton.IsEnabled = false;
        ProjectPath.Text = "原目录   " + path;
        InterpreterPath.Text = "";
        try
        {
            preview = projects.Preview(path, interpreter);
            ProjectPath.Text = "项目目录   " + preview.Core;
            InterpreterPath.Text = "解释器   " + (preview.Python ?? "尚未选择");
            PythonButton.IsEnabled = true;
            bool duplicate = projects.Read().Any(p => p.Core.Equals(preview.Core, StringComparison.OrdinalIgnoreCase));
            RegisterButton.IsEnabled = !duplicate && preview.Python != null;
            ProjectStatus.Text = duplicate ? "这个目录已经登记，请在本机项目中核对路径。" :
                preview.Python == null ? "已识别 ComfyUI。无法确定唯一有效的 Python，请手动选择 python.exe。" :
                "已识别本体和解释器文件。尚未验证版本或依赖。";
        }
        catch (Exception ex)
        {
            ProjectStatus.Text = ProjectError(ex);
            PythonButton.IsEnabled = interpreter != null;
        }
        HomeScroll.ScrollToHome();
        (RegisterButton.IsEnabled ? RegisterButton : PythonButton.IsEnabled ? PythonButton : CancelLocal).Focus();
    }

    private void RegisterProject(object sender, RoutedEventArgs e)
    {
        if (projects == null || preview == null || folder == null || !RegisterButton.IsEnabled) return;
        try
        {
            ShowEntries(projects.Register(folder, preview));
            CancelProject();
            RegisteredPane.IsExpanded = true;
            ProjectFeedback("已登记本机路径。可随时核对文件位置。");
            HomeScroll.ScrollToHome();
        }
        catch (Exception ex)
        {
            RegisterButton.IsEnabled = false;
            ProjectStatus.Text = ProjectError(ex);
        }
    }

    private void InspectProject(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not LocalProject entry || projects == null) return;
        try
        {
            projects.Preview(entry.Core, entry.Python);
            ProjectFeedback("项目和解释器文件仍在原位置。未运行项目或解释器。");
        }
        catch (Exception ex) { ProjectFeedback(ProjectError(ex)); }
    }

    internal void CancelProject()
    {
        ProjectPane.Visibility = Visibility.Collapsed;
        preview = null;
        folder = null;
        WindowHost.ImportLocal.Focus();
    }

    private void CancelImport(object sender, RoutedEventArgs e) => CancelProject();
}

#if DEBUG
using System.IO;
using System.Windows;
using System.Windows.Controls.Primitives;

namespace Hub;

public partial class MainWindow
{
    private async Task ProjectImportSmoke(Func<string, Task> capture)
    {
        string temp = Path.GetFullPath("build/checks/projects-" + Guid.NewGuid().ToString("N"));
        string library = Directory.CreateDirectory(Path.Combine(temp, "Hub")).FullName;
        string source = Directory.CreateDirectory(Path.Combine(temp, "本机项目")).FullName;
        string core = Path.Combine(source, "ComfyUI");
        string python = Path.Combine(temp, "python.exe");
        string registry = Path.Combine(library, "HubLocalProjects.json");
        void Click(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
        string[] Files(string root) => Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories)
            .Order().Select(p => p + "|" + File.GetLastWriteTimeUtc(p).Ticks).ToArray();
        try
        {
            Width = 940; Height = 620;
            await LoadLibrary(library);
            await WorkspaceView.Detection;
            GoTo(HomeNav);
            Require(Home.Welcome.IsVisible && ImportLocal.Focus(), "Empty library or keyboard entry");
            await capture("local-start-empty");
            var appFiles = Files(library);
            Home.PreviewProject(source);
            Require(Home.ProjectStatus.Text.Contains("main.py") && !Home.RegisterButton.IsEnabled, "Unclear empty directory");
            await capture("local-import-error");
            Directory.CreateDirectory(Path.Combine(core, "comfy"));
            File.WriteAllText(Path.Combine(core, "main.py"), "raise Exception('Do not run')");
            File.WriteAllText(Path.Combine(core, "nodes.py"), "raise Exception('Do not run')");
            File.WriteAllText(Path.Combine(core, "comfy/cli_args.py"), "raise Exception('Do not run')");
            Home.PreviewProject(source);
            Require(!Home.RegisterButton.IsEnabled && Home.PythonButton.IsEnabled && Home.ProjectStatus.Text.Contains("Python"), "Missing Python");
            await capture("local-import-missing");
            File.WriteAllText(python, "not a PE");
            Home.PreviewProject(source, python);
            Require(!Home.RegisterButton.IsEnabled && Home.PythonButton.IsEnabled, "Fake interpreter accepted");
            File.Copy(Path.GetFullPath(".tools/analysis/python.exe"), python, true);
            Home.PreviewProject(source, python);
            Require(Home.RegisterButton.IsEnabled && Home.ProjectPath.Text.Contains(core) && Home.InterpreterPath.Text.Contains(python),
                "Missing preview paths " + Home.ProjectStatus.Text);
            Click(Home.CancelLocal);
            Require(Files(library).SequenceEqual(appFiles) && !Home.ProjectPane.IsVisible, "Cancel changed files");
            Home.PreviewProject(core, python);
            File.AppendAllText(Path.Combine(core, "main.py"), "\n# changed");
            Click(Home.RegisterButton);
            Require(!File.Exists(registry) && Home.ProjectStatus.Text.Contains("变化"), "Stale project registered");
            string embedded = Path.Combine(Directory.CreateDirectory(Path.Combine(source, "python_embeded")).FullName, "python.exe");
            File.WriteAllText(embedded, "invalid interpreter");
            Home.PreviewProject(source);
            Require(!Home.RegisterButton.IsEnabled && Home.PythonButton.IsEnabled, "Invalid automatic Python blocked manual choice");
            Home.PreviewProject(source, python);
            Require(Home.RegisterButton.IsEnabled, "Could not replace invalid interpreter");
            File.Copy(python, embedded, true);
            var before = Files(source);
            Home.PreviewProject(source);
            Require(Home.RegisterButton.IsEnabled && Home.InterpreterPath.Text.Contains(embedded), "Auto detection");
            Width = 1250; Height = 820;
            await capture("local-import-preview");
            Click(Home.RegisterButton);
            var saved = new LocalProjects(library).Read();
            Require(saved.Length == 1 && saved[0] == new LocalProject(core, embedded) && WorkspaceView.Item == null, "Registry");
            Home.PreviewProject(source);
            Require(!Home.RegisterButton.IsEnabled && Home.ProjectStatus.Text.Contains("已经登记"), "Duplicate");
            Require(!Directory.Exists(Path.Combine(library, "ComfyUI-HubData")) && Files(source).SequenceEqual(before), "Managed or original write");
        }
        finally { Directory.Delete(temp, true); }
    }
}
#endif

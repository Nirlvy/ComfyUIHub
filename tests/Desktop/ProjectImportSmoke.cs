#if DEBUG
using System.IO;
using System.Windows;
using System.Windows.Controls.Primitives;

namespace Hub;

public partial class MainWindow
{
    private async Task ProjectImportSmoke(Func<string, Task> capture, bool portableOnly)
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
            static void CreateCore(string path)
            {
                Directory.CreateDirectory(Path.Combine(path, "comfy"));
                foreach (string marker in new[] { "main.py", "nodes.py", "comfy/cli_args.py" })
                    File.WriteAllText(Path.Combine(path, marker), "raise Exception('Do not run')");
            }
            string embedded = Path.Combine(source, "python_embeded", "python.exe");
            if (portableOnly)
            {
                CreateCore(core);
                Directory.CreateDirectory(Path.GetDirectoryName(embedded)!);
                File.Copy(Path.GetFullPath(".tools/analysis/python.exe"), embedded);
                string config = Path.Combine(core, "extra_model_paths.yaml");
                File.WriteAllText(config, "local:\n  base_path: ../assets\n");
                var original = Files(source);
                var local = new LocalProjects(library);
                Require(local.Preview(source) == local.Preview(core), "Portable preview mismatch");
                Home.PreviewProject(core);
                Require(Home.RegisterButton.IsEnabled && Home.InterpreterPath.Text.Contains(embedded), "Portable Python missing");
                await capture("portable-import");
                Click(Home.RegisterButton);
                Require(local.Read().Single() == new LocalProject(core, embedded) && Files(source).SequenceEqual(original)
                    && File.ReadAllText(config) == "local:\n  base_path: ../assets\n", "Portable registration");
                return;
            }
            await capture("local-start-empty");
            var appFiles = Files(library);
            Home.PreviewProject(source);
            Require(Home.ProjectStatus.Text.Contains("main.py") && !Home.RegisterButton.IsEnabled, "Unclear empty directory");
            await capture("local-import-error");
            CreateCore(core);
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
            Directory.CreateDirectory(Path.GetDirectoryName(embedded)!);
            File.WriteAllText(embedded, "invalid interpreter");
            Home.PreviewProject(source);
            Require(!Home.RegisterButton.IsEnabled && Home.PythonButton.IsEnabled, "Invalid automatic Python blocked manual choice");
            Home.PreviewProject(source, python);
            Require(Home.RegisterButton.IsEnabled, "Could not replace invalid interpreter");
            File.Copy(python, embedded, true);
            var projects = new LocalProjects(library);
            var outer = projects.Preview(source);
            Require(outer.Python == embedded && outer.Core == core && projects.Preview(core) == outer,
                "Portable inner and outer selections must resolve to the same preview");
            string other = Path.Combine(source, "Other");
            string nested = Path.Combine(other, "ComfyUI");
            CreateCore(nested);
            File.Copy(python, Path.Combine(Directory.CreateDirectory(Path.Combine(other, "venv", "Scripts")).FullName, "python.exe"));
            Require(projects.Preview(nested).Python == null, "Picked parent venv or grandparent interpreter");
            string renamed = Path.Combine(source, "ComfyUI-copy");
            CreateCore(renamed);
            Require(projects.Preview(renamed).Python == null, "Searched beside a non-standard core");
            string yaml = Path.Combine(core, "extra_model_paths.yaml");
            File.WriteAllText(yaml, "local:\n  base_path: ../assets\n  checkpoints: checkpoints\n");
            byte[] originalYaml = File.ReadAllBytes(yaml);
            var before = Files(source);
            Home.PreviewProject(core);
            Require(Home.RegisterButton.IsEnabled && Home.InterpreterPath.Text.Contains(embedded), "Inner auto detection");
            Width = 1250; Height = 820;
            await capture("local-import-preview");
            Click(Home.RegisterButton);
            var saved = projects.Read();
            Require(saved.Length == 1 && saved[0] == new LocalProject(core, embedded) && WorkspaceView.Item == null, "Registry");
            Home.PreviewProject(source);
            Require(!Home.RegisterButton.IsEnabled && Home.ProjectStatus.Text.Contains("已经登记") &&
                projects.Read().Length == 1, "Duplicate from outer selection");
            Require(originalYaml.SequenceEqual(File.ReadAllBytes(yaml)) &&
                !Directory.EnumerateFiles(library, "extra_model_paths.yaml", SearchOption.AllDirectories).Any(), "YAML moved, copied or changed");
            Require(!Directory.Exists(Path.Combine(library, "ComfyUI-HubData")) && Files(source).SequenceEqual(before), "Managed or original write");
            File.Copy(python, Path.Combine(Directory.CreateDirectory(Path.Combine(other, "python_embeded")).FullName, "python.exe"));
            var second = Path.Combine(Directory.CreateDirectory(Path.Combine(nested, ".venv", "Scripts")).FullName, "python.exe");
            File.Copy(python, second);
            foreach (string selection in new[] { other, nested })
            {
                Home.PreviewProject(selection);
                Require(!Home.RegisterButton.IsEnabled && Home.PythonButton.IsEnabled, "Ambiguous interpreter was selected");
                Home.PreviewProject(selection, second);
                Require(Home.RegisterButton.IsEnabled && Home.InterpreterPath.Text.Contains(second), "Manual selection lost");
                Click(Home.CancelLocal);
            }
            Require(projects.Read().Length == 1, "Manual preview changed registration");
        }
        finally { Directory.Delete(temp, true); }
    }
}
#endif

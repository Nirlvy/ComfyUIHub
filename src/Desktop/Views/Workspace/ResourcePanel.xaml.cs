using System.Windows;
using System.Windows.Controls;

namespace Hub;

public partial class ResourcePanel : UserControl
{
    private record Row(string Name, string Version, string Using, int History);
    private record Reference(int Type, string Name, string Version, string? Workspace, bool History);
    private Catalog? catalog;
    private Row[][] rows = [[], [], []];

    public ResourcePanel()
    {
        InitializeComponent();
        Kind.SelectedIndex = 0;
        Grid.SelectionChanged += (_, _) => Location.Text = Grid.SelectedItem is Row row
            ? $"{row.Name}    ·    {row.Version}    ·    {row.Using}" : "";
    }

    internal void Read(Catalog data)
    {
        if (ReferenceEquals(catalog, data)) return;
        catalog = data;
        var references = new List<Reference>();
        void Collect(RuntimeGroup group, WorkspaceItem? work, Revision? revision)
        {
            bool history = work != null && work.Current != revision?.Id;
            void Add(int type, string name, string version) =>
                references.Add(new Reference(type, name, version, work?.Name, history));
            Add(0, "Python", group.Python);
            Add(0, "PyTorch", group.Torch);
            Add(0, "ComfyUI", group.Core);
            foreach (var (name, version) in group.Packages.Concat(revision?.Packages ?? []))
            {
                Add(2, name, version);
                if (name is "sageattention" or "flash-attn" or "xformers") Add(0, name, version);
            }
            if (revision == null) return;
            foreach (var (name, pin) in revision.Sources.Where(p => p.Key != "ComfyUI"))
                Add(1, name, string.IsNullOrEmpty(pin.Label) ? "本地" : pin.Label);
        }
        foreach (var g in data.Groups) Collect(g, null, null);
        foreach (var work in data.Workspaces)
            foreach (var version in work.Versions)
                Collect(data.Groups.Single(g => g.Id == version.Group), work, version);
        for (int i = 0; i < rows.Length; ++i)
            rows[i] = references.Where(r => r.Type == i).GroupBy(r => (r.Name, r.Version))
                .Select(g => new Row(g.Key.Name, g.Key.Version,
                    string.Join("、", g.Where(r => !r.History && r.Workspace != null).Select(r => r.Workspace).Distinct()
                        .DefaultIfEmpty("当前未选用")), g.Count(r => r.History)))
                .OrderBy(r => r.Name).ThenBy(r => r.Version).ToArray();
        Render();
    }

    private void Changed(object sender, RoutedEventArgs e) => Render();
    private void Render()
    {
        if (Kind.SelectedIndex < 0 || Grid == null) return;
        var text = Filter.Text.Trim();
        var view = rows[Kind.SelectedIndex].Where(x =>
            $"{x.Name} {x.Version} {x.Using}".Contains(text, StringComparison.OrdinalIgnoreCase)).ToArray();
        Grid.ItemsSource = view;
        Summary.Text = view.Length == 0 ? "没有匹配的安装记录。可在「基础环境」创建工作区。" :
            $"共 {view.Length} 项。按安装记录统计，历史引用包括保留的旧版本。快照另行保留，当前未选用的文件也可能仍需保留。";
    }
}

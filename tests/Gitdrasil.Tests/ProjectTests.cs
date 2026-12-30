using Gitdrasil.Core;
using Xunit;

namespace Gitdrasil.Tests;

public sealed class ProjectTests : IDisposable
{
    private readonly Sandbox _s = new();
    public void Dispose() => _s.Dispose();

    [Fact]
    public void Scan_lists_each_repository_once_without_those_left_out()
    {
        var (a, b, c) = (_s.Clone("a", sub: "x"), _s.Clone("b", sub: "x"), _s.Clone("c", sub: "y"));
        var (x, y) = (Path.Combine(_s.Work, "x"), Path.Combine(_s.Work, "y"));
        var gone = Path.Combine(_s.Work, "gone");
        List<string> Repos(string[] folders, params string[] leftOut) => Project.Scan(folders, leftOut, 2).Repos;

        Assert.Equal([a, b, c], Repos([x, y]).Order());
        Assert.Equal([a, b], Repos([x, a, x + Path.DirectorySeparatorChar]).Order()); // overlapping folders
        Assert.Equal([a, c], Repos([x, y], b).Order());
        Assert.Equal([c], Repos([c])); // a repository itself
        var (repos, missing) = Project.Scan([gone, y], [], 2);
        Assert.Equal([c], repos);
        Assert.Equal([gone], missing);

        Assert.True(Project.IsIn(a, x) && Project.IsIn(x, x));
        Assert.False(Project.IsIn(x + "-other", x));
    }

    [Fact]
    public void Settings_keep_projects_and_old_settings_still_load()
    {
        var store = new SettingsStore(_s.SettingsFile);
        File.WriteAllText(_s.SettingsFile, """{ "Folder": "/old", "ScanDepth": 3 }""");
        var s = store.Load();
        Assert.Equal(("/old", 0, ""), (s.Folder, s.Projects.Count, s.Project));
        s.Projects.Add(new Project { Name = "Work", Folders = ["/a", "/b"], LeftOut = ["/a/x"] });
        s.Project = "Work";
        store.Save(s);
        s = store.Load();
        Assert.Equal(("Work", "Work"), (s.Project, s.Projects.Single().Name));
        Assert.Equal(["/a", "/b"], s.Projects[0].Folders);
        Assert.Equal(["/a/x"], s.Projects[0].LeftOut);
    }
}

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Gitdrasil.Core;

namespace Gitdrasil.App;

/// <summary>What the project dialog starts with: an existing project, or the beginnings of a new one.</summary>
/// <param name="CheckName">Says why a name cannot be used, or null.</param>
public sealed record ProjectQuestion(string Title, Project Project, bool CanDelete, int ScanDepth, Func<string, string?> CheckName);

/// <summary>The project as edited, or null to delete it.</summary>
public sealed record ProjectAnswer(Project? Project);

/// <summary>A project in the list of the preferences.</summary>
public sealed record ProjectItem(Project Project, bool IsOpen)
{
    public string Name => Project.Name;
    public string Detail => $"{Project.Folders.Count} folder{(Project.Folders.Count == 1 ? "" : "s")}" + (Project.CommitRule == "" ? "" : $" · messages start with {Project.CommitRule}");
}

/// <summary>What is open: a saved project, or just a folder, which works as a project that is not saved.</summary>
public partial class MainViewModel
{
    /// <summary>Set by the window: lets the user edit a project. Null when cancelled.</summary>
    public Func<ProjectQuestion, Task<ProjectAnswer?>> AskProject { get; set; } = _ => Task.FromResult<ProjectAnswer?>(null);
    /// <summary>Set by the window: lets the user choose folders (title, more than one allowed).</summary>
    public Func<string, bool, Task<IReadOnlyList<string>>> PickFolders { get; set; } = (_, _) => Task.FromResult<IReadOnlyList<string>>([]);

    /// <summary>The open project, or null when it is just a folder.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OpenName), nameof(OpenDetail), nameof(OpenTip), nameof(ProjectItems))]
    private Project? _project;

    public IEnumerable<Project> Projects => Settings.Projects.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<ProjectItem> ProjectItems => [.. Projects.Select(p => new ProjectItem(p, p == Project))];
    public bool HasProjects => Settings.Projects.Count > 0;

    private void ProjectsChanged()
    {
        OnPropertyChanged(nameof(ProjectItems));
        OnPropertyChanged(nameof(HasProjects));
    }

    /// <summary>The folders whose repositories are listed.</summary>
    public IReadOnlyList<string> OpenFolders => Project?.Folders ?? (Folder.Trim() == "" ? [] : [Folder.Trim()]);

    public static string FolderName(string folder) =>
        System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(folder)) is { Length: > 0 } n ? n : folder;

    public string OpenName => Project?.Name ?? (OpenFolders is [var f] ? FolderName(f) : "Open a folder or create a project");
    public string OpenDetail => Project is { Folders.Count: var n } ? $"{n} folder{(n == 1 ? "" : "s")}"
        : OpenFolders is [var f] ? $"not saved · {f}" : "";
    public string OpenTip => OpenFolders.Count == 0 ? "Choose what to list" : string.Join("\n", OpenFolders);

    partial void OnFolderChanged(string value)
    {
        OnPropertyChanged(nameof(OpenName));
        OnPropertyChanged(nameof(OpenDetail));
        OnPropertyChanged(nameof(OpenTip));
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    public Task OpenProjectAsync(Project p) => SwitchToAsync(p);

    /// <summary>Opens a folder without saving it as a project.</summary>
    public async Task OpenFolderAsync(string folder)
    {
        if (IsBusy) return;
        Folder = folder;
        await SwitchToAsync(null);
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task ChooseFolderAsync()
    {
        if (await PickFolders("Folder with your repositories, or one repository", false) is [var folder, ..]) await OpenFolderAsync(folder);
    }

    private async Task SwitchToAsync(Project? p)
    {
        if (IsBusy) return;
        if (p != Project)
        {
            Project = p;
            foreach (var r in _all) r.IsSelected = false; // a selection does not carry over to other repositories
            _anchor = null;
        }
        if (Settings.Project != (p?.Name ?? "")) { Settings.Project = p?.Name ?? ""; Save(); }
        await RefreshAsync();
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private Task NewProjectAsync() => EditAsync("New project", null, new Project());

    /// <summary>Turns the open folder into a project.</summary>
    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task SaveAsProjectAsync()
    {
        if (Project != null || OpenFolders is not [var folder]) return;
        await EditAsync("Save as project", null, new Project { Name = FolderName(folder), Folders = [folder] });
        if (Project == null) return;
        Folder = Settings.Folder = ""; // it lives on in the project
        Save();
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private Task EditProjectAsync() => Project is { } p ? EditAsync("Edit project", p, p) : Task.CompletedTask;

    /// <summary>Edits any project, without opening it.</summary>
    [RelayCommand(CanExecute = nameof(IsIdle))]
    private Task EditListedProjectAsync(Project p) => EditAsync("Edit project", p, p);

    private bool _editing; // the preferences and the main window can both ask

    private async Task EditAsync(string title, Project? existing, Project start)
    {
        if (_editing) return;
        _editing = true;
        try { await EditOneAsync(title, existing, start); } finally { _editing = false; }
    }

    private async Task EditOneAsync(string title, Project? existing, Project start)
    {
        var answer = await AskProject(new(title, start, existing != null, Settings.ScanDepth, name =>
            name == "" ? "Enter a name"
            : Settings.Projects.Any(p => p != existing && p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) ? $"There is already a project named {name}"
            : null));
        if (answer == null) return;
        while (IsBusy) await Task.Delay(50); // a refresh that began meanwhile
        if (existing != null) Settings.Projects.Remove(existing);
        if (answer.Project is { } edited) Settings.Projects.Add(edited);
        Save();
        ProjectsChanged();
        if (existing != null && existing != Project) return; // another one stays open
        await SwitchToAsync(answer.Project ?? Projects.FirstOrDefault());
    }

    /// <summary>Makes a repository part of the open project: its own folder is added when no other folder has it.</summary>
    private void AddToProject(Project p, string repo)
    {
        if (p.LeftOut.RemoveAll(l => Project.PathComparer.Equals(l, repo)) == 0) p.Folders.Add(repo);
        Save();
        ProjectsChanged();
        OnPropertyChanged(nameof(OpenDetail));
        OnPropertyChanged(nameof(OpenTip));
    }
}

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Gitdrasil.Core;

namespace Gitdrasil.App;

/// <summary>Edits a project: its name, its folders, and which of the repositories in them take part.</summary>
public sealed class ProjectDialog : Window
{
    private readonly ProjectQuestion _question;
    private readonly List<string> _folders = [];
    private readonly HashSet<string> _leftOut;
    private readonly Dictionary<string, (bool Exists, List<string> Repos)> _found = new(Project.PathComparer);
    private readonly TextBox _name = new() { Name = "ProjectNameBox", PlaceholderText = "Name of the project" };
    private readonly TextBox _rule = new() { Name = "CommitRuleBox", PlaceholderText = "None. For example: {branch}: .+" };
    private readonly TextBlock _ruleNote = Note("", "CommitRuleNote");
    private readonly StackPanel _list = new() { Name = "ProjectFolders" };
    private readonly TextBlock _error = new() { Name = "ProjectError", TextWrapping = TextWrapping.Wrap, [!TextBlock.ForegroundProperty] = new DynamicResourceExtension("Danger") };

    /// <param name="pickFolders">Lets the user choose folders, with this dialog as the owner.</param>
    /// <param name="confirm">Asks before deleting (title, text, button).</param>
    public ProjectDialog(ProjectQuestion question, Func<Window, Task<IReadOnlyList<string>>> pickFolders, Func<Window, string, string, string, Task<bool>> confirm)
    {
        _question = question;
        _name.Text = question.Project.Name;
        _rule.Text = question.Project.CommitRule;
        _leftOut = new(question.Project.LeftOut, Project.PathComparer);
        Title = "Gitdrasil";
        (Width, CanResize, SizeToContent) = (560, false, SizeToContent.Height);
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var add = new Button { Name = "AddFolderButton", Content = "Add folder…" };
        var delete = new Button { Name = "DeleteProjectButton", Content = "Delete project", IsVisible = question.CanDelete };
        var save = new Button { Name = "SaveProjectButton", Content = "Save", IsDefault = true, Classes = { "accent" } };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { cancel, save } };
        DockPanel.SetDock(buttons, Dock.Right);
        delete.HorizontalAlignment = HorizontalAlignment.Left;
        Content = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 6,
            Children =
            {
                new TextBlock { Text = question.Title, FontSize = 16, FontWeight = FontWeight.SemiBold },
                new TextBlock { Text = "Name", Margin = new Thickness(0, 6, 0, 0) }, _name,
                new TextBlock { Text = "Folders and repositories", Margin = new Thickness(0, 6, 0, 0) },
                new Border
                {
                    BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 6),
                    [!Border.BorderBrushProperty] = new DynamicResourceExtension("Line"), [!Border.BackgroundProperty] = new DynamicResourceExtension("Card"),
                    Child = new ScrollViewer { MaxHeight = 320, MinHeight = 60, Content = _list },
                },
                Note("Untick a repository to leave it out. Repositories added to these folders later are included by themselves."),
                add,
                new TextBlock { Text = "Commit messages start with", Margin = new Thickness(0, 6, 0, 0) }, _rule, _ruleNote, _error,
                new DockPanel { Margin = new Thickness(0, 6, 0, 0), Children = { buttons, delete } },
            },
        };

        Opened += async (_, _) => { _name.Focus(); await AddAsync(question.Project.Folders); };
        add.Click += async (_, _) => await AddAsync(await pickFolders(this));
        _name.TextChanged += (_, _) => _error.Text = "";
        _rule.TextChanged += (_, _) => { _error.Text = ""; ShowRule(); };
        ShowRule();
        cancel.Click += (_, _) => Close(null);
        save.Click += (_, _) =>
        {
            var name = (_name.Text ?? "").Trim();
            _error.Text = question.CheckName(name) ?? (_folders.Count == 0 ? "Add a folder" : Rule.Problem());
            if (!string.IsNullOrEmpty(_error.Text)) return;
            Close(new ProjectAnswer(new Project
            {
                Name = name, Folders = [.. _folders], CommitRule = Rule.Pattern,
                // Also those not found now, e.g. on a drive that is not connected, but not those of removed folders.
                LeftOut = [.. _leftOut.Where(l => _folders.Any(f => Project.IsIn(l, f))).Order(Project.PathComparer)],
            }));
        };
        delete.Click += async (_, _) =>
        {
            if (await confirm(this, $"Delete project {question.Project.Name}?",
                    "Only the project is deleted from Gitdrasil. Its folders and repositories stay as they are.", "Delete")) Close(new ProjectAnswer(null));
        };
    }

    private CommitRule Rule => new(string.IsNullOrWhiteSpace(_rule.Text) ? "" : _rule.Text);

    private void ShowRule()
    {
        const string example = "feature/ABC-12";
        _ruleNote.Text = Rule is { Pattern: "" }
            ? "A regular expression. {branch} is the branch name without its prefix. You are asked before a commit that does not follow it."
            : Rule.Problem() ?? $"On {example}, messages start with: {Rule.Describe(example)}";
    }

    private static TextBlock Note(string text, string? name = null) => new() { Name = name, Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap, [!TextBlock.ForegroundProperty] = new DynamicResourceExtension("Muted") };

    private async Task AddAsync(IEnumerable<string> folders)
    {
        var added = folders.Select(Project.Normalize).Where(f => !_folders.Contains(f, Project.PathComparer)).Distinct(Project.PathComparer).ToList();
        if (added.Count == 0) return;
        _folders.AddRange(added);
        _error.Text = "";
        Fill();
        foreach (var f in added)
        {
            _found[f] = await Task.Run(() => (Directory.Exists(f), Directory.Exists(f) ? RepoScanner.Scan(f, _question.ScanDepth) : []));
            Fill();
        }
    }

    private void Fill()
    {
        _list.Children.Clear();
        if (_folders.Count == 0) _list.Children.Add(Note("No folders yet. Add one with your repositories, or a single repository."));
        var seen = new HashSet<string>(Project.PathComparer); // a repository in two of the folders is listed once
        foreach (var folder in _folders)
        {
            var remove = new Button { Content = "✕", Classes = { "flat" }, Tag = folder, Padding = new Thickness(6, 2) };
            ToolTip.SetTip(remove, "Remove this folder from the project");
            Avalonia.Automation.AutomationProperties.SetName(remove, $"Remove {folder}");
            remove.Click += (_, _) => { _folders.Remove(folder); Fill(); };
            DockPanel.SetDock(remove, Dock.Right);
            _list.Children.Add(new DockPanel
            {
                Children = { remove, new TextBlock { Text = folder, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.PrefixCharacterEllipsis } },
            });
            if (!_found.TryGetValue(folder, out var found)) { _list.Children.Add(Indented(Note("Looking for repositories…"))); continue; }
            var repos = found.Repos.Where(seen.Add).OrderBy(r => r, StringComparer.OrdinalIgnoreCase).ToList();
            if (repos.Count == 0)
                _list.Children.Add(Indented(Note(!found.Exists ? "This folder is not there now" : found.Repos.Count > 0 ? "Its repositories are listed above" : "No repositories found")));
            else if (repos is [var only] && Project.PathComparer.Equals(only, folder) && !_leftOut.Contains(only))
                _list.Children.Add(Indented(Note("This folder is a repository")));
            else
                foreach (var repo in repos)
                {
                    var path = System.IO.Path.GetRelativePath(folder, repo);
                    var box = new CheckBox
                    {
                        Content = new TextBlock { Text = path == "." ? MainViewModel.FolderName(folder) + " (this folder)" : path },
                        IsChecked = !_leftOut.Contains(repo), Tag = repo, MinHeight = 28,
                    };
                    box.IsCheckedChanged += (_, _) => { if (box.IsChecked == true) _leftOut.Remove(repo); else _leftOut.Add(repo); };
                    _list.Children.Add(Indented(box));
                }
        }

        static Control Indented(Control c) { c.Margin = new Thickness(14, 0, 0, 4); return c; }
    }
}

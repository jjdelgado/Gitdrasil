using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Gitdrasil.Core;

namespace Gitdrasil.App;

/// <summary>An entry of the history's scope list.</summary>
public sealed record ScopeOption(HistoryScope Scope, string Label)
{
    public override string ToString() => Label;
}

/// <summary>A commit in the history timeline. Opening it shows its message, branches and files.</summary>
public partial class CommitViewModel(WorkingTreeViewModel owner, Commit commit) : ObservableObject
{
    public WorkingTreeViewModel Owner { get; } = owner;
    public Commit Commit { get; } = commit;

    public string Subject => Commit.Subject;
    public string Age => Ages(Commit.When, DateTimeOffset.Now);
    public string Info => $"{Commit.ShortHash} · {Commit.Author} · {Commit.When.LocalDateTime:yyyy-MM-dd HH:mm}";
    public string Tip => $"{Commit.Subject}\n{Info}\nClick to open";
    public string TagsText => string.Join("  ", Commit.Tags);
    public bool HasTags => Commit.Tags.Count > 0;

    /// <summary>With all branches: the branch it is on, outlined on the branch's latest commit.</summary>
    public bool HasLabel => Owner.ShowsAllBranches && Commit.Branch != "";
    public string Label => Commit.Branch;
    public bool IsTip => Commit.IsTip;
    [ObservableProperty] private IBrush _labelFill = Brushes.Transparent;
    [ObservableProperty] private IBrush _labelText = Brushes.Gray;

    [ObservableProperty] private bool _isExpanded;
    /// <summary>The whole commit's changes are in the diff pane.</summary>
    [ObservableProperty] private bool _isChosen;
    [ObservableProperty] private string _body = "";
    [ObservableProperty] private string _branchesText = "";
    [ObservableProperty] private IReadOnlyList<CommitFileViewModel> _files = [];

    public void Paint(string? main, bool dark)
    {
        // The main branch is grey; any other gets a hue from its name, the same for its copy on a remote.
        var name = Commit.Branch;
        var isMain = main != null && (name == main || name.EndsWith("/" + main) || main.EndsWith("/" + name));
        var local = name.IndexOf('/') is var i and > 0 && name[..i] is "origin" or "upstream" ? name[(i + 1)..] : name;
        var hue = isMain ? 220 : BranchPalette.Hues[(int)((uint)Stable(local) % BranchPalette.Hues.Length)];
        LabelFill = Brush(hue, isMain ? .10 : dark ? .50 : .75, dark ? .25 : isMain ? .92 : .87);
        LabelText = Brush(hue, isMain ? .10 : dark ? .85 : .80, isMain ? dark ? .78 : .30 : dark ? .85 : .20);
    }

    private static SolidColorBrush Brush(double h, double s, double l) => new(new HslColor(1, h, s, l).ToRgb());

    /// <summary>string.GetHashCode changes from run to run; colours should not.</summary>
    private static int Stable(string s)
    {
        var h = 17;
        foreach (var c in s) h = unchecked(h * 31 + c);
        return h;
    }

    public static string Ages(DateTimeOffset when, DateTimeOffset now)
    {
        var d = now - when;
        return d.TotalMinutes < 1 ? "now"
            : d.TotalHours < 1 ? $"{(int)d.TotalMinutes}m"
            : d.TotalDays < 1 ? $"{(int)d.TotalHours}h"
            : d.TotalDays < 30 ? $"{(int)d.TotalDays}d"
            : when.LocalDateTime.Year == now.LocalDateTime.Year ? when.LocalDateTime.ToString("d MMM")
            : when.LocalDateTime.ToString("MMM yyyy");
    }
}

public partial class CommitFileViewModel(CommitViewModel commit, CommitFile file) : ObservableObject
{
    public CommitViewModel Commit { get; } = commit;
    public CommitFile File { get; } = file;
    public string Letter => File.Kind.ToString();
    public string Name => System.IO.Path.GetFileName(File.Path);
    public string Folder => System.IO.Path.GetDirectoryName(File.Path)?.Replace('\\', '/') ?? "";
    public string Tip => File.OldPath is { } old ? $"{old}\n→ {File.Path}" : File.Path;
    [ObservableProperty] private bool _isChosen;
}

/// <summary>The History tab: the commits of a branch, the main branch, or all branches, with their changes in the diff pane.</summary>
public partial class WorkingTreeViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowChanges), nameof(DiffRows), nameof(IsConflictShown), nameof(CanMergeShown))]
    private bool _showHistory;

    public bool ShowChanges => !ShowHistory;
    /// <summary>The commit box is hidden on History, so the timeline and the diff take its rows too.</summary>
    public int DiffRows => ShowHistory ? 2 : 1;
    [ObservableProperty] private string _changesTabTitle = "Changes";

    [ObservableProperty] private IReadOnlyList<ScopeOption> _scopes = [];
    [ObservableProperty] private ScopeOption? _scope;
    [ObservableProperty] private IReadOnlyList<CommitViewModel> _commits = [];
    [ObservableProperty] private string _historyNote = "";

    public bool ShowsAllBranches => Scope?.Scope == HistoryScope.AllBranches;

    private string? _historyKey; // what of the history the diff pane shows: "commit:<hash>" or "file:<hash>:<path>"
    private string? _mainName;
    private bool _settingScopes;
    private int _historyVersion;

    [RelayCommand] private void ShowChangesTab() => ShowHistory = false;
    [RelayCommand] private void ShowHistoryTab() => ShowHistory = true;

    partial void OnShowHistoryChanged(bool value)
    {
        if (value)
        {
            _ = LoadHistoryAsync();
            if (_historyKey != null && Find(_historyKey) is { } shown) _ = ReshowAsync(shown);
            else if (_shownKey == null) (Diff, DiffTitle) = ([], "");
        }
        else if (_shownKey == null) _ = LoadDiffAsync(); // the chosen file's diff, or nothing
    }

    partial void OnScopeChanged(ScopeOption? value)
    {
        OnPropertyChanged(nameof(ShowsAllBranches));
        if (!_settingScopes && value != null) _ = LoadHistoryAsync();
    }

    /// <summary>Reads the history again, keeping the scope, the open commits and what the diff pane shows.</summary>
    public async Task LoadHistoryAsync()
    {
        var version = ++_historyVersion;
        var names = Row.Main.Settings.MainNames();
        string? main;
        try { main = await _tree.GetMainBranchNameAsync(names); }
        catch (InvalidOperationException e) { HistoryNote = e.Message; return; }
        if (version != _historyVersion) return;
        _mainName = main;

        var here = Row.IsDetached || Row.BranchName == "" ? "This commit (no branch)" : $"This branch · {Row.BranchName}";
        List<ScopeOption> scopes = [new(HistoryScope.CurrentBranch, here)];
        if (main != null && main != Row.BranchName) scopes.Add(new(HistoryScope.MainBranch, main));
        scopes.Add(new(HistoryScope.AllBranches, "All branches"));
        var wanted = Scope?.Scope ?? HistoryScope.CurrentBranch;
        _settingScopes = true;
        Scopes = scopes;
        Scope = scopes.FirstOrDefault(s => s.Scope == wanted) ?? scopes[0];
        _settingScopes = false;

        List<Commit> commits;
        try { commits = await _tree.GetHistoryAsync(Scope.Scope, names); }
        catch (InvalidOperationException e) { HistoryNote = e.Message; Commits = []; return; }
        if (version != _historyVersion) return; // the scope changed meanwhile

        var open = Commits.Where(c => c.IsExpanded).Select(c => c.Commit.Hash).ToHashSet();
        var dark = Row.Main.IsDark();
        Commits = [.. commits.Select(c => new CommitViewModel(this, c))];
        foreach (var c in Commits) c.Paint(main, dark);
        HistoryNote = commits.Count == 0 ? "No commits yet"
            : commits.Count >= WorkingTree.HistoryLimit ? $"The latest {WorkingTree.HistoryLimit} commits" : "";
        foreach (var c in Commits.Where(c => open.Contains(c.Commit.Hash))) await OpenAsync(c);
        if (_historyKey != null)
        {
            if (Find(_historyKey) is { } shown) Mark(shown);
            else { _historyKey = null; if (ShowHistory && _shownKey == null) (Diff, DiffTitle) = ([], ""); }
        }
    }

    /// <summary>The branch colours follow the theme.</summary>
    public void RepaintHistory(bool dark)
    {
        foreach (var c in Commits) c.Paint(_mainName, dark);
    }

    /// <summary>Click on a commit: opens it and shows all its changes, or closes it again.</summary>
    public async Task ToggleCommitAsync(CommitViewModel c)
    {
        if (c.IsExpanded)
        {
            c.IsExpanded = false;
            return;
        }
        await OpenAsync(c);
        await ShowCommitAsync(c);
    }

    private async Task OpenAsync(CommitViewModel c)
    {
        c.IsExpanded = true;
        if (c.Files.Count > 0 || c.Body != "") return;
        try
        {
            var d = await _tree.GetCommitAsync(c.Commit.Hash);
            c.Body = d.Body.Contains('\n') ? d.Body[(d.Body.IndexOf('\n') + 1)..].Trim() : ""; // the subject is shown already
            c.BranchesText = d.Branches.Count == 0 ? "On no branch" : (d.Branches.Count == 1 ? "Branch: " : "Branches: ") + string.Join(", ", d.Branches);
            c.Files = [.. d.Files.Select(f => new CommitFileViewModel(c, f))];
        }
        catch (InvalidOperationException e) { c.Body = e.Message; }
    }

    public Task ShowCommitAsync(CommitViewModel c) =>
        ShowHistoryDiffAsync("commit:" + c.Commit.Hash, $"Commit {c.Commit.ShortHash} · {c.Subject}", () => _tree.GetCommitDiffAsync(c.Commit.Hash));

    public Task ShowCommitFileAsync(CommitFileViewModel f) =>
        ShowHistoryDiffAsync($"file:{f.Commit.Commit.Hash}:{f.File.Path}", $"Commit {f.Commit.Commit.ShortHash} · {f.File.Path}",
            () => _tree.GetCommitDiffAsync(f.Commit.Commit.Hash, f.File));

    private Task ReshowAsync(ObservableObject shown) => shown switch
    {
        CommitFileViewModel f => ShowCommitFileAsync(f),
        CommitViewModel c => ShowCommitAsync(c),
        _ => Task.CompletedTask,
    };

    private async Task ShowHistoryDiffAsync(string key, string title, Func<Task<List<DiffLine>>> load)
    {
        if (_shownKey != null) HideRef(); // a commit takes the diff pane back from a stash or tag
        _historyKey = key;
        if (Find(key) is { } item) Mark(item);
        var version = ++_diffVersion;
        List<DiffLine> lines;
        try { lines = await load(); }
        catch (Exception e) when (e is IOException or InvalidOperationException) { lines = [new(DiffKind.Note, e.Message)]; }
        if (version != _diffVersion) return;
        DiffTitle = title;
        ShowLines(lines.Select(l => new DiffRowViewModel(l)));
    }

    private ObservableObject? Find(string key)
    {
        foreach (var c in Commits)
        {
            if (key == "commit:" + c.Commit.Hash) return c;
            if (key.StartsWith($"file:{c.Commit.Hash}:") && c.Files.FirstOrDefault(f => key == $"file:{c.Commit.Hash}:{f.File.Path}") is { } f) return f;
        }
        return null;
    }

    /// <summary>Highlights the one commit or file whose changes are shown.</summary>
    private void Mark(ObservableObject? item)
    {
        foreach (var c in Commits)
        {
            c.IsChosen = c == item;
            foreach (var f in c.Files) f.IsChosen = f == item;
        }
    }

    /// <summary>A stash, a tag or a file took the diff pane.</summary>
    private void ForgetHistoryDiff()
    {
        _historyKey = null;
        Mark(null);
    }
}

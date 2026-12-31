using System.Collections.ObjectModel;
using Avalonia.Controls.Selection;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Gitdrasil.Core;

namespace Gitdrasil.App;

/// <param name="File">The changed file this is the diff of; null in the history and for stashes and tags.</param>
public sealed record DiffRowViewModel(DiffLine Line, FileChangeViewModel? File = null)
{
    public bool CanStageChunk => Line.Chunk != null && File is { InStaged: false };
    public bool CanUnstageChunk => Line.Chunk != null && File is { InStaged: true };

    public string Text => Line.Text.Replace("\t", "    ");
    public string Old => Line.Old?.ToString() ?? "";
    public string New => Line.New?.ToString() ?? "";
    public bool IsAdded => Line.Kind == DiffKind.Added;
    public bool IsRemoved => Line.Kind == DiffKind.Removed;
    public bool IsHunk => Line.Kind is DiffKind.Hunk or DiffKind.Header;
    public bool IsNote => Line.Kind == DiffKind.Note;
    /// <summary>A line of the file, rather than a chunk header or a remark.</summary>
    public bool IsCode => Line.Kind is DiffKind.Context or DiffKind.Added or DiffKind.Removed;
}

public partial class FileChangeViewModel(WorkingTreeViewModel owner, FileChange change, bool inStaged) : ObservableObject
{
    public WorkingTreeViewModel Owner { get; } = owner;
    public bool InStaged { get; } = inStaged;
    public bool InUnstaged => !InStaged;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Name), nameof(Folder), nameof(Letter), nameof(Tip), nameof(IsUntracked),
        nameof(IsTracked), nameof(CanStopTracking), nameof(CanStage), nameof(IsConflict), nameof(CanMerge))]
    private FileChange _change = change;

    public bool IsSelected => (InStaged ? Owner.StagedSelection : Owner.UnstagedSelection).SelectedItems.Contains(this);

    public string Name => System.IO.Path.GetFileName(Change.Path.TrimEnd('/'));
    public string Folder => System.IO.Path.GetDirectoryName(Change.Path.TrimEnd('/'))?.Replace('\\', '/') ?? "";
    public string Letter => Change.Describe(InStaged).Letter;
    public string Tip => $"{Change.Path}\n{Change.Describe(InStaged).Text}";
    public bool IsUntracked => Change.Kind == ChangeKind.Untracked;
    public bool IsTracked => !IsUntracked;
    public bool IsConflict => Change.Kind == ChangeKind.Conflict;
    public bool CanMerge => Change.HasBothSides;
    public bool CanStage => InUnstaged && IsTracked && !IsConflict;
    /// <summary>Only for files in the last commit; a new file is simply unstaged.</summary>
    public bool CanStopTracking => IsTracked && Change.X != 'A' && Change.Kind != ChangeKind.Conflict;
}

/// <summary>The changes of one repository: two file lists, the diff of the chosen file, and the commit box.</summary>
public partial class WorkingTreeViewModel : ObservableObject
{
    private readonly WorkingTree _tree;
    private int _diffVersion;
    private readonly SemaphoreSlim _loadGate = new(1, 1);

    public WorkingTreeViewModel(RepoViewModel row)
    {
        Row = row;
        _tree = new WorkingTree(row.Path, row.Main.Git);
        // The lists' selections live here rather than on their rows, which the lists reuse for other files.
        StagedSelection = new() { SingleSelect = false, Source = Staged };
        UnstagedSelection = new() { SingleSelect = false, Source = Unstaged };
        StagedSelection.SelectionChanged += (_, e) => OnSelectionChanged(StagedSelection, UnstagedSelection, e.SelectedItems);
        UnstagedSelection.SelectionChanged += (_, e) => OnSelectionChanged(UnstagedSelection, StagedSelection, e.SelectedItems);
    }

    public SelectionModel<FileChangeViewModel> StagedSelection { get; }
    public SelectionModel<FileChangeViewModel> UnstagedSelection { get; }

    public RepoViewModel Row { get; }
    public ObservableCollection<FileChangeViewModel> Staged { get; } = [];
    public ObservableCollection<FileChangeViewModel> Unstaged { get; } = [];

    [ObservableProperty] private string _stagedTitle = "Staged";
    [ObservableProperty] private string _unstagedTitle = "Changes";
    [ObservableProperty] private string _error = "";
    [ObservableProperty] private string _pushLabel = "Push";
    [ObservableProperty] private IReadOnlyList<DiffRowViewModel> _diff = [];
    [ObservableProperty] private string _diffTitle = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConflictShown), nameof(CanMergeShown))]
    private FileChangeViewModel? _focused;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CommitCommand), nameof(CommitAndPushCommand))]
    private string _message = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CommitCommand), nameof(CommitAndPushCommand), nameof(PushCommand),
        nameof(FinishMergeCommand), nameof(AbortMergeCommand))]
    private bool _isWorking;

    /// <summary>The commit box replaces the last commit instead of adding one.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CommitCommand), nameof(CommitAndPushCommand))]
    [NotifyPropertyChangedFor(nameof(CommitLabel), nameof(CommitTip))]
    private bool _amend;

    /// <summary>Shown while amending a commit a remote already has.</summary>
    [ObservableProperty] private string _amendWarning = "";

    private LastCommit? _last;

    public string CommitLabel => Amend ? "Amend" : "Commit";
    public string CommitTip => ConflictCount > 0 ? "Resolve the conflicts first" : Amend ? "Replace the last commit with this message and the staged files" : "Commit the staged files";

    partial void OnAmendChanged(bool value)
    {
        RuleChanged();
        _ = AmendChangedAsync(value);
    }

    private static string Names(IReadOnlyList<string> branches) =>
        branches.Count <= 2 ? string.Join(" and ", branches) : $"{branches[0]}, {branches[1]} and {branches.Count - 2} more";

    private async Task AmendChangedAsync(bool on)
    {
        if (!on)
        {
            if (_last != null && Message == _last.Message) Message = ""; // only the text it filled in
            _last = null;
            AmendWarning = "";
            return;
        }
        var last = await _tree.GetLastCommitAsync();
        if (!Amend) return; // switched off meanwhile
        if (last == null) { Error = "There is no commit to amend yet"; Amend = false; return; }
        _last = last;
        if (Message.Trim() == "") Message = last.Message;
        AmendWarning = last.IsPushed
            ? $"Already pushed to {Names(last.PushedTo)}. Amending replaces it here only, and pushing it again would need a force push."
            : "";
        CommitCommand.NotifyCanExecuteChanged();
        CommitAndPushCommand.NotifyCanExecuteChanged();
    }

    public bool HasStaged => Staged.Count > 0;
    public bool HasUnstaged => Unstaged.Count > 0;

    public async Task LoadAsync()
    {
        // One at a time, so the lists always end up showing the latest status, whatever order git answers in.
        await _loadGate.WaitAsync();
        try
        {
            var pending = _tree.GetPendingAsync();
            var (files, error) = await _tree.GetChangesAsync();
            if (files == null) { Error = error; return; }
            Update(Staged, [.. files.Where(f => f.IsStaged)], true);
            Update(Unstaged, [.. files.Where(f => f.IsUnstaged)], false);
            ShowPending(await pending);
        }
        finally { _loadGate.Release(); }
        StagedTitle = $"Staged ({Staged.Count})";
        UnstagedTitle = $"Changes ({Unstaged.Count})";
        ChangesTabTitle = $"Changes ({Staged.Count + Unstaged.Count})";
        OnPropertyChanged(nameof(HasStaged));
        OnPropertyChanged(nameof(HasUnstaged));
        PushLabel = Row.Ahead > 0 ? $"Push ↑{Row.Ahead}" : "Push";
        CommitCommand.NotifyCanExecuteChanged();
        CommitAndPushCommand.NotifyCanExecuteChanged();
        if (Focused != null && !Staged.Contains(Focused) && !Unstaged.Contains(Focused)) Focused = null;
        else await LoadDiffAsync();
        await LoadRefsAsync();
        if (ShowHistory) await LoadHistoryAsync(); // a commit, pull or checkout changes it too
    }

    /// <summary>Updates the list in place, so the selection survives a reload.</summary>
    private void Update(ObservableCollection<FileChangeViewModel> list, List<FileChange> files, bool staged)
    {
        var paths = files.Select(f => f.Path).ToHashSet();
        for (var i = list.Count - 1; i >= 0; i--)
            if (!paths.Contains(list[i].Change.Path)) list.RemoveAt(i);
        for (var i = 0; i < files.Count; i++)
        {
            var at = list.Select((v, j) => (v, j)).FirstOrDefault(x => x.v.Change.Path == files[i].Path);
            if (at.v == null) list.Insert(i, new FileChangeViewModel(this, files[i], staged));
            else
            {
                at.v.Change = files[i];
                if (at.j != i) list.Move(at.j, i);
            }
        }
    }

    private void OnSelectionChanged(SelectionModel<FileChangeViewModel> list, SelectionModel<FileChangeViewModel> other,
        IReadOnlyList<FileChangeViewModel?> added)
    {
        if (added.LastOrDefault(f => f != null) is { } chosen)
        {
            other.Clear(); // one list at a time, so an action never mixes staged and unstaged files
            Focused = chosen;
        }
        else if (Focused != null && !list.SelectedItems.Contains(Focused) && !other.SelectedItems.Contains(Focused))
            Focused = list.SelectedItems.LastOrDefault();
    }

    /// <summary>Selects just this file, which shows its diff.</summary>
    public void Select(FileChangeViewModel file)
    {
        var (list, items) = file.InStaged ? (StagedSelection, Staged) : (UnstagedSelection, Unstaged);
        if (items.IndexOf(file) is var i and >= 0) { list.Clear(); list.Select(i); }
    }

    partial void OnFocusedChanged(FileChangeViewModel? value)
    {
        if (value != null && _shownKey != null) HideRef(); // a file takes the diff pane back from a stash or tag
        _ = LoadDiffAsync();
    }

    private async Task LoadDiffAsync()
    {
        if (ShowHistory) return; // the diff pane belongs to the history until the Changes tab is back
        var version = ++_diffVersion;
        var f = Focused;
        if (f == null) { if (_shownKey == null) (Diff, DiffTitle) = ([], ""); return; }
        List<DiffLine> lines;
        try { lines = await _tree.GetDiffAsync(f.Change, f.InStaged); }
        catch (Exception e) when (e is IOException or InvalidOperationException) { lines = [new(DiffKind.Note, e.Message)]; }
        if (version != _diffVersion) return; // another file was chosen meanwhile
        DiffTitle = (f.InStaged ? "Staged · " : f.IsConflict ? "Conflict · " : "Not staged · ") + f.Change.Path;
        ShowLines(lines.Select(l => new DiffRowViewModel(l, f)));
    }

    /// <summary>The selected files of that list when the clicked file is one of them, otherwise just the clicked file.</summary>
    private static List<FileChangeViewModel> Targets(FileChangeViewModel file) =>
        file.IsSelected ? [.. (file.InStaged ? file.Owner.StagedSelection : file.Owner.UnstagedSelection).SelectedItems.OfType<FileChangeViewModel>()] : [file];

    private static List<FileChange> Changes(IEnumerable<FileChangeViewModel> files) => [.. files.Select(f => f.Change)];

    [RelayCommand] private Task StageAsync(FileChangeViewModel f) => StageFilesAsync(Changes(Targets(f).Where(t => t.InUnstaged)));
    [RelayCommand] private Task UnstageAsync(FileChangeViewModel f) => DoAsync(() => _tree.UnstageAsync(Changes(Targets(f).Where(t => t.InStaged))));
    [RelayCommand] private Task StageAllAsync() => StageFilesAsync(Changes(Unstaged));
    [RelayCommand] private Task UnstageAllAsync() => DoAsync(() => _tree.UnstageAsync(Changes(Staged)));

    /// <summary>An unchanged diff stays as it is, so a refresh does not lose the selected lines or the scroll position.</summary>
    private void ShowLines(IEnumerable<DiffRowViewModel> rows)
    {
        List<DiffRowViewModel> list = [.. rows];
        if (!list.SequenceEqual(Diff)) Diff = list;
    }

    /// <summary>Copies lines of the diff as they are in the file: no markers, line numbers or chunk headers.</summary>
    public async Task CopyLinesAsync(IEnumerable<DiffRowViewModel> rows)
    {
        var code = rows.Where(r => r.IsCode).Select(r => r.Line.Text).ToList();
        if (code.Count == 0) return;
        await Row.Main.CopyText(string.Join(Environment.NewLine, code));
        Row.Main.StatusText = $"Copied {Lines(code.Count)}";
    }

    [RelayCommand] private Task StageChunkAsync(DiffRowViewModel d) => ChunkAsync(d, _tree.StageChunkAsync);
    [RelayCommand] private Task UnstageChunkAsync(DiffRowViewModel d) => ChunkAsync(d, _tree.UnstageChunkAsync);

    [RelayCommand]
    private async Task RevertChunkAsync(DiffRowViewModel d)
    {
        if (d is not { File: { } f, Line.Chunk: { } c }) return;
        var (added, removed) = (c.Body.Split('\n').Count(l => l.StartsWith('+')), c.Body.Split('\n').Count(l => l.StartsWith('-')));
        if (!await Row.Main.Confirm($"Revert this chunk of {f.Name}?",
                $"In the file on disk, its {Lines(added)} added are removed and its {Lines(removed)} removed come back. This cannot be undone.", "Revert")) return;
        await ChunkAsync(d, _tree.RevertChunkAsync);
    }

    private static string Lines(int n) => n == 1 ? "1 line" : $"{n} lines";

    private Task ChunkAsync(DiffRowViewModel d, Func<FileChange, DiffChunk, Task<OpResult>> op) =>
        d is { File: { } f, Line.Chunk: { } c } ? DoAsync(() => op(f.Change, c)) : Task.CompletedTask;

    /// <summary>Double-click moves the file to the other list.</summary>
    public async Task ToggleAsync(FileChangeViewModel f)
    {
        var (path, toStaged) = (f.Change.Path, !f.InStaged);
        await (f.InStaged ? UnstageAsync(f) : StageAsync(f));
        // The selection, and so the diff, follows the file to the other list.
        if ((toStaged ? Staged : Unstaged).FirstOrDefault(x => x.Change.Path == path) is { } moved) Select(moved);
    }

    [RelayCommand]
    private async Task DiscardAsync(FileChangeViewModel f)
    {
        var files = Targets(f);
        var what = Describe(files);
        var text = f.InStaged
            ? "Staged and unstaged changes go back to the last commit. A new file is deleted. This cannot be undone."
            : files.Any(x => x.IsUntracked) ? "Changes that are not staged are lost, and new files are deleted. This cannot be undone."
            : "Changes that are not staged are lost. Staged changes stay. This cannot be undone.";
        if (!await Row.Main.Confirm($"Discard changes to {what}?", text, "Discard")) return;
        await DoAsync(() => _tree.DiscardAsync(Changes(files), f.InStaged));
    }

    [RelayCommand]
    private async Task DeleteAsync(FileChangeViewModel f)
    {
        var files = Targets(f);
        if (!await Row.Main.Confirm($"Delete {Describe(files)}?",
                "The file is deleted from disk, and for a tracked file the deletion is staged, ready to commit.", "Delete")) return;
        await DoAsync(() => _tree.DeleteAsync(Changes(files)));
    }

    [RelayCommand] private Task StopTrackingAsync(FileChangeViewModel f) => DoAsync(() => _tree.StopTrackingAsync(Changes(Targets(f).Where(t => t.CanStopTracking))));
    [RelayCommand] private Task IgnoreAsync(FileChangeViewModel f) => DoAsync(() => _tree.IgnoreAsync(Changes(Targets(f).Where(t => t.IsUntracked))));

    [RelayCommand] private void OpenInEditor(FileChangeViewModel f) => Error = Row.Main.EditFile(FullPath(f)) ?? "";
    [RelayCommand] private void Reveal(FileChangeViewModel f) => Error = Row.Main.RevealFile(FullPath(f)) ?? "";
    [RelayCommand] private Task CopyPathAsync(FileChangeViewModel f) => Row.Main.CopyText(FullPath(f));

    private string FullPath(FileChangeViewModel f) => System.IO.Path.GetFullPath(System.IO.Path.Combine(Row.Path, f.Change.Path));

    private static string Describe(List<FileChangeViewModel> files) => files.Count == 1 ? files[0].Name : $"{files.Count} files";

    /// <summary>
    /// A commit needs staged files; amending can change only the message, and a merge may end up with nothing staged
    /// when every conflict was resolved with our own version.
    /// </summary>
    private bool CanCommit => !IsWorking && ConflictCount == 0 && Message.Trim() != "" && (Amend ? _last != null : Staged.Count > 0 || IsMerging);

    /// <summary>A pushed commit that was amended needs a force push, which Gitdrasil does not do.</summary>
    private bool CanCommitAndPush => CanCommit && !(Amend && _last?.IsPushed == true);

    [RelayCommand(CanExecute = nameof(CanCommit))]
    private Task CommitAsync() => CommitThenAsync(push: false);

    [RelayCommand(CanExecute = nameof(CanCommitAndPush))]
    private Task CommitAndPushAsync() => CommitThenAsync(push: true);

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private Task PushAsync() => RunOnRowAsync(() => _tree.PushAsync());

    private bool IsIdle => !IsWorking;

    private async Task CommitThenAsync(bool push)
    {
        var message = Message;
        var amend = Amend;
        if (!await CheckRuleAsync()) return;
        if (amend && _last is { IsPushed: true } && !await Row.Main.Confirm("Amend a pushed commit?",
                $"{Names(_last.PushedTo)} already has the last commit. Amending replaces it here only: the remote keeps "
                + "the old one, and pushing the new one would need a force push.", "Amend")) return;
        var committed = false;
        await RunOnRowAsync(async () =>
        {
            var c = await _tree.CommitAsync(message, amend);
            committed = c.Outcome == Outcome.Success;
            if (!committed || !push) return c;
            var p = await _tree.PushAsync();
            return p.Outcome == Outcome.Success ? OpResult.Ok($"{c.Message}. {p.Message}")
                : p with { Message = $"{c.Message}, but the push did not work:\n{p.Message}" };
        });
        if (committed) { Message = ""; Amend = false; }
    }

    /// <summary>Commit and push show their result on the repository's row, like the bulk operations.</summary>
    private async Task RunOnRowAsync(Func<Task<OpResult>> op)
    {
        if (IsWorking || Row.Main.IsBusy || Row.IsBusy) return;
        IsWorking = true;
        Error = "";
        try { await Row.Main.RunOnRowAsync(Row, op); }
        finally { IsWorking = false; }
        if (Row.IsFailed || Row.IsSkipped) Error = Row.Details.Trim();
    }

    private async Task DoAsync(Func<Task<OpResult>> op)
    {
        if (IsWorking || Row.Main.IsBusy || Row.IsBusy) return;
        IsWorking = true;
        Error = "";
        try
        {
            var r = await op();
            if (r.Outcome != Outcome.Success) Error = r.Message.Trim();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { Error = e.Message; }
        finally { IsWorking = false; }
        await Row.ReloadAsync();
    }
}

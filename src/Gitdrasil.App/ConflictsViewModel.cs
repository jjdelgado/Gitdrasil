using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Gitdrasil.Core;

namespace Gitdrasil.App;

/// <summary>Conflicts: the bar shown while a merge is unfinished, the merge tool, and marking files as resolved.</summary>
public partial class WorkingTreeViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPending), nameof(IsMerging), nameof(CanAmend), nameof(PendingTitle), nameof(PendingNote))]
    private PendingOperation? _pending;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PendingNote), nameof(CommitTip))]
    private int _conflictCount;

    public bool HasPending => Pending != null;
    public bool IsMerging => Pending?.Kind == PendingKind.Merge;

    /// <summary>Git refuses to amend in the middle of these.</summary>
    public bool CanAmend => Pending?.Kind is not (PendingKind.Merge or PendingKind.CherryPick);

    public string PendingTitle => Pending switch
    {
        null => "",
        { Kind: PendingKind.Merge, Title: "" } => "Merge in progress",
        { Kind: PendingKind.Merge } p => "Merge in progress: " + p.Title,
        { Kind: PendingKind.Rebase } => "Rebase in progress",
        { Kind: PendingKind.CherryPick } => "Cherry-pick in progress",
        _ => "Revert in progress",
    };

    public string PendingNote => (ConflictCount switch
    {
        0 => IsMerging ? "No conflicts left. Finish it to commit the merge." : "No conflicts left.",
        1 => "1 file with conflicts to resolve.",
        var n => $"{n} files with conflicts to resolve.",
    }) + (IsMerging ? "" : " Continue or abort it in a console.");

    /// <summary>The diff shows a file in conflict.</summary>
    public bool IsConflictShown => ShowChanges && Focused?.IsConflict == true;
    public bool CanMergeShown => ShowChanges && Focused?.CanMerge == true;

    private void ShowPending(PendingOperation? pending)
    {
        ConflictCount = Unstaged.Count(f => f.IsConflict);
        Pending = pending;
        if (!CanAmend) Amend = false;
        RuleChanged(); // merges are not checked
        OnPropertyChanged(nameof(IsConflictShown)); // the file shown may have been resolved meanwhile
        OnPropertyChanged(nameof(CanMergeShown));
        FinishMergeCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Shows the first file in conflict.</summary>
    public async Task ShowConflictsAsync()
    {
        ShowHistory = false;
        await LoadAsync();
        if (Unstaged.FirstOrDefault(f => f.IsConflict) is { } first) Select(first);
    }

    [RelayCommand]
    private async Task OpenMergeToolAsync(FileChangeViewModel f)
    {
        if (Row.Main.FindMergeTool(out var problem) is not { } tool) { Error = problem; return; }
        Error = "";
        var (files, error) = await _tree.PrepareMergeAsync(f.Change);
        Error = files == null ? error : Row.Main.OpenMergeTool(files, tool) ?? "";
    }

    /// <summary>Staging a conflicted file tells git it is resolved, so files that still have conflict markers are asked about.</summary>
    private async Task StageFilesAsync(List<FileChange> files)
    {
        var marked = await Task.Run(() => _tree.WithConflictMarkers(files));
        if (marked.Count > 0 && !await Row.Main.Confirm(
                marked.Count == 1 ? $"{System.IO.Path.GetFileName(marked[0].Path)} still has conflict markers" : $"{marked.Count} files still have conflict markers",
                "The lines starting with <<<<<<< and >>>>>>> are still there, and would be committed as part of the file.", "Mark as resolved anyway")) return;
        await DoAsync(() => _tree.StageAsync(files));
    }

    private bool CanFinishMerge => !IsWorking && IsMerging && ConflictCount == 0;

    /// <summary>Commits the merge with the message in the commit box, or git's default when it is empty.</summary>
    [RelayCommand(CanExecute = nameof(CanFinishMerge))]
    private Task FinishMergeAsync() => Message.Trim() != "" ? CommitThenAsync(push: false) : RunOnRowAsync(_tree.FinishMergeAsync);

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task AbortMergeAsync()
    {
        if (!await Row.Main.Confirm("Abort this merge?",
                "The files go back to how they were before the merge, and conflicts resolved so far are lost. " +
                "If there were uncommitted changes when the merge started, git may not be able to restore them all.", "Abort merge")) return;
        await RunOnRowAsync(Row.Repo.AbortMergeAsync);
    }
}

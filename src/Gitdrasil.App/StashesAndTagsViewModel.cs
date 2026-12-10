using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Gitdrasil.Core;

namespace Gitdrasil.App;

/// <summary>A question for a small dialog: one text box, optionally a second one and a checkbox.</summary>
public sealed record Question(string Title, string Text, string Placeholder, string Action,
    string? SecondPlaceholder = null, string? Option = null, bool OptionValue = false, Func<string, Task<string?>>? Validate = null);

public sealed record Answer(string Text, string Second, bool Option);

/// <summary>A stash or a tag in the branches pane. Clicking one shows its changes in the diff pane.</summary>
public abstract partial class RefViewModel(WorkingTreeViewModel owner) : ObservableObject
{
    public WorkingTreeViewModel Owner { get; } = owner;
    /// <summary>Stays the same across reloads, so the chosen item stays chosen.</summary>
    public abstract string Key { get; }
    public abstract string Name { get; }
    public abstract string Tip { get; }
    public abstract string DiffTitle { get; }
    public abstract Task<List<DiffLine>> LoadDiffAsync(WorkingTree tree);
    [ObservableProperty] private bool _isSelected;

    protected static string Date(DateTimeOffset d) => d == DateTimeOffset.MinValue ? "" : d.LocalDateTime.ToString("yyyy-MM-dd HH:mm");
}

public sealed class StashViewModel(WorkingTreeViewModel owner, Stash stash) : RefViewModel(owner)
{
    public Stash Stash { get; } = stash;
    public override string Key => "stash:" + Stash.Commit;
    public override string Name => Stash.Message;
    public override string Tip => $"{Stash.Message}\n{(Stash.Branch == "" ? "" : $"On {Stash.Branch}, ")}{Date(Stash.When)}\nRight-click to pop, apply or drop";
    public override string DiffTitle => "Stash · " + Stash.Message;
    public override Task<List<DiffLine>> LoadDiffAsync(WorkingTree tree) => tree.GetStashDiffAsync(Stash);
}

public sealed class TagViewModel(WorkingTreeViewModel owner, Tag tag) : RefViewModel(owner)
{
    public Tag Tag { get; } = tag;
    public override string Key => "tag:" + Tag.Name;
    public override string Name => Tag.Name;
    public override string Tip => $"{Tag.Name}{(Tag.IsAnnotated ? "" : " (lightweight)")}\n{Tag.Subject}\n{Date(Tag.When)}\nRight-click to push or delete";
    public override string DiffTitle => "Tag · " + Tag.Name;
    public override Task<List<DiffLine>> LoadDiffAsync(WorkingTree tree) => tree.GetTagDiffAsync(Tag);
}

/// <summary>Stashes and tags of the repository, listed under its branches.</summary>
public partial class WorkingTreeViewModel
{
    [ObservableProperty] private IReadOnlyList<StashViewModel> _stashes = [];
    [ObservableProperty] private IReadOnlyList<TagViewModel> _tags = [];
    [ObservableProperty] private bool _showStashes = true;
    [ObservableProperty] private bool _showTags;
    private string? _shownKey;

    [RelayCommand] private void ToggleStashes() => ShowStashes = !ShowStashes;
    [RelayCommand] private void ToggleTags() => ShowTags = !ShowTags;

    private async Task LoadRefsAsync()
    {
        List<Stash> stashes;
        List<Tag> tags;
        try { (stashes, tags) = (await _tree.GetStashesAsync(), await _tree.GetTagsAsync()); }
        catch (InvalidOperationException e) { Error = e.Message; return; }
        Stashes = [.. stashes.Select(s => new StashViewModel(this, s))];
        Tags = [.. tags.Select(t => new TagViewModel(this, t))];
        var shown = Stashes.Concat<RefViewModel>(Tags).FirstOrDefault(r => r.Key == _shownKey);
        if (shown != null) shown.IsSelected = true;
        else if (_shownKey != null) HideRef(); // dropped or deleted
    }

    /// <summary>Shows the stash's or tag's changes in the diff pane, in place of a file's.</summary>
    public async Task ShowAsync(RefViewModel item)
    {
        foreach (var r in Stashes.Concat<RefViewModel>(Tags)) r.IsSelected = r == item;
        _shownKey = item.Key;
        ForgetHistoryDiff();
        StagedSelection.Clear();
        UnstagedSelection.Clear();
        Focused = null;
        var version = ++_diffVersion;
        List<DiffLine> lines;
        try { lines = await item.LoadDiffAsync(_tree); }
        catch (Exception e) when (e is IOException or InvalidOperationException) { lines = [new(DiffKind.Note, e.Message)]; }
        if (version != _diffVersion) return;
        DiffTitle = item.DiffTitle;
        Diff = [.. lines.Select(l => new DiffRowViewModel(l))];
    }

    private void HideRef()
    {
        _shownKey = null;
        foreach (var r in Stashes.Concat<RefViewModel>(Tags)) r.IsSelected = false;
        if (Focused == null) (Diff, DiffTitle) = ([], "");
    }

    [RelayCommand]
    private async Task StashChangesAsync()
    {
        var a = await Row.Main.Ask(new Question("Stash changes",
            "Staged and unstaged changes are put aside, and the files go back to the last commit. Pop the stash to bring them back.",
            "Message (optional)", "Stash", Option: "Include new files", OptionValue: true));
        if (a != null) await DoAsync(() => _tree.StashAsync(a.Text, a.Option));
    }

    [RelayCommand] private Task PopStashAsync(StashViewModel s) => DoAsync(() => _tree.ApplyStashAsync(s.Stash, drop: true));
    [RelayCommand] private Task ApplyStashAsync(StashViewModel s) => DoAsync(() => _tree.ApplyStashAsync(s.Stash, drop: false));

    [RelayCommand]
    private async Task DropStashAsync(StashViewModel s)
    {
        if (await Row.Main.Confirm("Drop this stash?", $"\"{s.Name}\" and its changes are deleted. This cannot be undone.", "Drop"))
            await DoAsync(() => _tree.DropStashAsync(s.Stash));
    }

    [RelayCommand]
    private async Task NewTagAsync()
    {
        var a = await Row.Main.Ask(new Question("New tag", "Tags the current commit. With a message, the tag is annotated.",
            "v1.0.0", "Create", SecondPlaceholder: "Message (optional)", Validate: _tree.CheckTagNameAsync));
        if (a != null) await DoAsync(() => _tree.CreateTagAsync(a.Text, a.Second));
    }

    [RelayCommand] private Task PushTagAsync(TagViewModel t) => RunOnRowAsync(() => _tree.PushTagAsync(t.Tag));

    [RelayCommand]
    private async Task DeleteTagAsync(TagViewModel t)
    {
        if (await Row.Main.Confirm($"Delete tag {t.Name}?", "The tag is deleted here. If it was pushed, it stays on the remote.", "Delete"))
            await DoAsync(() => _tree.DeleteTagAsync(t.Tag));
    }

    [RelayCommand] private Task CopyTagNameAsync(TagViewModel t) => Row.Main.CopyText(t.Name);
}

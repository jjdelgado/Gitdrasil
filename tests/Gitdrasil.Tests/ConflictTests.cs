using System.Text;
using Gitdrasil.Core;
using Xunit;

namespace Gitdrasil.Tests;

public sealed class ConflictTests : IDisposable
{
    private readonly Sandbox _s = new();
    private readonly string _d;
    private readonly WorkingTree _tree;

    public ConflictTests()
    {
        _d = _s.Clone("r");
        foreach (var (k, v) in new[] { ("user.name", "t"), ("user.email", "t@example.invalid"), ("commit.gpgsign", "false"), ("core.autocrlf", "false") })
            _s.Git(_d, "config", k, v);
        _tree = new WorkingTree(_d, Sandbox.Runner);
    }

    public void Dispose() => _s.Dispose();

    private static readonly Branch Other = new("feature/a", "feature/a", false, false);
    private string Full(string file) => Path.Combine(_d, file);

    /// <summary>Changes the same file on both branches (null deletes it) and starts merging feature/a into master.</summary>
    private async Task<FileChange> Conflict(byte[]? mine, byte[]? theirs, string file = "file.txt")
    {
        void Commit(string branch, byte[]? content)
        {
            _s.Git(_d, "checkout", "-q", branch);
            if (content == null) File.Delete(Full(file)); else File.WriteAllBytes(Full(file), content);
            _s.Git(_d, "add", "-A"); _s.Git(_d, "commit", "-qm", branch);
        }
        Commit("feature/a", theirs);
        Commit("master", mine);
        var r = await _s.Repo(_d).MergeAsync(Other, keepConflicts: true);
        Assert.Equal((Outcome.Skipped, true, $"Merging feature/a conflicts in {file}"), (r.Outcome, r.InConflict, r.Message));
        return Assert.Single((await _tree.GetChangesAsync()).Files!, f => f.Kind == ChangeKind.Conflict);
    }

    private Task<FileChange> Conflict(string? mine = "mine\n", string? theirs = "theirs\n") =>
        Conflict(mine == null ? null : Encoding.UTF8.GetBytes(mine), theirs == null ? null : Encoding.UTF8.GetBytes(theirs));

    [Fact]
    public async Task A_resolved_merge_is_finished_with_gits_default_message()
    {
        Assert.Null(await _tree.GetPendingAsync());
        var f = await Conflict();
        Assert.Equal(new PendingOperation(PendingKind.Merge, "Merge branch 'feature/a'"), await _tree.GetPendingAsync());
        Assert.Equal(Outcome.Failed, (await _tree.FinishMergeAsync()).Outcome); // not while there are conflicts

        Assert.Equal([f], _tree.WithConflictMarkers([f]));
        Sandbox.Write(_d, "file.txt", "both\n");
        Assert.Empty(_tree.WithConflictMarkers([f]));
        await _tree.StageAsync([f]);
        Assert.Equal(Outcome.Success, (await _tree.FinishMergeAsync()).Outcome);
        Assert.Null(await _tree.GetPendingAsync());
        Assert.Equal("Merge branch 'feature/a'", _s.Git(_d, "log", "-1", "--format=%B")); // without the "# Conflicts" comment
        Assert.Equal(3, _s.Git(_d, "rev-list", "--parents", "-n1", "HEAD").Split(' ').Length);
    }

    [Fact]
    public async Task A_merge_resolved_with_our_own_version_can_be_finished_with_nothing_staged()
    {
        var f = await Conflict();
        Sandbox.Write(_d, "file.txt", "mine\n");
        Assert.Contains("mark it as resolved", Assert.Single(await _tree.GetDiffAsync(f, false)).Text);
        await _tree.StageAsync([f]);
        Assert.Empty((await _tree.GetChangesAsync()).Files!);
        Assert.NotNull(await _tree.GetPendingAsync());
        Assert.Equal(Outcome.Success, (await _tree.CommitAsync("my own message")).Outcome);
        Assert.Equal(3, _s.Git(_d, "rev-list", "--parents", "-n1", "HEAD").Split(' ').Length);
    }

    [Fact]
    public async Task Aborting_puts_everything_back()
    {
        await Conflict();
        Assert.Equal(Outcome.Success, (await _s.Repo(_d).AbortMergeAsync()).Outcome);
        Assert.Null(await _tree.GetPendingAsync());
        Assert.Equal("", _s.Git(_d, "status", "--porcelain"));
        Assert.Equal("mine\n", File.ReadAllText(Full("file.txt")));
        Assert.Equal(Outcome.Failed, (await _s.Repo(_d).AbortMergeAsync()).Outcome); // nothing to abort
    }

    [Fact]
    public async Task The_diff_of_a_conflict_is_an_ordinary_one_against_our_version()
    {
        var f = await Conflict("same\nmine\n", "same\ntheirs\n");
        var lines = await _tree.GetDiffAsync(f, false);
        Assert.Equal(DiffKind.Hunk, lines[0].Kind);
        Assert.All(lines, l => Assert.Null(l.Chunk)); // a conflict is not staged in chunks
        Assert.Equal(["same", "<<<<<<< HEAD", "mine", "=======", "theirs", ">>>>>>> feature/a"], lines.Skip(1).Select(l => l.Text));
        Assert.Equal([1, 2, 3, 4, 5, 6], lines.Skip(1).Select(l => l.New));
    }

    [Theory]
    [InlineData("<<<<<<< HEAD\n", true)]
    [InlineData("a\r\n>>>>>>> x\r\n", true)]
    [InlineData("<<<<<<<\n", true)]
    [InlineData("Title\n=======\n", false)]
    [InlineData("<<<<<<<<<< ten\n", false)]
    [InlineData("  <<<<<<< indented\n", false)]
    public async Task Only_real_conflict_markers_count(string text, bool marked)
    {
        var f = await Conflict();
        Sandbox.Write(_d, "file.txt", text);
        Assert.Equal(marked, _tree.WithConflictMarkers([f]).Count == 1);
        Assert.Empty(_tree.WithConflictMarkers([f with { Kind = ChangeKind.Ordinary }])); // only conflicted files are checked
    }

    [Theory]
    [InlineData("file.txt")]
    [InlineData("a b é.txt")] // added on both sides, so there is no common version
    public async Task The_merge_tool_gets_the_three_versions_byte_for_byte(string file)
    {
        byte[] mine = [0xff, 0xfe, 0, 1, 13, 10, 0xe9], theirs = [0xe9, 0, 10, 7];
        var f = await Conflict(mine, theirs, file);
        var (files, error) = await _tree.PrepareMergeAsync(f);
        Assert.Equal("", error);
        Assert.Equal(mine, File.ReadAllBytes(files!.Mine));
        Assert.Equal(theirs, File.ReadAllBytes(files.Theirs));
        Assert.Equal(file == "file.txt" ? "1" : "", File.ReadAllText(files.Base));
        Assert.Equal(Path.GetFullPath(Full(file)), files.Result);
        Assert.EndsWith(".mine.txt", files.Mine);
        Assert.Empty(Directory.GetFiles(_d, ".merge_file*")); // nothing left behind in the repository
        Directory.Delete(Path.GetDirectoryName(files.Mine)!, true);
    }

    [Theory]
    [InlineData(null, "theirs\n")]
    [InlineData("mine\n", null)]
    public async Task A_file_deleted_on_one_side_is_kept_or_removed_but_not_merged(string? mine, string? theirs)
    {
        var f = await Conflict(mine, theirs);
        Assert.False(f.HasBothSides);
        Assert.StartsWith("Deleted or renamed on one side", Assert.Single(await _tree.GetDiffAsync(f, false)).Text);
        Assert.NotEqual("", (await _tree.PrepareMergeAsync(f)).Error);
        Assert.Equal(Outcome.Success, (await _tree.DeleteAsync([f])).Outcome);
        Assert.Equal(Outcome.Success, (await _tree.FinishMergeAsync()).Outcome);
        Assert.False(File.Exists(Full("file.txt")));
    }

    [Fact]
    public async Task Other_unfinished_operations_are_recognised()
    {
        await Conflict();
        await _s.Repo(_d).AbortMergeAsync();
        async Task<PendingKind?> After(params string[] args)
        {
            Assert.False((await Sandbox.Runner.RunAsync(_d, args)).Ok); // it conflicts
            var kind = (await _tree.GetPendingAsync())?.Kind;
            _s.Git(_d, args[0], "--abort");
            return kind;
        }
        Assert.Equal(PendingKind.Rebase, await After("rebase", "feature/a"));
        Assert.Equal(PendingKind.CherryPick, await After("cherry-pick", "feature/a"));
        _s.Commit(_d, "file.txt", "later\n");
        Assert.Equal(PendingKind.Revert, await After("revert", "--no-edit", "HEAD~1"));
        Assert.Null(await _tree.GetPendingAsync());
    }

    [Fact]
    public async Task A_merge_in_a_linked_worktree_is_seen_there_only()
    {
        await Conflict();
        await _s.Repo(_d).AbortMergeAsync();
        var linked = Path.Combine(_s.Work, "linked");
        _s.Git(_d, "worktree", "add", "-q", "-b", "linked", linked, "master");
        Assert.True((await _s.Repo(linked).MergeAsync(Other, keepConflicts: true)).InConflict);
        Assert.Equal(PendingKind.Merge, (await new WorkingTree(linked, Sandbox.Runner).GetPendingAsync())?.Kind);
        Assert.Null(await _tree.GetPendingAsync());
    }

    [Theory]
    [InlineData("WinMergeU.exe", "WinMerge")]
    [InlineData("meld", "Meld")]
    [InlineData("KDIFF3.EXE", "KDiff3")]
    [InlineData("bcomp", "Beyond Compare")]
    [InlineData("p4merge", "P4Merge")]
    [InlineData("Code.exe", "VS Code")]
    [InlineData("code-insiders", "VS Code")]
    [InlineData("code.cmd", null)]
    [InlineData("notepad.exe", null)]
    public void Merge_tools_are_known_by_their_program(string program, string? name)
    {
        var tool = MergeTools.Find(Path.Combine(_s.Work, program));
        Assert.Equal(name, tool?.Name);
        if (tool == null) return;
        var args = tool.Arguments(new("B", "M", "T", "R")); // every tool gets both versions and where to save
        Assert.Contains("M", args); Assert.Contains("T", args);
        Assert.Contains(args, a => a == "R" || a.EndsWith("=R"));
    }
}

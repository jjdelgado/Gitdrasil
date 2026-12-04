using Gitdrasil.Core;
using Xunit;

namespace Gitdrasil.Tests;

public sealed class WorkingTreeTests : IDisposable
{
    private readonly Sandbox _s = new();
    public void Dispose() => _s.Dispose();

    private string Repo()
    {
        var d = _s.Clone("r");
        _s.Git(d, "config", "user.name", "t"); _s.Git(d, "config", "user.email", "t@example.invalid");
        _s.Git(d, "config", "commit.gpgsign", "false");
        return d;
    }

    private static WorkingTree Tree(string d) => new(d, Sandbox.Runner);

    private static async Task<List<FileChange>> Files(string d) => (await Tree(d).GetChangesAsync()).Files!;

    [Fact]
    public void Status_is_parsed_with_spaces_renames_and_conflicts()
    {
        var text = string.Join('\0',
            "1 .M N... 100644 100644 100644 aaa bbb my file.txt",
            "2 R. N... 100644 100644 100644 aaa bbb R100 new name.txt", "old name.txt",
            "u UU N... 100644 100644 100644 100644 aaa bbb ccc both.txt",
            "? dir/new file.txt", "");
        var f = FileChange.Parse(text);
        Assert.Equal(["my file.txt", "new name.txt", "both.txt", "dir/new file.txt"], f.Select(x => x.Path));
        Assert.Equal("old name.txt", f[1].OldPath);
        Assert.Equal((false, true), (f[0].IsStaged, f[0].IsUnstaged));
        Assert.Equal((true, false), (f[1].IsStaged, f[1].IsUnstaged));
        Assert.Equal((false, true, "!"), (f[2].IsStaged, f[2].IsUnstaged, f[2].Describe(false).Letter));
        Assert.Equal(("U", false), (f[3].Describe(false).Letter, f[3].IsTracked));
    }

    [Fact]
    public void Diff_lines_are_numbered_on_both_sides()
    {
        var d = DiffLine.Parse("diff --git a/f b/f\nindex 1..2 100644\n--- a/f\n+++ b/f\n@@ -3,3 +3,3 @@ ctx\n same\n-old\n+new\n same\n");
        Assert.Equal([DiffKind.Hunk, DiffKind.Context, DiffKind.Removed, DiffKind.Added, DiffKind.Context], d.Select(l => l.Kind));
        Assert.Equal(((int?)3, (int?)3), (d[1].Old, d[1].New));
        Assert.Equal(((int?)4, (int?)null), (d[2].Old, d[2].New));
        Assert.Equal(((int?)null, (int?)4), (d[3].Old, d[3].New));
        Assert.Equal(((int?)5, (int?)5), (d[4].Old, d[4].New));
    }

    [Fact]
    public async Task Stage_unstage_and_diff()
    {
        var d = Repo();
        Sandbox.Write(d, "file.txt", "2");
        Sandbox.Write(d, "new file.txt", "hello");
        var files = await Files(d);
        Assert.Equal(2, files.Count(f => f.IsUnstaged));
        var diff = await Tree(d).GetDiffAsync(files.Single(f => f.Path == "file.txt"), staged: false);
        Assert.Contains(diff, l => l.Kind == DiffKind.Removed && l.Text == "1");
        Assert.Contains(diff, l => l.Kind == DiffKind.Added && l.Text == "2");
        var untracked = await Tree(d).GetDiffAsync(files.Single(f => f.Path == "new file.txt"), staged: false);
        Assert.Contains(untracked, l => l.Kind == DiffKind.Added && l.Text == "hello");

        await Tree(d).StageAsync(files);
        files = await Files(d);
        Assert.True(files.All(f => f.IsStaged && !f.IsUnstaged));
        Assert.Contains(await Tree(d).GetDiffAsync(files[0], staged: true), l => l.Kind == DiffKind.Added);

        await Tree(d).UnstageAsync(files.Where(f => f.Path == "new file.txt").ToList());
        files = await Files(d);
        Assert.Equal(ChangeKind.Untracked, files.Single(f => f.Path == "new file.txt").Kind);
    }

    [Fact]
    public async Task Unstage_works_before_the_first_commit()
    {
        var d = Path.Combine(_s.Work, "fresh"); Directory.CreateDirectory(d); _s.Git(d, "init", "-q");
        Sandbox.Write(d, "a.txt", "a"); _s.Git(d, "add", ".");
        Assert.Equal(Outcome.Success, (await Tree(d).UnstageAsync(await Files(d))).Outcome);
        Assert.Equal(ChangeKind.Untracked, (await Files(d)).Single().Kind);
    }

    [Fact]
    public async Task Discard_unstaged_keeps_what_is_staged()
    {
        var d = Repo();
        Sandbox.Write(d, "file.txt", "staged"); _s.Git(d, "add", ".");
        Sandbox.Write(d, "file.txt", "more");
        Sandbox.Write(d, "junk.txt", "x");
        var r = await Tree(d).DiscardAsync((await Files(d)).Where(f => f.IsUnstaged).ToList(), staged: false);
        Assert.Equal(Outcome.Success, r.Outcome);
        Assert.Equal("staged", File.ReadAllText(Path.Combine(d, "file.txt")));
        Assert.False(File.Exists(Path.Combine(d, "junk.txt")));
    }

    [Fact]
    public async Task Discard_staged_goes_back_to_the_last_commit()
    {
        var d = Repo();
        Sandbox.Write(d, "file.txt", "staged"); Sandbox.Write(d, "added.txt", "x"); _s.Git(d, "add", ".");
        Sandbox.Write(d, "file.txt", "more");
        await Tree(d).DiscardAsync((await Files(d)).Where(f => f.IsStaged).ToList(), staged: true);
        Assert.Equal("1", File.ReadAllText(Path.Combine(d, "file.txt")));
        Assert.False(File.Exists(Path.Combine(d, "added.txt")));
        Assert.Empty(await Files(d));
    }

    [Fact]
    public async Task Remove_stop_tracking_and_ignore()
    {
        var d = Repo();
        Sandbox.Write(d, "keep.txt", "k"); _s.Commit(d, "gone.txt", "g");
        Sandbox.Write(d, "gone.txt", "changed"); Sandbox.Write(d, "keep.txt", "changed");
        Sandbox.Write(d, "build[1].log", "x");
        var files = await Files(d);

        await Tree(d).DeleteAsync(files.Where(f => f.Path == "gone.txt").ToList());
        Assert.False(File.Exists(Path.Combine(d, "gone.txt")));
        await Tree(d).StopTrackingAsync(files.Where(f => f.Path == "keep.txt").ToList());
        Assert.True(File.Exists(Path.Combine(d, "keep.txt")));
        await Tree(d).IgnoreAsync(files.Where(f => f.Path == "build[1].log").ToList());
        Assert.Equal("/build\\[1\\].log\n", File.ReadAllText(Path.Combine(d, ".gitignore")));

        files = await Files(d);
        Assert.Equal('D', files.Single(f => f.Path == "gone.txt").X);
        Assert.Equal('D', files.Single(f => f.Path == "keep.txt" && f.IsStaged).X);
        Assert.DoesNotContain(files, f => f.Path == "build[1].log");
    }

    [Fact]
    public async Task Commit_then_push_sets_the_upstream_of_a_new_branch()
    {
        var d = Repo();
        Assert.Equal(Outcome.Skipped, (await Tree(d).CommitAsync("  ")).Outcome);
        _s.Git(d, "checkout", "-q", "-b", "feature/new");
        Sandbox.Write(d, "file.txt", "2"); _s.Git(d, "add", ".");
        var c = await Tree(d).CommitAsync("Change the file\n\nWith a body");
        Assert.Equal(Outcome.Success, c.Outcome);
        Assert.EndsWith("Change the file", c.Message);
        Assert.Equal("Change the file\n\nWith a body", _s.Git(d, "log", "-1", "--format=%B"));

        var p = await Tree(d).PushAsync(interactive: false);
        Assert.Equal(("Pushed feature/new and set its upstream", Outcome.Success), (p.Message, p.Outcome));
        Assert.Equal("origin/feature/new", _s.Git(d, "rev-parse", "--abbrev-ref", "@{upstream}"));
        _s.Commit(d, "file.txt", "3");
        Assert.Equal("Pushed feature/new", (await Tree(d).PushAsync(interactive: false)).Message);
    }

    [Fact]
    public void Ignore_patterns_match_only_that_path()
    {
        Assert.Equal("/a/b.txt", WorkingTree.IgnorePattern("a/b.txt"));
        Assert.Equal("/\\#x\\*", WorkingTree.IgnorePattern("#x*"));
        Assert.Equal("/\\!x\\*", WorkingTree.IgnorePattern("!x*"));
    }
}

using Gitdrasil.Core;
using Xunit;

namespace Gitdrasil.Tests;

public sealed class StashesAndTagsTests : IDisposable
{
    private readonly Sandbox _s = new();
    public void Dispose() => _s.Dispose();

    private string Repo()
    {
        var d = _s.Clone("r");
        _s.Git(d, "config", "user.name", "t"); _s.Git(d, "config", "user.email", "t@example.invalid");
        _s.Git(d, "config", "commit.gpgsign", "false"); _s.Git(d, "config", "tag.gpgsign", "false");
        return d;
    }

    private static WorkingTree Tree(string d) => new(d, Sandbox.Runner);
    private static string Read(string d, string f) => File.ReadAllText(Path.Combine(d, f)).ReplaceLineEndings("\n");

    [Fact]
    public void Stash_list_is_parsed_with_and_without_a_message()
    {
        var s = Stash.Parse("stash@{0}\u001faaa\u001fOn feature/x: half done\u001f1700000000\n" +
                            "stash@{1}\u001fbbb\u001fWIP on master: 1a2b3c4 Fix: the thing\u001f1700000000\nnoise\n");
        Assert.Equal([(0, "aaa", "half done", "feature/x"), (1, "bbb", "WIP: Fix: the thing", "master")],
            s.Select(x => (x.Index, x.Commit, x.Message, x.Branch)));
        Assert.Equal("stash@{1}", s[1].Ref);
    }

    [Fact]
    public void Diffs_of_several_files_name_each_file()
    {
        var d = DiffLine.Parse("diff --git a/one two.txt b/one two.txt\n--- a/one two.txt\n+++ b/one two.txt\n@@ -1 +1 @@\n-a\n+b\n" +
                               "diff --git a/old.txt b/new.txt\nsimilarity index 90%\n@@ -1 +1 @@\n-c\n+d\n", fileNames: true);
        Assert.Equal(["one two.txt", "new.txt"], d.Where(l => l.Kind == DiffKind.Header).Select(l => l.Text));
        Assert.DoesNotContain(DiffLine.Parse("diff --git a/x b/x\n@@ -1 +1 @@\n-a\n+b\n"), l => l.Kind == DiffKind.Header);
    }

    [Fact]
    public async Task Stash_shows_pops_applies_and_drops()
    {
        var d = Repo();
        Sandbox.Write(d, "file.txt", "changed\n");
        Sandbox.Write(d, "new.txt", "new\n");
        Assert.Equal(Outcome.Success, (await Tree(d).StashAsync("  my work ", includeUntracked: true)).Outcome);
        Assert.Equal("1", Read(d, "file.txt"));
        Assert.False(File.Exists(Path.Combine(d, "new.txt")));
        var mine = Assert.Single(await Tree(d).GetStashesAsync());
        Assert.Equal(("my work", "master"), (mine.Message, mine.Branch));

        var diff = await Tree(d).GetStashDiffAsync(mine);
        Assert.Equal(["file.txt", "new.txt"], diff.Where(l => l.Kind == DiffKind.Header).Select(l => l.Text));
        Assert.Contains(diff, l => l.Kind == DiffKind.Added && l.Text == "new");

        // Another stash on top moves mine to stash@{1}; it is still found by its commit.
        Sandbox.Write(d, "file.txt", "other\n");
        Assert.Equal(Outcome.Success, (await Tree(d).StashAsync("", includeUntracked: false)).Outcome);
        Assert.Equal("WIP: 1", (await Tree(d).GetStashesAsync())[0].Message);
        Assert.Equal(Outcome.Success, (await Tree(d).ApplyStashAsync(mine, drop: false)).Outcome);
        Assert.Equal("changed\n", Read(d, "file.txt"));
        Assert.Equal(2, (await Tree(d).GetStashesAsync()).Count); // apply keeps it

        _s.Git(d, "checkout", "--", "."); File.Delete(Path.Combine(d, "new.txt"));
        Assert.Equal(Outcome.Success, (await Tree(d).ApplyStashAsync(mine, drop: true)).Outcome);
        Assert.Equal("new\n", Read(d, "new.txt"));
        var left = Assert.Single(await Tree(d).GetStashesAsync());
        Assert.Equal(Outcome.Success, (await Tree(d).DropStashAsync(left)).Outcome);
        Assert.Empty(await Tree(d).GetStashesAsync());
        Assert.Equal(Outcome.Skipped, (await Tree(d).DropStashAsync(left)).Outcome);
    }

    [Fact]
    public async Task Nothing_to_stash_is_skipped_and_a_conflicting_pop_keeps_the_stash()
    {
        var d = Repo();
        Assert.Equal(Outcome.Skipped, (await Tree(d).StashAsync("", true)).Outcome);
        Sandbox.Write(d, "file.txt", "stashed\n");
        await Tree(d).StashAsync("", false);
        _s.Commit(d, "file.txt", "committed meanwhile\n");
        var s = Assert.Single(await Tree(d).GetStashesAsync());
        Assert.Equal(Outcome.Failed, (await Tree(d).ApplyStashAsync(s, drop: true)).Outcome);
        Assert.Single(await Tree(d).GetStashesAsync());
    }

    [Fact]
    public async Task Tags_are_checked_created_listed_shown_pushed_and_deleted()
    {
        var d = Repo();
        Assert.Equal("Enter a name", await Tree(d).CheckTagNameAsync(""));
        Assert.NotNull(await Tree(d).CheckTagNameAsync("bad name"));
        Assert.Equal(Outcome.Success, (await Tree(d).CreateTagAsync("v1", "")).Outcome);
        Assert.Equal("v1 already exists", await Tree(d).CheckTagNameAsync("v1"));
        _s.Commit(d, "file.txt", "2\n");
        _s.Git(d, "commit", "--amend", "-qm", "Second");
        Assert.Equal(Outcome.Success, (await Tree(d).CreateTagAsync("v2", "Release two\n\nNotes")).Outcome);

        var tags = (await Tree(d).GetTagsAsync()).OrderByDescending(t => t.Name).ToList(); // both made this second: date order is a tie
        Assert.Equal([("v2", true, "Release two"), ("v1", false, "1")], tags.Select(t => (t.Name, t.IsAnnotated, t.Subject)));
        var shown = await Tree(d).GetTagDiffAsync(tags[0]);
        Assert.Equal("Tag: Release two", shown[0].Text);
        Assert.Contains(shown, l => l.Kind == DiffKind.Note && l.Text == "Second");
        Assert.Contains(shown, l => l.Kind == DiffKind.Header && l.Text == "file.txt");
        Assert.Contains(shown, l => l.Kind == DiffKind.Added && l.Text == "2");

        Assert.Equal(Outcome.Success, (await Tree(d).PushTagAsync(tags[0], interactive: false)).Outcome);
        Assert.Contains("refs/tags/v2", _s.Git(d, "ls-remote", "--tags", "origin"));
        Assert.Equal(Outcome.Success, (await Tree(d).DeleteTagAsync(tags[0])).Outcome);
        Assert.Equal(["v1"], (await Tree(d).GetTagsAsync()).Select(t => t.Name));
        Assert.Contains("refs/tags/v2", _s.Git(d, "ls-remote", "--tags", "origin")); // deleting here keeps the pushed one
    }
}

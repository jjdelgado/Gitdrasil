using Gitdrasil.Core;
using Xunit;

namespace Gitdrasil.Tests;

public sealed class HistoryTests : IDisposable
{
    private readonly Sandbox _s = new();
    public void Dispose() => _s.Dispose();
    private static readonly string[] Main = ["master", "main"];

    private string Repo()
    {
        var d = _s.Clone("r");
        _s.Git(d, "config", "user.name", "t"); _s.Git(d, "config", "user.email", "t@example.invalid");
        _s.Git(d, "config", "commit.gpgsign", "false");
        return d;
    }

    private void Save(string d, string file, string text, string message)
    {
        Sandbox.Write(d, file, text);
        _s.Git(d, "add", "-A"); _s.Git(d, "commit", "-qm", message);
    }

    private static WorkingTree Tree(string d) => new(d, Sandbox.Runner);

    [Fact]
    public void Log_lines_and_file_lists_are_parsed()
    {
        var c = Assert.Single(Core.Commit.Parse("a1b2c3d4e5\u001fa1b2c3d\u001fAnn\u001f1700000000\u001fFix: it\u001fHEAD -> main, tag: v1, origin/main, tag: v1.0\nbad\n"));
        Assert.Equal(("a1b2c3d", "Ann", "Fix: it"), (c.ShortHash, c.Author, c.Subject));
        Assert.Equal(["v1", "v1.0"], c.Tags);
        Assert.Equal([new CommitFile('M', "a b.txt"), new CommitFile('R', "new.txt", "old.txt")],
            CommitFile.Parse("M\ta b.txt\nR097\told.txt\tnew.txt\n\n"));
        Assert.Equal("5m", CommitViewModelAges(TimeSpan.FromMinutes(5)));
        Assert.Equal("3d", CommitViewModelAges(TimeSpan.FromDays(3.5)));
    }

    private static string CommitViewModelAges(TimeSpan ago) =>
        App.CommitViewModel.Ages(DateTimeOffset.Now - ago, DateTimeOffset.Now);

    [Fact]
    public async Task Scopes_show_this_branch_the_main_branch_or_all_with_a_branch_for_each_commit()
    {
        var d = Repo();
        _s.Git(d, "checkout", "-q", "feature/a"); Save(d, "a.txt", "a", "On the feature");
        _s.Git(d, "checkout", "-q", "master"); Save(d, "m.txt", "m", "On master");
        _s.Push("r", "server.txt", "s"); _s.Git(d, "fetch", "-q");
        _s.Git(d, "checkout", "-q", "feature/a");

        Assert.Equal(["On the feature", "1"], (await Tree(d).GetHistoryAsync(HistoryScope.CurrentBranch, Main)).Select(c => c.Subject));
        Assert.Equal(["On master", "1"], (await Tree(d).GetHistoryAsync(HistoryScope.MainBranch, Main)).Select(c => c.Subject));
        Assert.Equal("master", await Tree(d).GetMainBranchNameAsync(Main));

        var all = (await Tree(d).GetHistoryAsync(HistoryScope.AllBranches, Main)).ToDictionary(c => c.Subject);
        Assert.Equal(["1", "On master", "On the feature", "server"], all.Keys.Order());
        Assert.Equal(("master", true), (all["On master"].Branch, all["On master"].IsTip));
        Assert.Equal(("master", false), (all["1"].Branch, all["1"].IsTip)); // on every branch: the main branch wins
        Assert.Equal(("feature/a", true), (all["On the feature"].Branch, all["On the feature"].IsTip));
        Assert.Equal(("origin/master", true), (all["server"].Branch, all["server"].IsTip)); // fetched, not pulled yet
        // The plain scopes carry no branch.
        Assert.All(await Tree(d).GetHistoryAsync(HistoryScope.CurrentBranch, Main), c => Assert.Equal("", c.Branch));
    }

    [Fact]
    public async Task Main_branch_found_on_the_remote_only_and_a_repository_without_commits()
    {
        var d = Repo();
        _s.Git(d, "checkout", "-q", "feature/a"); _s.Git(d, "branch", "-D", "master");
        Assert.Equal("origin/master", await Tree(d).GetMainBranchNameAsync(Main));
        Assert.Equal(["1"], (await Tree(d).GetHistoryAsync(HistoryScope.MainBranch, Main)).Select(c => c.Subject));
        Assert.Null(await Tree(d).GetMainBranchNameAsync(["trunk"]));
        Assert.Empty(await Tree(d).GetHistoryAsync(HistoryScope.MainBranch, ["trunk"]));

        var empty = Path.Combine(_s.Work, "empty");
        Directory.CreateDirectory(empty);
        _s.Git(empty, "init", "-q");
        Assert.Empty(await Tree(empty).GetHistoryAsync(HistoryScope.CurrentBranch, Main));
        Assert.Empty(await Tree(empty).GetHistoryAsync(HistoryScope.AllBranches, Main));
    }

    [Fact]
    public async Task A_commit_shows_its_message_branches_files_and_diffs()
    {
        var d = Repo();
        Save(d, "keep.txt", "one\ntwo\nthree\nfour\nfive\n", "Add keep");
        _s.Git(d, "mv", "keep.txt", "kept.txt");
        Sandbox.Write(d, "file.txt", "changed\n");
        _s.Git(d, "add", "-A"); _s.Git(d, "commit", "-qm", "Rename and change\n\nWhy: tidier names.");
        var head = (await Tree(d).GetHistoryAsync(HistoryScope.CurrentBranch, Main))[0];

        var details = await Tree(d).GetCommitAsync(head.Hash);
        Assert.Equal("Rename and change\n\nWhy: tidier names.", details.Body);
        Assert.Equal(["master"], details.Branches);
        Assert.Equal([new CommitFile('M', "file.txt"), new CommitFile('R', "kept.txt", "keep.txt")], details.Files.OrderBy(f => f.Path));

        var whole = await Tree(d).GetCommitDiffAsync(head.Hash);
        Assert.Contains(whole, l => l.Kind == DiffKind.Header && l.Text == "file.txt");
        Assert.Contains(whole, l => l.Kind == DiffKind.Added && l.Text == "changed");
        var one = await Tree(d).GetCommitDiffAsync(head.Hash, details.Files.Single(f => f.Path == "file.txt"));
        Assert.DoesNotContain(one, l => l.Kind == DiffKind.Header);
        Assert.Contains(one, l => l.Kind == DiffKind.Removed && l.Text == "1");
        var renamed = await Tree(d).GetCommitDiffAsync(head.Hash, details.Files.Single(f => f.Kind == 'R'));
        Assert.Equal(DiffKind.Note, Assert.Single(renamed).Kind); // only renamed: nothing to show line by line
    }
}

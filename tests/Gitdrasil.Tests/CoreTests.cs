using Gitdrasil.App;
using Gitdrasil.Core;
using Xunit;

namespace Gitdrasil.Tests;

public sealed class CoreTests : IDisposable
{
    private static readonly string[] Main = ["master", "main"];
    private readonly Sandbox _s = new();
    public void Dispose() => _s.Dispose();

    [Fact]
    public async Task Status_separates_staged_unstaged_and_untracked()
    {
        var d = _s.Clone("r");
        Assert.False((await _s.Repo(d).GetStatusAsync()).Status!.HasChanges);
        Sandbox.Write(d, "staged.txt", "x"); _s.Git(d, "add", "staged.txt");
        Sandbox.Write(d, "file.txt", "changed");
        Sandbox.Write(d, "new.txt", "x");
        var st = (await _s.Repo(d).GetStatusAsync()).Status!;
        Assert.Equal((1, 1, 1, "master"), (st.Staged, st.Unstaged, st.Untracked, st.Branch));
    }

    [Fact]
    public async Task Status_works_for_empty_repo_and_detached_head()
    {
        var e = Path.Combine(_s.Work, "empty"); Directory.CreateDirectory(e); _s.Git(e, "init", "-q", "-b", "master");
        Assert.Equal("master", (await _s.Repo(e).GetStatusAsync()).Status!.Branch);
        var d = _s.Clone("r"); _s.Git(d, "checkout", "-q", "--detach");
        var st = (await _s.Repo(d).GetStatusAsync()).Status!;
        Assert.True(st.IsDetached);
        Assert.Equal(8, st.Branch.Length);
    }

    [Fact]
    public void Scan_finds_nested_repos_up_to_the_depth()
    {
        _s.Clone("a"); _s.Clone("b", sub: "group");
        Assert.Equal(2, RepoScanner.Scan(_s.Work, 2).Count);
        Assert.Single(RepoScanner.Scan(_s.Work, 1));
    }

    [Fact]
    public async Task Branches_exclude_remote_head_and_mark_current()
    {
        var b = await _s.Repo(_s.Clone("r")).GetBranchesAsync();
        Assert.Equal(["feature/a", "master"], b.Where(x => !x.IsRemote).Select(x => x.Name));
        Assert.Equal(["origin/feature/a", "origin/feature/remote-only", "origin/master"], b.Where(x => x.IsRemote).Select(x => x.Name));
        Assert.Equal("master", b.Single(x => x.IsCurrent).Name);
    }

    [Fact]
    public async Task Checkout_of_remote_branch_creates_tracking_branch()
    {
        var d = _s.Clone("r");
        var r = await _s.Repo(d).CheckoutAsync(new Branch("origin/feature/remote-only", "feature/remote-only", true, false));
        Assert.Equal(Outcome.Success, r.Outcome);
        Assert.Equal("origin/feature/remote-only", _s.Git(d, "rev-parse", "--abbrev-ref", "@{u}"));
    }

    private string MergeRepo()
    {
        var d = _s.Clone("r");
        _s.Git(d, "config", "user.name", "t"); _s.Git(d, "config", "user.email", "t@example.invalid");
        _s.Git(d, "config", "commit.gpgsign", "false");
        return d;
    }

    private static Branch Local(string name, bool current = false) => new(name, name, false, current);

    [Fact]
    public async Task Merge_fast_forwards_makes_a_merge_commit_and_skips_when_nothing_is_new()
    {
        var d = MergeRepo();
        _s.Git(d, "checkout", "-q", "feature/a"); _s.Commit(d, "a.txt", "a"); _s.Git(d, "checkout", "-q", "master");

        var r = await _s.Repo(d).MergeAsync(Local("feature/a"));
        Assert.Equal((Outcome.Success, "Merged feature/a into master"), (r.Outcome, r.Message));
        Assert.Equal(_s.Git(d, "rev-parse", "feature/a"), _s.Git(d, "rev-parse", "HEAD")); // fast-forward
        Assert.Equal(Outcome.Skipped, (await _s.Repo(d).MergeAsync(Local("feature/a"))).Outcome);
        Assert.Equal(Outcome.Skipped, (await _s.Repo(d).MergeAsync(Local("master", current: true))).Outcome);

        _s.Push("r", "server.txt", "s"); _s.Git(d, "fetch", "-q");
        r = await _s.Repo(d).MergeAsync(new Branch("origin/master", "master", true, false));
        Assert.Equal(Outcome.Success, r.Outcome);
        Assert.Equal(3, _s.Git(d, "rev-list", "--parents", "-n1", "HEAD").Split(' ').Length); // a merge commit: two parents
        Assert.True(File.Exists(Path.Combine(d, "server.txt")) && File.Exists(Path.Combine(d, "a.txt")));
        Assert.Equal("Merge remote-tracking branch 'origin/master'", _s.Git(d, "log", "-1", "--format=%s"));
    }

    [Theory]
    [InlineData("--no-commit")]
    [InlineData("--no-ff --no-commit")]
    [InlineData("--squash")]
    public async Task A_merge_is_committed_whatever_the_branch_settings_say(string options)
    {
        var d = MergeRepo();
        _s.Git(d, "checkout", "-q", "feature/a"); _s.Commit(d, "a.txt", "a"); _s.Git(d, "checkout", "-q", "master");
        _s.Commit(d, "b.txt", "b");
        _s.Git(d, "config", "branch.master.mergeOptions", options);

        var r = await _s.Repo(d).MergeAsync(Local("feature/a"));
        Assert.Equal((Outcome.Success, "Merged feature/a into master"), (r.Outcome, r.Message));
        Assert.Equal("Merge branch 'feature/a'", _s.Git(d, "log", "-1", "--format=%s"));
        Assert.Equal(3, _s.Git(d, "rev-list", "--parents", "-n1", "HEAD").Split(' ').Length);
        Assert.Equal("", _s.Git(d, "status", "--porcelain"));
        Assert.False(File.Exists(Path.Combine(d, ".git", "MERGE_HEAD")));
    }

    [Fact]
    public async Task Merge_takes_the_branch_even_when_a_tag_has_its_name()
    {
        var d = MergeRepo();
        _s.Git(d, "tag", "feature/a"); // on the commit master is at, so merging the tag would do nothing
        _s.Git(d, "checkout", "-q", "heads/feature/a", "--"); _s.Git(d, "checkout", "-q", "-B", "feature/a");
        _s.Commit(d, "a.txt", "a"); _s.Git(d, "checkout", "-q", "master");
        Assert.Equal(Outcome.Success, (await _s.Repo(d).MergeAsync(Local("feature/a"))).Outcome);
        Assert.True(File.Exists(Path.Combine(d, "a.txt")));
    }

    [Fact]
    public async Task A_conflicting_merge_is_undone_and_a_detached_head_is_skipped()
    {
        var d = MergeRepo();
        _s.Git(d, "checkout", "-q", "feature/a"); _s.Commit(d, "file.txt", "theirs"); _s.Git(d, "checkout", "-q", "master");
        _s.Commit(d, "file.txt", "mine");
        var before = _s.Git(d, "rev-parse", "HEAD");

        var r = await _s.Repo(d).MergeAsync(Local("feature/a"));
        Assert.Equal((Outcome.Failed, "Merging feature/a conflicts in file.txt; the merge was undone"), (r.Outcome, r.Message));
        Assert.Equal(before, _s.Git(d, "rev-parse", "HEAD"));
        Assert.Equal("", _s.Git(d, "status", "--porcelain"));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(d, "file.txt")));

        _s.Git(d, "checkout", "-q", "--detach");
        Assert.Equal(Outcome.Skipped, (await _s.Repo(d).MergeAsync(Local("feature/a"))).Outcome);
    }

    [Fact]
    public void A_git_failure_without_output_still_says_something()
    {
        Assert.Equal("git stopped with exit code -1073741502 (0xC0000142) and no message", new GitResult(unchecked((int)0xC0000142), "", "").Message);
        Assert.Equal("fatal: no", new GitResult(128, "out", "fatal: no\n").Message);
        Assert.Equal("out", new GitResult(1, " out ", "").Message);
        Assert.Equal("", new GitResult(0, "", "").Message);
    }

    [Fact]
    public async Task Checkout_never_discards_conflicting_local_changes()
    {
        var d = _s.Clone("r");
        _s.Commit(d, "file.txt", "2"); Sandbox.Write(d, "file.txt", "precious");
        var r = await _s.Repo(d).CheckoutAsync(new Branch("feature/a", "feature/a", false, false));
        Assert.Equal(Outcome.Failed, r.Outcome);
        Assert.Equal("precious", File.ReadAllText(Path.Combine(d, "file.txt")));
    }

    [Fact]
    public async Task Fetch_updates_behind_count_without_touching_files()
    {
        var d = _s.Clone("r"); _s.Push("r");
        Assert.Equal(Outcome.Success, (await _s.Repo(d).FetchAsync()).Outcome);
        Assert.Equal(1, (await _s.Repo(d).GetStatusAsync()).Status!.Behind);
        Assert.Equal("1", File.ReadAllText(Path.Combine(d, "file.txt")));
    }

    [Fact]
    public async Task Pull_fast_forwards()
    {
        var d = _s.Clone("r"); _s.Push("r");
        Assert.Equal(OpResult.Ok("Pulled 1 commit"), await _s.Repo(d).PullAsync());
        Assert.Equal(OpResult.Ok("Already up to date"), await _s.Repo(d).PullAsync());
    }

    [Fact]
    public async Task Pull_fails_cleanly_when_diverged()
    {
        var d = _s.Clone("r"); _s.Push("r"); _s.Commit(d, "mine.txt", "x");
        var head = _s.Git(d, "rev-parse", "HEAD");
        Assert.Equal(Outcome.Failed, (await _s.Repo(d).PullAsync()).Outcome);
        Assert.Equal(head, _s.Git(d, "rev-parse", "HEAD"));
        Assert.Equal("", _s.Git(d, "status", "--porcelain"));
    }

    [Fact]
    public async Task Pull_skips_branch_without_upstream()
    {
        var d = _s.Clone("r"); _s.Git(d, "checkout", "-qb", "local");
        Assert.Equal(OpResult.Skip("local has no upstream branch"), await _s.Repo(d).PullAsync());
    }

    [Theory]
    [InlineData("master")]
    [InlineData("main")]
    public async Task Update_main_checks_out_fetches_and_pulls(string main)
    {
        var d = _s.Clone("r", main); _s.Git(d, "checkout", "-q", "feature/a"); _s.Push("r", branch: main);
        Assert.Equal(OpResult.Ok($"On {main}. Pulled 1 commit"), await _s.Repo(d).UpdateMainAsync(Main));
        Assert.Equal("server", File.ReadAllText(Path.Combine(d, "file.txt")));
    }

    [Fact]
    public async Task Update_main_creates_the_local_branch_when_only_on_remote()
    {
        var d = _s.Clone("r"); _s.Git(d, "checkout", "-q", "feature/a"); _s.Git(d, "branch", "-qD", "master");
        Assert.Equal(Outcome.Success, (await _s.Repo(d).UpdateMainAsync(Main)).Outcome);
        Assert.Equal("master", _s.Head(d));
    }

    [Fact]
    public async Task Update_main_leaves_dirty_repo_on_its_branch()
    {
        var d = _s.Clone("r"); _s.Git(d, "checkout", "-q", "feature/a"); Sandbox.Write(d, "file.txt", "wip");
        Assert.Equal(Outcome.Skipped, (await _s.Repo(d).UpdateMainAsync(Main)).Outcome);
        Assert.Equal("feature/a", _s.Head(d));
        Assert.Equal("wip", File.ReadAllText(Path.Combine(d, "file.txt")));
    }

    [Fact]
    public async Task Update_main_does_not_abandon_detached_commits()
    {
        var d = _s.Clone("r"); _s.Git(d, "checkout", "-q", "--detach");
        _s.Commit(d, "x.txt", "x");
        Assert.Equal(Outcome.Skipped, (await _s.Repo(d).UpdateMainAsync(Main)).Outcome);
    }

    [Fact]
    public async Task Update_main_does_not_interrupt_a_merge()
    {
        var d = _s.Clone("r"); _s.Git(d, "checkout", "-q", "feature/a"); _s.Commit(d, "a.txt", "a");
        _s.Git(d, "merge", "--no-ff", "--no-commit", "-s", "ours", "--allow-unrelated-histories", _s.Git(d, "commit-tree", "HEAD^{tree}", "-m", "x"));
        var r = await _s.Repo(d).UpdateMainAsync(Main);
        Assert.Equal(OpResult.Skip("A rebase, merge or cherry-pick is in progress"), r);
    }

    [Fact]
    public async Task Cancelling_stops_git()
    {
        var d = _s.Clone("r");
        using var cts = new CancellationTokenSource(); cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _s.Repo(d).FetchAsync(ct: cts.Token));
    }

    [Fact]
    public async Task Missing_credentials_are_reported_quickly_as_sign_in_needed()
    {
        // A local server that always answers 401, with no credential helper configured for the clone.
        using var server = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        server.Start();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                using var c = await server.AcceptTcpClientAsync();
                var s = c.GetStream();
                _ = await s.ReadAsync(new byte[8192]);
                await s.WriteAsync("HTTP/1.1 401 Unauthorized\r\nWWW-Authenticate: Basic realm=\"x\"\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray());
            }
        });
        var d = _s.Clone("r");
        _s.Git(d, "config", "credential.helper", "");
        _s.Git(d, "remote", "set-url", "origin", $"http://127.0.0.1:{((System.Net.IPEndPoint)server.LocalEndpoint).Port}/org/r");
        var r = await _s.Repo(d).FetchAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(r.Outcome == Outcome.NeedsSignIn, r.Message);
    }

    [Fact]
    public void Corrupt_settings_are_backed_up()
    {
        File.WriteAllText(_s.SettingsFile, "{oops");
        var store = new SettingsStore(_s.SettingsFile);
        Assert.Empty(store.Load().Favourites);
        Assert.Equal("{oops", File.ReadAllText(_s.SettingsFile + ".bad"));
        store.Save(new Settings { Favourites = ["x"] });
        Assert.Equal(["x"], store.Load().Favourites);
    }

    [Fact]
    public void Palette_colours_only_shared_branches_distinctly_and_stably()
    {
        var p = new BranchPalette();
        var first = p.Assign(["b", "b", "c", "c", "solo"]).ToDictionary();
        Assert.Equal(2, first.Values.Distinct().Count());
        Assert.DoesNotContain("solo", first.Keys);
        Assert.Equal(first["c"], p.Assign(["a", "a", "b", "b", "c", "c"])["c"]);
    }

    // ---- purge ----

    /// <summary>A second clone of the same server, standing in for someone who deletes branches there.</summary>
    private string Other(string d)
    {
        var other = Path.Combine(Path.GetDirectoryName(_s.Work)!, "other-" + Path.GetFileName(d));
        _s.Git(d, "clone", "-q", _s.Git(d, "remote", "get-url", "origin"), other);
        return other;
    }

    private void PushNew(string d, string branch)
    {
        _s.Git(d, "checkout", "-qb", branch, "master");
        _s.Commit(d, branch.Replace('/', '-') + ".txt", branch);
        _s.Git(d, "push", "-q", "-u", "origin", branch);
        _s.Git(d, "checkout", "-q", "master");
    }

    [Fact]
    public async Task Purge_deletes_branches_whose_remote_branch_is_gone_and_keeps_unpushed_work()
    {
        var d = _s.Clone("r");
        PushNew(d, "feature/squashed");   // fully pushed, then merged and deleted on the server
        PushNew(d, "feature/unpushed");   // pushed, then more work that was never pushed; the server deletes the pushed part too
        _s.Git(d, "checkout", "-q", "feature/unpushed"); _s.Commit(d, "more.txt", "more"); _s.Git(d, "checkout", "-q", "master");
        _s.Git(d, "branch", "local-only");
        var other = Other(d);
        foreach (var b in new[] { "feature/a", "feature/squashed", "feature/unpushed" }) _s.Git(other, "push", "-q", "origin", "--delete", b);

        var r = await _s.Repo(d).PurgeAsync(Main);

        Assert.Equal(OpResult.Skip("Deleted 2: feature/a, feature/squashed\nKept 1: feature/unpushed (2 commits not on the remote)"), r);
        var left = _s.Git(d, "for-each-ref", "--format=%(refname:short)", "refs/heads").Split('\n');
        Assert.Equal(["feature/unpushed", "local-only", "master"], left);
        Assert.Equal(OpResult.Skip("Kept 1: feature/unpushed (2 commits not on the remote)"), await _s.Repo(d).PurgeAsync(Main));
    }

    [Fact]
    public async Task Purge_keeps_the_checked_out_branch_and_main_branches()
    {
        var d = _s.Clone("r");
        _s.Git(d, "checkout", "-q", "feature/a");
        var other = Other(d);
        _s.Git(other, "push", "-q", "origin", "HEAD:refs/heads/develop");
        _s.Git(other, "push", "-q", "origin", "--delete", "feature/a");
        _s.Git(d, "fetch", "-q");
        _s.Git(d, "branch", "-q", "--track", "develop", "origin/develop");
        _s.Git(other, "push", "-q", "origin", "--delete", "develop");
        Assert.Equal(OpResult.Skip("Kept 2: develop (main branch), feature/a (checked out)"), await _s.Repo(d).PurgeAsync(["develop"]));
    }

    [Fact]
    public async Task Purge_with_nothing_gone_says_so() =>
        Assert.Equal(OpResult.Ok("No branches to purge"), await _s.Repo(_s.Clone("r")).PurgeAsync(Main));
}

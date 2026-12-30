using IOPath = System.IO.Path;

namespace Gitdrasil.Core;

public sealed record RepoStatus(string Branch, bool IsDetached, string? Upstream, int Ahead, int Behind,
    int Staged, int Unstaged, int Untracked, int Conflicts)
{
    public bool HasTrackedChanges => Staged + Unstaged + Conflicts > 0;
    public bool HasChanges => HasTrackedChanges || Untracked > 0;

    /// <summary>Parses `git status --porcelain=v2 --branch`.</summary>
    public static RepoStatus Parse(string text)
    {
        string branch = "", oid = "";
        string? upstream = null;
        int ahead = 0, behind = 0, staged = 0, unstaged = 0, untracked = 0, conflicts = 0;
        foreach (var raw in text.Split('\n'))
        {
            var l = raw.TrimEnd('\r');
            if (l.StartsWith("# branch.oid ")) oid = l[13..];
            else if (l.StartsWith("# branch.head ")) branch = l[14..];
            else if (l.StartsWith("# branch.upstream ")) upstream = l[18..];
            else if (l.StartsWith("# branch.ab "))
            {
                var p = l[12..].Split(' ');
                ahead = int.Parse(p[0].TrimStart('+'));
                behind = int.Parse(p[1].TrimStart('-'));
            }
            else if (l.StartsWith("? ")) untracked++;
            else if (l.StartsWith("u ")) conflicts++;
            else if (l.Length > 3 && (l.StartsWith("1 ") || l.StartsWith("2 ")))
            {
                if (l[2] != '.') staged++;
                if (l[3] != '.') unstaged++;
            }
        }
        var detached = branch == "(detached)";
        return new RepoStatus(detached ? oid[..Math.Min(8, oid.Length)] : branch, detached, upstream,
            ahead, behind, staged, unstaged, untracked, conflicts);
    }
}

/// <param name="Name">Short name: "feature/x" for local branches, "origin/feature/x" for remote ones.</param>
/// <param name="LocalName">The name the branch has (or would have) locally.</param>
public sealed record Branch(string Name, string LocalName, bool IsRemote, bool IsCurrent);

public enum Outcome { Success, Skipped, Failed, NeedsSignIn }

public sealed record OpResult(Outcome Outcome, string Message)
{
    /// <summary>The merge stopped at conflicts and was left as it is, to be resolved or undone.</summary>
    public bool InConflict { get; init; }

    public static OpResult Ok(string m) => new(Outcome.Success, m);
    public static OpResult Skip(string m) => new(Outcome.Skipped, m);
    public static OpResult Fail(GitResult r) => new(r.IsAuthFailure ? Outcome.NeedsSignIn : Outcome.Failed, r.Message);
}

public sealed class GitRepo(string path, GitRunner git)
{
    private static readonly TimeSpan NetworkTimeout = TimeSpan.FromMinutes(5);

    public string Path { get; } = path;

    private Task<GitResult> Git(params string[] args) => git.RunAsync(Path, args);

    public async Task<(RepoStatus? Status, string Error)> GetStatusAsync()
    {
        var r = await Git("--no-optional-locks", "status", "--porcelain=v2", "--branch").ConfigureAwait(false);
        return r.Ok ? (RepoStatus.Parse(r.StdOut), "") : (null, r.Message);
    }

    public async Task<IReadOnlyList<Branch>> GetBranchesAsync()
    {
        var remotes = (await Git("remote").ConfigureAwait(false)).StdOut
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .OrderByDescending(r => r.Length).ToList(); // remote names may contain slashes; longest match wins
        var refs = await Git("for-each-ref", "--format=%(HEAD)%09%(symref)%09%(refname)", "refs/heads", "refs/remotes").ConfigureAwait(false);
        if (!refs.Ok) throw new InvalidOperationException(refs.Message);
        var list = new List<Branch>();
        foreach (var line in refs.StdOut.Split('\n'))
        {
            var p = line.TrimEnd('\r').Split('\t');
            if (p.Length != 3) continue;
            if (p[2].StartsWith("refs/heads/"))
                list.Add(new Branch(p[2][11..], p[2][11..], false, p[0] == "*"));
            else if (p[1] == "") // a symref here is origin/HEAD, not a branch
            {
                var name = p[2][13..];
                var remote = remotes.FirstOrDefault(r => name.StartsWith(r + "/"));
                if (remote != null) list.Add(new Branch(name, name[(remote.Length + 1)..], true, false));
            }
        }
        return list.OrderBy(b => b.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<OpResult> CheckoutAsync(Branch b)
    {
        // A remote branch becomes a local tracking branch, unless that local branch already exists.
        var create = b.IsRemote && !(await Git("show-ref", "--verify", "--quiet", "refs/heads/" + b.LocalName).ConfigureAwait(false)).Ok;
        var r = create
            ? await Git("checkout", "-b", b.LocalName, "--track", "refs/remotes/" + b.Name).ConfigureAwait(false)
            : await Git("checkout", b.LocalName, "--").ConfigureAwait(false);
        return r.Ok ? OpResult.Ok($"On {b.LocalName}") : OpResult.Fail(r);
    }

    /// <summary>
    /// Merges a branch into the checked-out one: a fast-forward when possible, otherwise a merge commit with git's
    /// default message. A merge that conflicts is undone, so the repository is left as it was, unless
    /// <paramref name="keepConflicts"/> is set.
    /// </summary>
    public async Task<OpResult> MergeAsync(Branch b, bool keepConflicts = false)
    {
        if (b.IsCurrent) return OpResult.Skip($"{b.Name} is the current branch");
        var head = await Git("symbolic-ref", "-q", "--short", "HEAD").ConfigureAwait(false);
        if (!head.Ok) return OpResult.Skip("Not on a branch: check out the branch to merge into first");
        var current = head.StdOut.Trim();
        async Task<string> Head() => (await Git("rev-parse", "HEAD").ConfigureAwait(false)).StdOut.Trim();
        var before = await Head();
        // The name as given ends up in the merge message, so the short one, unless it means something else (a tag, say).
        var full = (b.IsRemote ? "refs/remotes/" : "refs/heads/") + b.Name;
        var meant = await Git("rev-parse", "--verify", "--quiet", "--symbolic-full-name", b.Name).ConfigureAwait(false);
        // --commit and --no-squash: the branch's mergeOptions setting may say otherwise, and would leave the merge uncommitted.
        var r = await Git("merge", "--no-edit", "--commit", "--no-squash", meant.StdOut.Trim() == full ? b.Name : full).ConfigureAwait(false);
        if (r.Ok)
            return await Head() == before // compared, not read from git's output, which may be translated
                ? OpResult.Skip($"{current} already has everything in {b.Name}")
                : OpResult.Ok($"Merged {b.Name} into {current}");
        var conflicts = (await Git("diff", "--name-only", "--diff-filter=U", "-z").ConfigureAwait(false)).StdOut
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);
        if (conflicts.Length == 0) return OpResult.Fail(r); // refused before starting, e.g. changes in the way
        var files = conflicts.Length <= 3 ? string.Join(", ", conflicts) : $"{conflicts.Length} files";
        var what = $"Merging {b.Name} conflicts in {files}";
        if (keepConflicts) return new OpResult(Outcome.Skipped, what) { InConflict = true };
        var undo = await AbortMergeAsync().ConfigureAwait(false);
        return new OpResult(Outcome.Failed, undo.Outcome == Outcome.Success ? $"{what}; the merge was undone"
            : $"{what}, and undoing the merge did not work:\n{undo.Message}");
    }

    /// <summary>Undoes a merge that is not committed yet.</summary>
    public async Task<OpResult> AbortMergeAsync()
    {
        var r = await Git("merge", "--abort").ConfigureAwait(false);
        return r.Ok ? OpResult.Ok("The merge was undone") : OpResult.Fail(r);
    }

    /// <summary>
    /// The branch's web page: a remote branch on its own remote, a local branch where it is pushed (its upstream).
    /// Otherwise null, with the reason.
    /// </summary>
    public async Task<(string? Url, string? Problem)> GetBranchWebUrlAsync(Branch b)
    {
        string remote, name;
        if (b.IsRemote)
            (remote, name) = (b.Name[..^(b.LocalName.Length + 1)], b.LocalName);
        else
        {
            var up = await Git("for-each-ref", "--format=%(upstream:remotename)%09%(upstream:remoteref)", "refs/heads/" + b.Name).ConfigureAwait(false);
            var p = up.StdOut.Trim().Split('\t');
            if (p is not [var r, var head] || r == "" || !head.StartsWith("refs/heads/"))
                return (null, $"{b.Name} is not on a remote yet: push it first");
            (remote, name) = (r, head[11..]);
        }
        var url = await Git("remote", "get-url", remote).ConfigureAwait(false);
        if (!url.Ok) return (null, url.Message);
        return BranchLinks.For(url.StdOut.Trim(), name) is { } page ? (page, null)
            : (null, $"No web page is known for {remote} ({RemoteInfo.FromUrl(url.StdOut.Trim()).Title})");
    }

    /// <summary>
    /// The page for the repository as it is now: the current branch's page where it is pushed, otherwise the repository's
    /// home page on its remote (origin, or the only one).
    /// </summary>
    public async Task<(string? Url, string? Problem)> GetRepoWebUrlAsync()
    {
        var head = await Git("symbolic-ref", "-q", "--short", "HEAD").ConfigureAwait(false);
        if (head.Ok && head.StdOut.Trim() is { Length: > 0 } name
            && await GetBranchWebUrlAsync(new Branch(name, name, false, true)).ConfigureAwait(false) is ({ } page, _))
            return (page, null);
        var url = await GetRemoteUrlAsync().ConfigureAwait(false);
        if (url == "") return (null, "This repository has no remote");
        return BranchLinks.Home(url) is { } home ? (home, null) : (null, $"No web page is known for {RemoteInfo.FromUrl(url).Title}");
    }

    /// <summary>Creates a branch at the current commit and switches to it. Uncommitted changes come along.</summary>
    public async Task<OpResult> CreateBranchAsync(string name)
    {
        // Case is ignored because Windows and macOS cannot hold two branches that differ only in case.
        var existing = (await GetBranchesAsync().ConfigureAwait(false))
            .FirstOrDefault(b => b.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (existing != null) return new OpResult(Outcome.Failed, $"{existing.Name} already exists");
        var r = await Git("checkout", "--no-track", "-b", name).ConfigureAwait(false);
        return r.Ok ? OpResult.Ok($"Created {name}") : OpResult.Fail(r);
    }

    /// <summary>URL of origin, or of the only other remote. Empty when there is none.</summary>
    public async Task<string> GetRemoteUrlAsync()
    {
        var r = await Git("remote", "get-url", "origin").ConfigureAwait(false);
        if (r.Ok) return r.StdOut.Trim();
        var remotes = (await Git("remote").ConfigureAwait(false)).StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return remotes.Length == 1 ? (await Git("remote", "get-url", remotes[0]).ConfigureAwait(false)).StdOut.Trim() : "";
    }

    /// <summary>Asks git's credential helper for a saved sign-in, without ever showing a window.</summary>
    public async Task<(string User, string Password)?> GetCredentialAsync(string query, CancellationToken ct)
    {
        var r = await git.RunAsync(Path, ["credential", "fill"], timeout: TimeSpan.FromSeconds(30), ct: ct, input: query).ConfigureAwait(false);
        if (!r.Ok) return null;
        string Field(string k) => r.StdOut.Split('\n').FirstOrDefault(l => l.StartsWith(k + "="))?[(k.Length + 1)..].TrimEnd('\r') ?? "";
        return Field("password") is { Length: > 0 } p ? (Field("username"), p) : null;
    }

    /// <summary>Null when the name is a valid branch name, otherwise what is wrong with it.</summary>
    public static async Task<string?> CheckBranchNameAsync(GitRunner git, string dir, string name)
    {
        if (name == "") return "Enter a name";
        if (name.StartsWith('-') || name == "HEAD") return "This name is not allowed";
        var r = await git.RunAsync(dir, ["check-ref-format", "refs/heads/" + name]).ConfigureAwait(false);
        return r.Ok ? null : r.ExitCode == 1 ? "Branch names cannot contain spaces, .., ~ ^ : ? * [ \\ or end with / or .lock" : r.Message;
    }

    public async Task<OpResult> FetchAsync(bool interactive = false, CancellationToken ct = default)
    {
        var r = await Fetch(interactive, ct, "--all").ConfigureAwait(false);
        return r.Ok ? OpResult.Ok("Fetched") : OpResult.Fail(r);
    }

    /// <summary>
    /// Fetch followed by a fast-forward. A diverged branch fails instead of getting a merge commit or
    /// conflicts. Split in two so that cancelling never kills git while it writes to the working tree.
    /// </summary>
    public async Task<OpResult> PullAsync(bool interactive = false, CancellationToken ct = default)
    {
        var (status, error) = await GetStatusAsync().ConfigureAwait(false);
        if (status == null) return new OpResult(Outcome.Failed, error);
        if (status.IsDetached) return OpResult.Skip("Detached HEAD, nothing to pull");
        if (status.Upstream == null) return OpResult.Skip($"{status.Branch} has no upstream branch");

        var fetch = await Fetch(interactive, ct).ConfigureAwait(false);
        return fetch.Ok ? await FastForwardAsync(ct).ConfigureAwait(false) : OpResult.Fail(fetch);
    }

    /// <summary>Checkout main branch, fetch, pull. Leaves the repository alone whenever work could be disturbed.</summary>
    public async Task<OpResult> UpdateMainAsync(IReadOnlyList<string> mainNames, bool interactive = false, CancellationToken ct = default)
    {
        var (status, error) = await GetStatusAsync().ConfigureAwait(false);
        if (status == null) return new OpResult(Outcome.Failed, error);

        var target = await FindMainAsync(mainNames).ConfigureAwait(false);
        if (target == null) return OpResult.Skip($"No branch named {string.Join(" or ", mainNames)}");

        if (status.IsDetached || status.Branch != target.LocalName)
        {
            if (status.HasTrackedChanges) return OpResult.Skip($"Uncommitted changes on {status.Branch}, not switching");
            foreach (var marker in new[] { "rebase-merge", "rebase-apply", "MERGE_HEAD", "CHERRY_PICK_HEAD", "REVERT_HEAD" })
            {
                var p = (await Git("rev-parse", "--git-path", marker).ConfigureAwait(false)).StdOut.Trim();
                if (IOPath.Exists(IOPath.Combine(Path, p)))
                    return OpResult.Skip("A rebase, merge or cherry-pick is in progress");
            }
            if (status.IsDetached)
            {
                var refs = await Git("for-each-ref", "--count=1", "--contains", "HEAD").ConfigureAwait(false);
                if (!refs.Ok || refs.StdOut.Trim() == "") return OpResult.Skip("Detached HEAD has commits on no branch, not switching");
            }
            ct.ThrowIfCancellationRequested();
            var co = await CheckoutAsync(target).ConfigureAwait(false);
            if (co.Outcome != Outcome.Success) return co;
        }

        var fetch = await FetchAsync(interactive, ct).ConfigureAwait(false);
        if (fetch.Outcome != Outcome.Success) return fetch;
        var (now, err) = await GetStatusAsync().ConfigureAwait(false);
        if (now == null) return new OpResult(Outcome.Failed, err);
        if (now.Upstream == null) return OpResult.Skip($"{target.LocalName} has no upstream branch");
        var pull = await FastForwardAsync(ct).ConfigureAwait(false);
        return pull.Outcome == Outcome.Success ? OpResult.Ok($"On {target.LocalName}. {pull.Message}") : pull;
    }

    /// <summary>
    /// Fetches with prune, then deletes local branches whose remote branch is gone. Never loses work: a branch is
    /// deleted only when all its commits are on a remote branch, or were on its own remote branch before the prune
    /// (it was fully pushed, then merged and deleted, e.g. by a squash merge). The checked-out branch and main
    /// branches are kept.
    /// </summary>
    public async Task<OpResult> PurgeAsync(IReadOnlyList<string> mainNames, bool interactive = false, CancellationToken ct = default)
    {
        // What was fully pushed, while the remote-tracking branches still exist.
        var pushed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, upstream, _) in await TrackingBranchesAsync().ConfigureAwait(false))
            if (upstream.StartsWith("refs/remotes/")
                && (await Git("merge-base", "--is-ancestor", "refs/heads/" + name, upstream).ConfigureAwait(false)).Ok)
                pushed.Add(name);

        var fetch = await Fetch(interactive, ct, "--all", "--prune").ConfigureAwait(false);
        if (!fetch.Ok) return OpResult.Fail(fetch);

        var current = (await Git("symbolic-ref", "--quiet", "--short", "HEAD").ConfigureAwait(false)).StdOut.Trim();
        var deleted = new List<string>();
        var kept = new List<string>();
        foreach (var (name, _, track) in await TrackingBranchesAsync().ConfigureAwait(false))
        {
            if (track != "[gone]") continue;
            if (name == current) { kept.Add($"{name} (checked out)"); continue; }
            if (mainNames.Contains(name)) { kept.Add($"{name} (main branch)"); continue; }
            if (!pushed.Contains(name))
            {
                var only = (await Git("rev-list", "--count", "refs/heads/" + name, "--not", "--remotes").ConfigureAwait(false)).StdOut.Trim();
                if (only != "0")
                {
                    kept.Add($"{name} ({only} commit{(only == "1" ? "" : "s")} not on the remote)");
                    continue;
                }
            }
            ct.ThrowIfCancellationRequested();
            var d = await Git("branch", "-D", name).ConfigureAwait(false);
            if (d.Ok) deleted.Add(name); else kept.Add($"{name} ({d.Message.Trim()})");
        }

        var message = string.Join("\n", new[]
        {
            deleted.Count > 0 ? $"Deleted {deleted.Count}: {string.Join(", ", deleted)}" : "",
            kept.Count > 0 ? $"Kept {kept.Count}: {string.Join(", ", kept)}" : "",
        }.Where(s => s != ""));
        return kept.Count > 0 ? OpResult.Skip(message)
            : deleted.Count > 0 ? OpResult.Ok(message)
            : OpResult.Ok("No branches to purge");
    }

    /// <summary>Local branches with an upstream: name, upstream ref, and "[gone]" when the remote branch no longer exists.</summary>
    private async Task<List<(string Name, string Upstream, string Track)>> TrackingBranchesAsync()
    {
        var r = await Git("for-each-ref", "--format=%(refname)%09%(upstream)%09%(upstream:track)", "refs/heads").ConfigureAwait(false);
        if (!r.Ok) throw new InvalidOperationException(r.Message);
        return [.. r.StdOut.Split('\n').Select(l => l.TrimEnd('\r').Split('\t'))
            .Where(p => p.Length == 3 && p[1] != "" && p[0].StartsWith("refs/heads/"))
            .Select(p => (p[0][11..], p[1], p[2]))];
    }

    /// <summary>Identifies the account a sign-in is for (host plus organisation), so one prompt covers many repos.</summary>
    public async Task<string> GetSignInKeyAsync()
    {
        var url = (await Git("remote", "get-url", "origin").ConfigureAwait(false)).StdOut.Trim();
        return Uri.TryCreate(url, UriKind.Absolute, out var u)
            ? u.Host + "/" + u.AbsolutePath.Trim('/').Split('/')[0]
            : Path;
    }

    private async Task<OpResult> FastForwardAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var before = await Git("rev-parse", "HEAD").ConfigureAwait(false);
        var merge = await Git("merge", "--ff-only", "@{upstream}").ConfigureAwait(false);
        if (!merge.Ok) return OpResult.Fail(merge);
        var after = await Git("rev-parse", "HEAD").ConfigureAwait(false);
        if (before.StdOut == after.StdOut) return OpResult.Ok("Already up to date");
        var n = (await Git("rev-list", "--count", $"{before.StdOut.Trim()}..HEAD").ConfigureAwait(false)).StdOut.Trim();
        return OpResult.Ok($"Pulled {n} commit{(n == "1" ? "" : "s")}");
    }

    private async Task<Branch?> FindMainAsync(IReadOnlyList<string> names)
    {
        var all = await GetBranchesAsync().ConfigureAwait(false);
        foreach (var n in names)
        {
            var b = all.FirstOrDefault(b => !b.IsRemote && b.Name == n)
                ?? all.FirstOrDefault(b => b.Name == "origin/" + n)
                ?? all.FirstOrDefault(b => b.IsRemote && b.LocalName == n);
            if (b != null) return b;
        }
        return null;
    }

    // Auto-gc is off because its background process would keep the output pipes open.
    private Task<GitResult> Fetch(bool interactive, CancellationToken ct, params string[] extra) =>
        git.RunAsync(Path, ["-c", "gc.auto=0", "-c", "maintenance.auto=false", "fetch", .. extra], interactive, NetworkTimeout, ct);
}

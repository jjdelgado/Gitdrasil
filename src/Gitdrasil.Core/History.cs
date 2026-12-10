namespace Gitdrasil.Core;

/// <summary>Whose commits the history shows.</summary>
public enum HistoryScope { CurrentBranch, MainBranch, AllBranches }

/// <summary>One commit of the history.</summary>
/// <param name="Branch">With all branches: the branch it is shown under (see <see cref="WorkingTree.GetHistoryAsync"/>).</param>
/// <param name="IsTip">The commit is that branch's latest.</param>
public sealed record Commit(string Hash, string ShortHash, string Author, DateTimeOffset When, string Subject,
    IReadOnlyList<string> Tags, string Branch = "", bool IsTip = false)
{
    /// <summary>Parses `git log --format=%H%x1f%h%x1f%an%x1f%at%x1f%s%x1f%D`.</summary>
    public static List<Commit> Parse(string text)
    {
        var list = new List<Commit>();
        foreach (var line in text.Split('\n'))
        {
            var p = line.TrimEnd('\r').Split('\x1f');
            if (p.Length != 6 || p[0].Length < 7) continue;
            var when = long.TryParse(p[3], out var t) ? DateTimeOffset.FromUnixTimeSeconds(t) : DateTimeOffset.MinValue;
            var tags = p[5].Split(", ", StringSplitOptions.RemoveEmptyEntries)
                .Where(d => d.StartsWith("tag: ")).Select(d => d[5..]).ToList();
            list.Add(new Commit(p[0], p[1], p[2], when, p[4], tags));
        }
        return list;
    }
}

/// <summary>A file changed by a commit. <see cref="Kind"/> is git's letter: A, M, D, R (renamed), C (copied) or T.</summary>
public sealed record CommitFile(char Kind, string Path, string? OldPath = null)
{
    /// <summary>Parses `git show --name-status --format=`: "M\tpath", or "R100\told\tnew".</summary>
    public static List<CommitFile> Parse(string text)
    {
        var list = new List<CommitFile>();
        foreach (var line in text.Split('\n'))
        {
            var p = line.TrimEnd('\r').Split('\t');
            if (p.Length < 2 || p[0] == "") continue;
            list.Add(p.Length >= 3 ? new CommitFile(p[0][0], p[2], p[1]) : new CommitFile(p[0][0], p[1]));
        }
        return list;
    }
}

/// <summary>A commit's full details, read when it is opened.</summary>
public sealed record CommitDetails(string Body, IReadOnlyList<string> Branches, IReadOnlyList<CommitFile> Files);

public sealed partial class WorkingTree
{
    public const int HistoryLimit = 500;

    /// <summary>
    /// The latest commits, newest first. With all branches, each commit gets one branch: the main branch when it is on it,
    /// otherwise the checked-out branch, otherwise the first other branch by name (local before remote).
    /// </summary>
    public async Task<List<Commit>> GetHistoryAsync(HistoryScope scope, IReadOnlyList<string> mainNames, int limit = HistoryLimit)
    {
        var refs = await GetBranchRefsAsync().ConfigureAwait(false);
        var main = FindMain(refs, mainNames);
        string[] from = scope switch
        {
            HistoryScope.CurrentBranch => ["HEAD"],
            HistoryScope.MainBranch => main == null ? [] : [main.Value.Ref],
            _ => ["--branches", "--remotes"],
        };
        if (from.Length == 0) return [];
        if (scope == HistoryScope.CurrentBranch && !(await Git("rev-parse", "--verify", "-q", "HEAD").ConfigureAwait(false)).Ok)
            return []; // no commit yet
        var r = await Git(["log", "--date-order", $"-n{limit}", "--format=%H%x1f%h%x1f%an%x1f%at%x1f%s%x1f%D", .. from, "--"]).ConfigureAwait(false);
        if (!r.Ok) throw new InvalidOperationException(r.Message);
        var commits = Commit.Parse(r.StdOut);
        if (scope != HistoryScope.AllBranches || commits.Count == 0) return commits;

        // Every branch, in the order they claim commits; the first to reach a commit names it.
        var current = (await Git("symbolic-ref", "-q", "HEAD").ConfigureAwait(false)).StdOut.Trim();
        var order = refs.OrderBy(x => main != null && x.Ref == main.Value.Ref ? 0
                : main != null && x.Short.EndsWith("/" + main.Value.Name) && x.Ref.StartsWith("refs/remotes/") ? 1
                : x.Ref == current ? 2 : x.Ref.StartsWith("refs/heads/") ? 3 : 4)
            .ThenBy(x => x.Short, StringComparer.OrdinalIgnoreCase).ToList();
        var graph = await Git(["rev-list", "--parents", "--branches", "--remotes", "--"]).ConfigureAwait(false);
        if (!graph.Ok) return commits;
        var parents = new Dictionary<string, string[]>();
        foreach (var line in graph.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var p = line.Trim().Split(' ');
            parents[p[0]] = p[1..];
        }
        var owner = new Dictionary<string, string>();
        foreach (var b in order)
        {
            // Ancestors of a commit already named were named by the same, earlier branch: no need to walk on.
            var stack = new Stack<string>([b.Commit]);
            while (stack.Count > 0)
            {
                var c = stack.Pop();
                if (!owner.TryAdd(c, b.Short)) continue;
                foreach (var parent in parents.GetValueOrDefault(c, [])) stack.Push(parent);
            }
        }
        var tips = order.GroupBy(b => b.Commit).ToDictionary(g => g.Key, g => g.Select(b => b.Short).ToHashSet());
        return [.. commits.Select(c => owner.TryGetValue(c.Hash, out var name)
            ? c with { Branch = name, IsTip = tips.TryGetValue(c.Hash, out var t) && t.Contains(name) } : c)];
    }

    /// <summary>The commit's whole message, the branches that contain it, and its files (against its first parent).</summary>
    public async Task<CommitDetails> GetCommitAsync(string hash)
    {
        var body = await Git("show", "-s", "--format=%B", hash).ConfigureAwait(false);
        if (!body.Ok) throw new InvalidOperationException(body.Message);
        var branches = await Git("branch", "-a", "--format=%(refname:short)", "--contains", hash).ConfigureAwait(false);
        var files = await Git("show", "--format=", "--name-status", "-M", "--diff-merges=first-parent", hash).ConfigureAwait(false);
        return new CommitDetails(body.StdOut.Trim().ReplaceLineEndings("\n"),
            [.. branches.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(b => !b.EndsWith("/HEAD") && !b.StartsWith('('))],
            files.Ok ? CommitFile.Parse(files.StdOut) : []);
    }

    /// <summary>The commit's changes: all files, each headed by its name, or just one file.</summary>
    public async Task<List<DiffLine>> GetCommitDiffAsync(string hash, CommitFile? file = null)
    {
        string[] paths = file == null ? [] : file.OldPath is { } old ? ["--", old, file.Path] : ["--", file.Path];
        var r = await Git(["show", "--no-color", "--no-ext-diff", "-M", "--diff-merges=first-parent", "--format=", hash, .. paths]).ConfigureAwait(false);
        if (!r.Ok) return [new(DiffKind.Note, r.Message)];
        var lines = DiffLine.Parse(r.StdOut, fileNames: file == null);
        return lines.Count > 0 ? lines
            : [new(DiffKind.Note, file == null ? "No changes in the content (an empty or merge commit)" : "No changes in the content (binary, or only renamed)")];
    }

    private readonly record struct BranchRef(string Ref, string Short, string Commit, string Name);

    /// <summary>Local and remote branches, without origin/HEAD.</summary>
    private async Task<List<BranchRef>> GetBranchRefsAsync()
    {
        var r = await Git("for-each-ref", "--format=%(refname)%09%(refname:short)%09%(objectname)%09%(symref)", "refs/heads", "refs/remotes").ConfigureAwait(false);
        if (!r.Ok) throw new InvalidOperationException(r.Message);
        var remotes = (await Git("remote").ConfigureAwait(false)).StdOut
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).OrderByDescending(x => x.Length).ToList();
        var list = new List<BranchRef>();
        foreach (var line in r.StdOut.Split('\n'))
        {
            var p = line.TrimEnd('\r').Split('\t');
            if (p.Length != 4 || p[3] != "") continue;
            var name = p[0].StartsWith("refs/heads/") ? p[0][11..]
                : remotes.FirstOrDefault(x => p[1].StartsWith(x + "/")) is { } remote ? p[1][(remote.Length + 1)..] : p[1];
            list.Add(new BranchRef(p[0], p[1], p[2], name));
        }
        return list;
    }

    /// <summary>The first main branch name that exists: locally, else on origin, else on any remote.</summary>
    private static BranchRef? FindMain(List<BranchRef> refs, IReadOnlyList<string> names)
    {
        foreach (var n in names)
        {
            var b = refs.FirstOrDefault(x => x.Ref == "refs/heads/" + n);
            if (b.Ref == null) b = refs.FirstOrDefault(x => x.Ref == "refs/remotes/origin/" + n);
            if (b.Ref == null) b = refs.FirstOrDefault(x => x.Ref.StartsWith("refs/remotes/") && x.Name == n);
            if (b.Ref != null) return b;
        }
        return null;
    }

    /// <summary>The main branch's short name as the history scope list shows it, or null when there is none.</summary>
    public async Task<string?> GetMainBranchNameAsync(IReadOnlyList<string> mainNames) =>
        FindMain(await GetBranchRefsAsync().ConfigureAwait(false), mainNames)?.Short;
}

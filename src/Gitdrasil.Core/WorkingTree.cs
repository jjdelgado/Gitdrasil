using System.Text;
using IOPath = System.IO.Path;

namespace Gitdrasil.Core;

public enum ChangeKind { Ordinary, Renamed, Conflict, Untracked }

/// <summary>One file in `git status`. X is the staged state, Y the working tree state ('.' for unchanged).</summary>
/// <param name="Path">Relative to the repository, with forward slashes.</param>
/// <param name="OldPath">The name before a rename or copy.</param>
public sealed record FileChange(string Path, string? OldPath, char X, char Y, ChangeKind Kind)
{
    public bool IsStaged => Kind is ChangeKind.Ordinary or ChangeKind.Renamed && X != '.';
    public bool IsUnstaged => Kind is ChangeKind.Conflict or ChangeKind.Untracked || Y != '.';
    public bool IsTracked => Kind != ChangeKind.Untracked;
    /// <summary>A conflict between two versions of the content, rather than one with a deleted or renamed file.</summary>
    public bool HasBothSides => Kind == ChangeKind.Conflict && (X, Y) is ('U', 'U') or ('A', 'A');

    /// <summary>Letter and description for one of the two lists.</summary>
    public (string Letter, string Text) Describe(bool staged)
    {
        if (Kind == ChangeKind.Untracked) return ("U", "Untracked");
        if (Kind == ChangeKind.Conflict) return ("!", "Conflict");
        return (staged ? X : Y) switch
        {
            'M' => ("M", "Modified"),
            'A' => ("A", "Added"),
            'D' => ("D", "Deleted"),
            'R' => ("R", $"Renamed from {OldPath}"),
            'C' => ("C", $"Copied from {OldPath}"),
            'T' => ("T", "Type changed"),
            var c => (c.ToString(), "Changed"),
        };
    }

    /// <summary>Parses `git status --porcelain=v2 -z`.</summary>
    public static List<FileChange> Parse(string text)
    {
        var list = new List<FileChange>();
        var parts = text.Split('\0');
        for (var i = 0; i < parts.Length; i++)
        {
            var e = parts[i];
            if (e.Length < 2) continue;
            switch (e[0])
            {
                case '1' when e.Split(' ', 9) is { Length: 9 } p:
                    list.Add(new(p[8], null, p[1][0], p[1][1], ChangeKind.Ordinary));
                    break;
                case '2' when e.Split(' ', 10) is { Length: 10 } p:
                    list.Add(new(p[9], i + 1 < parts.Length ? parts[++i] : null, p[1][0], p[1][1], ChangeKind.Renamed));
                    break;
                case 'u' when e.Split(' ', 11) is { Length: 11 } p:
                    list.Add(new(p[10], null, p[1][0], p[1][1], ChangeKind.Conflict));
                    break;
                case '?':
                    list.Add(new(e[2..], null, '.', '?', ChangeKind.Untracked));
                    break;
            }
        }
        return list;
    }
}

public enum DiffKind { Context, Added, Removed, Hunk, Header, Note }

/// <param name="Chunk">On a chunk's header line, the chunk itself when it can be staged or reverted on its own.</param>
public sealed record DiffLine(DiffKind Kind, string Text, int? Old = null, int? New = null, DiffChunk? Chunk = null)
{
    public const int MaxLines = 5000;

    /// <summary>
    /// Parses unified diff output, numbering the lines on both sides. With several files, each starts with
    /// a header line naming it.
    /// </summary>
    public static List<DiffLine> Parse(string diff, bool fileNames = false)
    {
        var list = new List<DiffLine>();
        int o = 0, n = 0;
        var inHunk = false;
        foreach (var raw in diff.Split('\n'))
        {
            var l = raw.TrimEnd('\r');
            if (list.Count >= MaxLines) { list.Add(new(DiffKind.Note, "… the rest is not shown")); break; }
            if (l.StartsWith("@@"))
            {
                inHunk = true;
                var m = System.Text.RegularExpressions.Regex.Match(l, @"^@@ -(\d+)(?:,\d+)? \+(\d+)");
                if (m.Success) (o, n) = (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value));
                list.Add(new(DiffKind.Hunk, l));
            }
            else if (!inHunk)
            {
                if (l.StartsWith("Binary files")) list.Add(new(DiffKind.Note, "Binary file, no text to show"));
                // diff --git, index, ---/+++ and mode lines say nothing the file list does not.
                else if (l.StartsWith("old mode") || l.StartsWith("new mode")) list.Add(new(DiffKind.Header, l));
            }
            else if (l.StartsWith('+')) list.Add(new(DiffKind.Added, l[1..], null, n++));
            else if (l.StartsWith('-')) list.Add(new(DiffKind.Removed, l[1..], o++));
            else if (l.StartsWith(' ')) list.Add(new(DiffKind.Context, l[1..], o++, n++));
            else if (l.StartsWith('\\')) list.Add(new(DiffKind.Note, l.TrimStart('\\', ' ')));
            else if (l.StartsWith("diff --git")) inHunk = false;
            if (fileNames && l.StartsWith("diff --git ")) list.Add(new(DiffKind.Header, FileName(l["diff --git ".Length..])));
        }
        return list;
    }

    /// <summary>The new name from "a/old b/new"; names may contain spaces, so equal halves are tried first.</summary>
    private static string FileName(string ab)
    {
        var half = (ab.Length - 1) / 2;
        if (ab.Length % 2 == 1 && ab.StartsWith("a/") && ab[half] == ' ' && ab[(half + 1)..] == "b/" + ab[2..half]) return ab[2..half];
        var b = ab.LastIndexOf(" b/", StringComparison.Ordinal);
        return b >= 0 ? ab[(b + 3)..] : ab;
    }
}

/// <param name="PushedTo">Remote branches that already have the commit.</param>
public sealed record LastCommit(string Message, IReadOnlyList<string> PushedTo)
{
    public bool IsPushed => PushedTo.Count > 0;
}

/// <summary>Staging, discarding, committing and pushing in one repository.</summary>
public sealed partial class WorkingTree(string path, GitRunner git)
{
    private static readonly TimeSpan NetworkTimeout = TimeSpan.FromMinutes(5);
    public string Path { get; } = path;

    private Task<GitResult> Git(params string[] args) => git.RunAsync(Path, ["-c", "core.quotepath=false", .. args]);
    private Task<GitResult> GitWithInput(string input, params string[] args) => git.RunAsync(Path, args, input: input);
    private Task<GitResult> GitOnNetwork(bool interactive, CancellationToken ct, params string[] args) =>
        git.RunAsync(Path, ["-c", "gc.auto=0", .. args], interactive, NetworkTimeout, ct);

    public async Task<(List<FileChange>? Files, string Error)> GetChangesAsync()
    {
        var r = await Git("--no-optional-locks", "status", "--porcelain=v2", "-z", "--untracked-files=all").ConfigureAwait(false);
        return r.Ok ? (FileChange.Parse(r.StdOut), "") : (null, r.Message);
    }

    /// <summary>The diff of one file: what is staged, or what is not.</summary>
    public async Task<List<DiffLine>> GetDiffAsync(FileChange f, bool staged)
    {
        GitResult r;
        if (f.Kind == ChangeKind.Untracked)
        {
            var full = IOPath.Combine(Path, f.Path);
            if (Directory.Exists(full)) return [new(DiffKind.Note, "Folder (a nested repository or submodule)")];
            // Exit code 1 means there are differences.
            r = await Git("diff", "--no-color", "--no-ext-diff", "--no-index", "--", "/dev/null", f.Path).ConfigureAwait(false);
            if (r.ExitCode is not (0 or 1)) return [new(DiffKind.Note, r.Message)];
        }
        else
        {
            r = await DiffAsync(f, staged).ConfigureAwait(false);
            if (!r.Ok) return [new(DiffKind.Note, r.Message)];
        }
        var lines = DiffLine.Parse(r.StdOut);
        if (f.Kind is ChangeKind.Ordinary or ChangeKind.Renamed)
        {
            // A chunk cut off by the line limit gets no actions: nobody should act on what they cannot see.
            var chunks = DiffChunk.Parse(r.StdOut);
            var heads = Enumerable.Range(0, lines.Count).Where(i => lines[i].Kind == DiffKind.Hunk).ToList();
            var shown = lines.Count > DiffLine.MaxLines ? heads.Count - 1 : heads.Count;
            if (chunks.Count >= heads.Count)
                for (var i = 0; i < shown; i++) lines[heads[i]] = lines[heads[i]] with { Chunk = chunks[i] };
        }
        return lines.Count > 0 ? lines
            : f.Kind == ChangeKind.Conflict ? [new(DiffKind.Note, ConflictNote(f))]
            : [new(DiffKind.Note, f.X == 'R' && staged ? "Renamed without changes" : "No changes in the content")];
    }

    public async Task<OpResult> StageAsync(IReadOnlyCollection<FileChange> files)
    {
        if (files.Count == 0) return OpResult.Ok("");
        var r = await Git(["add", "-A", "--", .. files.Select(f => f.Path)]).ConfigureAwait(false);
        return r.Ok ? OpResult.Ok($"Staged {Count(files)}") : OpResult.Fail(r);
    }

    public async Task<OpResult> UnstageAsync(IReadOnlyCollection<FileChange> files)
    {
        if (files.Count == 0) return OpResult.Ok("");
        var paths = files.SelectMany(f => f.OldPath != null ? new[] { f.OldPath, f.Path } : [f.Path]).Distinct().ToList();
        var r = await HasHeadAsync().ConfigureAwait(false)
            ? await Git(["restore", "--staged", "--", .. paths]).ConfigureAwait(false)
            : await Git(["rm", "-q", "-r", "--cached", "--", .. paths]).ConfigureAwait(false); // nothing committed yet
        return r.Ok ? OpResult.Ok($"Unstaged {Count(files)}") : OpResult.Fail(r);
    }

    /// <summary>
    /// Throws away changes. From the unstaged list: what is not staged (an untracked file is deleted).
    /// From the staged list: everything, staged or not, back to the last commit.
    /// </summary>
    public async Task<OpResult> DiscardAsync(IReadOnlyCollection<FileChange> files, bool staged)
    {
        foreach (var f in files)
        {
            if (f.Kind == ChangeKind.Conflict) return new(Outcome.Failed, $"{f.Path} has a conflict; resolve it first");
            GitResult? r = null;
            if (f.Kind == ChangeKind.Untracked) DeleteFile(f.Path);
            else if (!staged) r = await Git("restore", "--worktree", "--", f.Path).ConfigureAwait(false);
            else
            {
                if (f.OldPath != null) r = await Git("restore", "--source=HEAD", "--staged", "--worktree", "--", f.OldPath).ConfigureAwait(false);
                if (r is null or { Ok: true })
                    r = await InHeadAsync(f.Path).ConfigureAwait(false)
                        ? await Git("restore", "--source=HEAD", "--staged", "--worktree", "--", f.Path).ConfigureAwait(false)
                        : await Git("rm", "-q", "-f", "--", f.Path).ConfigureAwait(false); // new file: gone from both
            }
            if (r is { Ok: false }) return OpResult.Fail(r);
        }
        return OpResult.Ok($"Discarded {Count(files)}");
    }

    /// <summary>Deletes the files; a tracked file's deletion is staged.</summary>
    public async Task<OpResult> DeleteAsync(IReadOnlyCollection<FileChange> files)
    {
        foreach (var f in files)
        {
            if (f.Kind == ChangeKind.Untracked) { DeleteFile(f.Path); continue; }
            var r = await Git("rm", "-q", "-f", "--ignore-unmatch", "--", f.Path).ConfigureAwait(false);
            if (!r.Ok) return OpResult.Fail(r);
        }
        return OpResult.Ok($"Deleted {Count(files)}");
    }

    /// <summary>Removes the files from git but keeps them on disk.</summary>
    public async Task<OpResult> StopTrackingAsync(IReadOnlyCollection<FileChange> files)
    {
        var tracked = files.Where(f => f.IsTracked && f.X != 'A').Select(f => f.Path).ToList();
        if (tracked.Count == 0) return OpResult.Ok("");
        var r = await Git(["rm", "-q", "-r", "--cached", "--", .. tracked]).ConfigureAwait(false);
        return r.Ok ? OpResult.Ok($"Stopped tracking {Count(files)}") : OpResult.Fail(r);
    }

    /// <summary>Adds each file to the .gitignore at the top of the repository.</summary>
    public async Task<OpResult> IgnoreAsync(IReadOnlyCollection<FileChange> files)
    {
        var file = IOPath.Combine(Path, ".gitignore");
        var existing = File.Exists(file) ? await File.ReadAllTextAsync(file).ConfigureAwait(false) : "";
        var add = new StringBuilder();
        if (existing.Length > 0 && !existing.EndsWith('\n')) add.Append('\n');
        foreach (var f in files) add.Append(IgnorePattern(f.Path)).Append('\n');
        await File.AppendAllTextAsync(file, add.ToString()).ConfigureAwait(false);
        return OpResult.Ok($"Ignored {Count(files)}");
    }

    /// <summary>Matches exactly this path from the top of the repository.</summary>
    public static string IgnorePattern(string path)
    {
        var sb = new StringBuilder("/");
        foreach (var c in path)
        {
            if (c is '*' or '?' or '[' or ']' or '\\' or '!' or '#') sb.Append('\\');
            sb.Append(c);
        }
        if (path.EndsWith(' ')) sb.Insert(sb.Length - 1, '\\');
        return sb.ToString();
    }

    /// <param name="amend">Replace the last commit: its message, plus whatever is staged.</param>
    public async Task<OpResult> CommitAsync(string message, bool amend = false)
    {
        message = message.Trim();
        if (message == "") return OpResult.Skip("Write a commit message first");
        string[] args = amend ? ["commit", "--amend", "-F", "-"] : ["commit", "-F", "-"];
        var r = await git.RunAsync(Path, args, input: message + "\n").ConfigureAwait(false);
        if (!r.Ok) return OpResult.Fail(r);
        var head = await Git("log", "-1", "--format=%h %s").ConfigureAwait(false);
        return OpResult.Ok((amend ? "Amended " : "Committed ") + head.StdOut.Trim());
    }

    /// <summary>The message of the last commit, and whether a remote branch already has it. Null before the first commit.</summary>
    public async Task<LastCommit?> GetLastCommitAsync()
    {
        var m = await Git("log", "-1", "--format=%B").ConfigureAwait(false);
        if (!m.Ok) return null;
        // Full names: the short name of refs/remotes/origin/HEAD is just "origin".
        var on = await Git("branch", "-r", "--contains", "HEAD", "--format=%(refname)").ConfigureAwait(false);
        var remotes = on.Ok ? on.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
        return new LastCommit(m.StdOut.TrimEnd(),
            [.. remotes.Where(b => b.StartsWith("refs/remotes/") && !b.EndsWith("/HEAD")).Select(b => b["refs/remotes/".Length..])]);
    }

    /// <summary>Pushes the current branch, setting its upstream the first time.</summary>
    public async Task<OpResult> PushAsync(bool interactive = true, CancellationToken ct = default)
    {
        var branch = (await Git("symbolic-ref", "--quiet", "--short", "HEAD").ConfigureAwait(false)).StdOut.Trim();
        if (branch == "") return OpResult.Skip("Detached HEAD, nothing to push");
        var hasUpstream = (await Git("rev-parse", "--abbrev-ref", "--symbolic-full-name", "@{upstream}").ConfigureAwait(false)).Ok;
        string[] args = ["push"];
        if (!hasUpstream)
        {
            var remote = await PushRemoteAsync().ConfigureAwait(false);
            if (remote.Error is { } error) return OpResult.Skip(error);
            args = ["push", "-u", remote.Name!, "HEAD"];
        }
        var r = await GitOnNetwork(interactive, ct, args).ConfigureAwait(false);
        return r.Ok ? OpResult.Ok(hasUpstream ? $"Pushed {branch}" : $"Pushed {branch} and set its upstream") : OpResult.Fail(r);
    }

    private async Task<bool> HasHeadAsync() => (await Git("rev-parse", "--verify", "--quiet", "HEAD").ConfigureAwait(false)).Ok;
    private async Task<bool> InHeadAsync(string p) => (await Git("cat-file", "-e", "HEAD:" + p).ConfigureAwait(false)).Ok;

    private void DeleteFile(string relative)
    {
        var full = IOPath.GetFullPath(IOPath.Combine(Path, relative));
        if (!full.StartsWith(IOPath.GetFullPath(Path), StringComparison.OrdinalIgnoreCase)) return; // never outside the repository
        if (File.Exists(full)) { File.SetAttributes(full, FileAttributes.Normal); File.Delete(full); }
    }

    private static string Count(IReadOnlyCollection<FileChange> files) =>
        files.Count == 1 ? files.First().Path : $"{files.Count} files";
}

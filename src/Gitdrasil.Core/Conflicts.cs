using System.Text;
using IOPath = System.IO.Path;

namespace Gitdrasil.Core;

public enum PendingKind { Merge, Rebase, CherryPick, Revert }

/// <summary>Something git started and has not finished, usually because of conflicts.</summary>
/// <param name="Title">For a merge, the first line of the message it will be committed with.</param>
public sealed record PendingOperation(PendingKind Kind, string Title);

/// <summary>What a merge tool works on: three read-only copies, and the file in the repository to write the result to.</summary>
public sealed record MergeFiles(string Base, string Mine, string Theirs, string Result);

public sealed partial class WorkingTree
{
    private static readonly (string File, PendingKind Kind)[] Markers =
    [
        // A rebase comes first: while it runs, a commit it stops at may also leave a CHERRY_PICK_HEAD.
        ("rebase-merge", PendingKind.Rebase), ("rebase-apply", PendingKind.Rebase), ("MERGE_HEAD", PendingKind.Merge),
        ("CHERRY_PICK_HEAD", PendingKind.CherryPick), ("REVERT_HEAD", PendingKind.Revert),
    ];

    public async Task<PendingOperation?> GetPendingAsync()
    {
        // Asked from git, because a linked worktree keeps these files elsewhere.
        var r = await Git(["rev-parse", .. Markers.SelectMany(m => new[] { "--git-path", m.File }), "--git-path", "MERGE_MSG"]).ConfigureAwait(false);
        var paths = r.StdOut.Split('\n').Select(p => IOPath.Combine(Path, p.TrimEnd('\r'))).ToList();
        if (!r.Ok || paths.Count <= Markers.Length) return null;
        for (var i = 0; i < Markers.Length; i++)
        {
            if (!IOPath.Exists(paths[i])) continue;
            var kind = Markers[i].Kind;
            return new(kind, kind == PendingKind.Merge ? await FirstLineAsync(paths[Markers.Length]).ConfigureAwait(false) : "");
        }
        return null;
    }

    private static async Task<string> FirstLineAsync(string file)
    {
        try { return (await File.ReadAllLinesAsync(file).ConfigureAwait(false)).FirstOrDefault(l => l.Trim() != "" && !l.StartsWith('#'))?.Trim() ?? ""; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }

    /// <summary>Commits a merge whose conflicts are resolved, with git's default message.</summary>
    public async Task<OpResult> FinishMergeAsync()
    {
        // strip: git would otherwise keep its "# Conflicts:" comment in the message when no editor opens.
        var r = await Git("commit", "--no-edit", "--cleanup=strip").ConfigureAwait(false);
        if (!r.Ok) return OpResult.Fail(r);
        var head = await Git("log", "-1", "--format=%h %s").ConfigureAwait(false);
        return OpResult.Ok("Committed " + head.StdOut.Trim());
    }

    /// <summary>The conflicted files that still contain git's conflict markers.</summary>
    public List<FileChange> WithConflictMarkers(IEnumerable<FileChange> files) =>
        [.. files.Where(f => f.Kind == ChangeKind.Conflict && HasConflictMarkers(IOPath.Combine(Path, f.Path)))];

    private static bool HasConflictMarkers(string file)
    {
        // A line of ======= alone is not enough: it also underlines headings in some text formats.
        static bool Is(string line, string marker) => line.StartsWith(marker, StringComparison.Ordinal) && (line.Length == 7 || line[7] == ' ');
        try { return File.Exists(file) && File.ReadLines(file, Encoding.Latin1).Any(l => Is(l, "<<<<<<<") || Is(l, ">>>>>>>")); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; } // staging it will say why
    }

    /// <summary>Shown when a conflict has no text to show.</summary>
    private static string ConflictNote(FileChange f) => f.HasBothSides
        ? "The file is the same as your version, without conflict markers. If that is right, mark it as resolved"
        : "Deleted or renamed on one side and changed on the other. Mark it as resolved to keep the file as it is on disk, or remove it";

    /// <summary>Writes the three versions of a conflicted file to a temporary folder, for a merge tool.</summary>
    public async Task<(MergeFiles? Files, string Error)> PrepareMergeAsync(FileChange f)
    {
        if (!f.HasBothSides) return (null, $"{f.Path} was deleted or renamed on one side, so there are no two versions to merge");
        // git writes the copies itself, so any encoding or binary content survives. The output is
        // "base mine theirs<TAB>path", with a dot for a version that does not exist.
        var r = await Git("checkout-index", "--stage=all", "-z", "--", f.Path).ConfigureAwait(false);
        if (!r.Ok) return (null, r.Message);
        var temp = r.StdOut.Split('\t')[0].Split(' ');
        if (temp.Length != 3) return (null, $"{f.Path} is no longer in conflict");
        try
        {
            var root = IOPath.Combine(IOPath.GetTempPath(), "Gitdrasil", "merge");
            CleanUp(root);
            var dir = IOPath.Combine(root, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string Move(string from, string label)
            {
                // The extension stays last, so the tool knows the language.
                var to = IOPath.Combine(dir, IOPath.GetFileNameWithoutExtension(f.Path) + "." + label + IOPath.GetExtension(f.Path));
                if (from == ".") File.WriteAllBytes(to, []); // both sides added the file: nothing in common
                else File.Move(IOPath.Combine(Path, from), to);
                return to;
            }
            return (new(Move(temp[0], "base"), Move(temp[1], "mine"), Move(temp[2], "theirs"),
                IOPath.GetFullPath(IOPath.Combine(Path, f.Path))), "");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (null, e.Message); }
        finally
        {
            foreach (var t in temp.Where(t => t != "."))
                try { File.Delete(IOPath.Combine(Path, t)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Removes copies from earlier days. Not when the tool closes: a tool that is already open may take the files
    /// over and let the process that was started end at once.
    /// </summary>
    private static void CleanUp(string root)
    {
        if (!Directory.Exists(root)) return;
        foreach (var d in new DirectoryInfo(root).EnumerateDirectories().Where(d => d.CreationTimeUtc < DateTime.UtcNow.AddDays(-2)))
            try { d.Delete(true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

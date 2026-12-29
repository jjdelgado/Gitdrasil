using System.Text.RegularExpressions;

namespace Gitdrasil.Core;

/// <summary>One chunk ("hunk") of a file's diff, with git's exact text so it can be applied on its own.</summary>
/// <param name="Target">The file as named on the diff's "+++" line, e.g. b/docs/a.txt, or quoted by git.</param>
/// <param name="Header">The "@@ -1,3 +1,4 @@" line.</param>
/// <param name="Body">The lines under it, each with its marker, original line ending and a final newline.</param>
public sealed partial record DiffChunk(string Target, string Header, string Body)
{
    /// <summary>
    /// The chunks of a diff of one file, in order. Empty when the file cannot be handled in chunks: it is new, deleted,
    /// binary, in conflict, a link or a submodule.
    /// </summary>
    public static List<DiffChunk> Parse(string diff)
    {
        var chunks = new List<DiffChunk>();
        var lines = diff.Split('\n');
        var target = "";
        for (var i = 0; i < lines.Length; i++)
        {
            var l = lines[i];
            if (l.StartsWith("new file mode") || l.StartsWith("deleted file mode") || l.StartsWith("diff --cc")
                || l.StartsWith("index ") && (l.TrimEnd().EndsWith(" 120000") || l.TrimEnd().EndsWith(" 160000"))) return [];
            if (l.StartsWith("+++ ")) { target = l[4..].TrimEnd('\t', '\r'); continue; }
            if (HeaderPattern().Match(l) is not { Success: true } m || target == "") continue;

            int old = Number(m, 2, 1), now = Number(m, 4, 1), end = i + 1;
            for (; end < lines.Length && (old > 0 || now > 0); end++)
            {
                if (lines[end].StartsWith(' ')) { old--; now--; }
                else if (lines[end].StartsWith('-')) old--;
                else if (lines[end].StartsWith('+')) now--;
                else if (!lines[end].StartsWith('\\')) return []; // not a diff this understands
            }
            if (old != 0 || now != 0) return [];
            if (end < lines.Length && lines[end].StartsWith('\\')) end++; // "\ No newline at end of file"
            chunks.Add(new(target, l, string.Concat(lines[(i + 1)..end].Select(x => x + "\n"))));
            i = end - 1;
        }
        return chunks;
    }

    /// <summary>The text is not UTF-8, so writing it back would damage it.</summary>
    public bool IsLossy => Body.Contains('\uFFFD') || Target.Contains('\uFFFD');

    /// <summary>
    /// A patch with only this chunk. The other chunks are not applied, so both sides start at the same line; git would
    /// otherwise look a few lines off, and could change a similar block instead.
    /// </summary>
    public string ToPatch(bool reverse)
    {
        var m = HeaderPattern().Match(Header);
        var (from, to) = (m.Groups[1].Value, m.Groups[3].Value);
        if (Number(m, 2, 1) > 0 && Number(m, 4, 1) > 0) (from, to) = reverse ? (to, to) : (from, from);
        // The new name on both sides, so a staged rename or mode change is left alone.
        var source = Target.StartsWith('"') ? "\"a/" + Target[3..] : "a/" + Target[2..];
        // git ends a name with spaces in a tab on these two lines.
        var tab = Target.Contains(' ') && !Target.StartsWith('"') ? "\t" : "";
        return $"diff --git {source} {Target}\n--- {source}{tab}\n+++ {Target}{tab}\n"
            + $"@@ -{from}{Count(m, 2)} +{to}{Count(m, 4)} @@\n{Body}";
    }

    private static int Number(Match m, int group, int missing) => m.Groups[group].Success ? int.Parse(m.Groups[group].Value) : missing;
    private static string Count(Match m, int group) => m.Groups[group].Success ? "," + m.Groups[group].Value : "";

    [GeneratedRegex(@"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@")]
    private static partial Regex HeaderPattern();
}

public sealed partial class WorkingTree
{
    /// <summary>Stages one chunk of a file's unstaged changes.</summary>
    public Task<OpResult> StageChunkAsync(FileChange f, DiffChunk chunk) =>
        ApplyChunkAsync(f, chunk, false, false, ["--cached"], "Staged a chunk of");

    /// <summary>Takes one chunk of a file's staged changes out of the next commit. The file on disk stays as it is.</summary>
    public Task<OpResult> UnstageChunkAsync(FileChange f, DiffChunk chunk) =>
        ApplyChunkAsync(f, chunk, true, true, ["--cached"], "Unstaged a chunk of");

    /// <summary>Undoes one chunk of a file's unstaged changes on disk. Staged changes stay.</summary>
    public Task<OpResult> RevertChunkAsync(FileChange f, DiffChunk chunk) =>
        ApplyChunkAsync(f, chunk, false, true, [], "Reverted a chunk of");

    private async Task<OpResult> ApplyChunkAsync(FileChange f, DiffChunk chunk, bool staged, bool reverse, string[] where, string done)
    {
        if (chunk.IsLossy) return new(Outcome.Failed, $"{f.Path} is not UTF-8 text, so it can only be changed as a whole file");
        // The file can have changed since its diff was shown: only act on exactly what the user saw.
        var now = await DiffAsync(f, staged).ConfigureAwait(false);
        if (!now.Ok) return OpResult.Fail(now);
        if (!DiffChunk.Parse(now.StdOut).Contains(chunk))
            return new(Outcome.Failed, $"{f.Path} changed since this diff was shown. The diff is now up to date; try again");
        string[] args = ["apply", "--whitespace=nowarn", "--no-ignore-whitespace", .. where, .. reverse ? ["-R"] : Array.Empty<string>(), "-"];
        var r = await GitWithInput(chunk.ToPatch(reverse), args).ConfigureAwait(false);
        return r.Ok ? OpResult.Ok($"{done} {f.Path}") : OpResult.Fail(r);
    }

    /// <summary>
    /// The diff of a tracked file in a fixed format, whatever the user's git settings, so its chunks can be applied.
    /// A conflicted file is compared with our version; git's default there is a diff against both sides at once.
    /// </summary>
    private Task<GitResult> DiffAsync(FileChange f, bool staged)
    {
        string[] paths = f.OldPath != null && staged ? [f.OldPath, f.Path] : [f.Path];
        return Git(["-c", "diff.suppressBlankEmpty=false", "diff", "--no-color", "--no-ext-diff", "--no-textconv", "-U3",
            "--src-prefix=a/", "--dst-prefix=b/", "-M", .. staged ? ["--cached"] : f.Kind == ChangeKind.Conflict ? ["--ours"] : Array.Empty<string>(), "--", .. paths]);
    }
}

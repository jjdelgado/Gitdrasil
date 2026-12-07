namespace Gitdrasil.Core;

/// <summary>One entry of `git stash list`. The commit identifies it; the index shifts as others are dropped.</summary>
public sealed record Stash(int Index, string Commit, string Message, string Branch, DateTimeOffset When)
{
    public string Ref => $"stash@{{{Index}}}";

    /// <summary>Parses `git stash list --format=%gd%x1f%H%x1f%gs%x1f%ct`.</summary>
    public static List<Stash> Parse(string text)
    {
        var list = new List<Stash>();
        foreach (var line in text.Split('\n'))
        {
            var p = line.TrimEnd('\r').Split('\x1f');
            if (p.Length != 4 || !p[0].StartsWith("stash@{") || !int.TryParse(p[0][7..^1], out var index)) continue;
            // "On main: my message", or "WIP on main: 1a2b3c4 last commit subject" when no message was given
            var (branch, message) = ("", p[2]);
            var wip = p[2].StartsWith("WIP on ");
            if (wip || p[2].StartsWith("On "))
            {
                var rest = p[2][(wip ? 7 : 3)..];
                var colon = rest.IndexOf(": ", StringComparison.Ordinal);
                if (colon >= 0)
                {
                    branch = rest[..colon];
                    message = rest[(colon + 2)..];
                    if (wip) message = "WIP: " + (message.IndexOf(' ') is var s and > 0 ? message[(s + 1)..] : message);
                }
            }
            var when = long.TryParse(p[3], out var t) ? DateTimeOffset.FromUnixTimeSeconds(t) : DateTimeOffset.MinValue;
            list.Add(new Stash(index, p[1], message, branch, when));
        }
        return list;
    }
}

/// <summary>A tag. Annotated tags carry their own message; a lightweight one shows its commit's subject.</summary>
public sealed record Tag(string Name, bool IsAnnotated, string Subject, DateTimeOffset When)
{
    /// <summary>Parses `git for-each-ref --format=%(refname:short)%1f%(objecttype)%1f%(contents:subject)%1f%(creatordate:unix)`.</summary>
    public static List<Tag> Parse(string text)
    {
        var list = new List<Tag>();
        foreach (var line in text.Split('\n'))
        {
            var p = line.TrimEnd('\r').Split('\x1f');
            if (p.Length != 4 || p[0] == "") continue;
            var when = long.TryParse(p[3], out var t) ? DateTimeOffset.FromUnixTimeSeconds(t) : DateTimeOffset.MinValue;
            list.Add(new Tag(p[0], p[1] == "tag", p[2], when));
        }
        return list;
    }
}

public sealed partial class WorkingTree
{
    // ---- stashes ----

    public async Task<List<Stash>> GetStashesAsync()
    {
        var r = await Git("stash", "list", "--format=%gd%x1f%H%x1f%gs%x1f%ct").ConfigureAwait(false);
        return r.Ok ? Stash.Parse(r.StdOut) : throw new InvalidOperationException(r.Message);
    }

    /// <summary>Puts the uncommitted changes, staged or not, aside. New files go along when asked.</summary>
    public async Task<OpResult> StashAsync(string message, bool includeUntracked)
    {
        message = message.Trim();
        var r = await Git(["stash", "push", .. includeUntracked ? ["--include-untracked"] : Array.Empty<string>(),
            .. message != "" ? ["-m", message] : Array.Empty<string>()]).ConfigureAwait(false);
        if (!r.Ok) return OpResult.Fail(r);
        return r.StdOut.Contains("No local changes to save") ? OpResult.Skip("No changes to stash") : OpResult.Ok("Stashed the changes");
    }

    /// <summary>Applies a stash; pop also drops it, unless a conflict keeps it.</summary>
    public async Task<OpResult> ApplyStashAsync(Stash stash, bool drop)
    {
        var at = await FindAsync(stash).ConfigureAwait(false);
        if (at == null) return OpResult.Skip("That stash is gone");
        var r = await Git("stash", drop ? "pop" : "apply", at).ConfigureAwait(false);
        return r.Ok ? OpResult.Ok(drop ? "Popped the stash" : "Applied the stash") : OpResult.Fail(r);
    }

    public async Task<OpResult> DropStashAsync(Stash stash)
    {
        var at = await FindAsync(stash).ConfigureAwait(false);
        if (at == null) return OpResult.Skip("That stash is gone");
        var r = await Git("stash", "drop", at).ConfigureAwait(false);
        return r.Ok ? OpResult.Ok("Dropped the stash") : OpResult.Fail(r);
    }

    /// <summary>All the changes in a stash, new files included, each file headed by its name.</summary>
    public async Task<List<DiffLine>> GetStashDiffAsync(Stash stash)
    {
        var r = await Git("stash", "show", "-p", "--no-color", "--no-ext-diff", "--include-untracked", stash.Commit).ConfigureAwait(false);
        if (!r.Ok) return [new(DiffKind.Note, r.Message)];
        var lines = DiffLine.Parse(r.StdOut, fileNames: true);
        return lines.Count > 0 ? lines : [new(DiffKind.Note, "No changes in the content")];
    }

    /// <summary>The stash's current position: another stash or pop may have moved it since the list was read.</summary>
    private async Task<string?> FindAsync(Stash stash) =>
        (await GetStashesAsync().ConfigureAwait(false)).FirstOrDefault(s => s.Commit == stash.Commit)?.Ref;

    // ---- tags ----

    public async Task<List<Tag>> GetTagsAsync()
    {
        var r = await Git("for-each-ref", "--sort=-creatordate",
            "--format=%(refname:short)%1f%(objecttype)%1f%(contents:subject)%1f%(creatordate:unix)", "refs/tags").ConfigureAwait(false);
        return r.Ok ? Tag.Parse(r.StdOut) : throw new InvalidOperationException(r.Message);
    }

    /// <summary>Why the name cannot be used, or null when it can.</summary>
    public async Task<string?> CheckTagNameAsync(string name)
    {
        if (name == "") return "Enter a name";
        if (name.StartsWith('-')) return "This name is not allowed";
        var r = await Git("check-ref-format", "refs/tags/" + name).ConfigureAwait(false);
        if (!r.Ok) return r.ExitCode == 1 ? "Tag names cannot contain spaces, .., ~ ^ : ? * [ \\ or end with / or .lock" : r.Message;
        return (await Git("rev-parse", "--verify", "--quiet", "refs/tags/" + name).ConfigureAwait(false)).Ok ? $"{name} already exists" : null;
    }

    /// <summary>Tags the current commit; with a message the tag is annotated.</summary>
    public async Task<OpResult> CreateTagAsync(string name, string message)
    {
        if (await CheckTagNameAsync(name).ConfigureAwait(false) is { } problem) return new(Outcome.Failed, problem);
        message = message.Trim();
        var r = message == ""
            ? await Git("tag", name).ConfigureAwait(false)
            : await GitWithInput(message + "\n", "tag", "-a", name, "-F", "-").ConfigureAwait(false);
        return r.Ok ? OpResult.Ok($"Tagged {name}") : OpResult.Fail(r);
    }

    /// <summary>Deletes the tag here only; a pushed tag stays on the remote.</summary>
    public async Task<OpResult> DeleteTagAsync(Tag tag)
    {
        var r = await Git("tag", "-d", tag.Name).ConfigureAwait(false);
        return r.Ok ? OpResult.Ok($"Deleted tag {tag.Name}") : OpResult.Fail(r);
    }

    public async Task<OpResult> PushTagAsync(Tag tag, bool interactive = true, CancellationToken ct = default)
    {
        var remote = await PushRemoteAsync().ConfigureAwait(false);
        if (remote.Error is { } error) return OpResult.Skip(error);
        var r = await GitOnNetwork(interactive, ct, "push", remote.Name!, "refs/tags/" + tag.Name).ConfigureAwait(false);
        return r.Ok ? OpResult.Ok($"Pushed tag {tag.Name} to {remote.Name}") : OpResult.Fail(r);
    }

    /// <summary>The tagged commit: who made it, when, and its changes.</summary>
    public async Task<List<DiffLine>> GetTagDiffAsync(Tag tag)
    {
        var commit = $"refs/tags/{tag.Name}^{{commit}}";
        var info = await Git("log", "-1", "--date=short", "--format=%h%x1f%an%x1f%ad%x1f%s", commit).ConfigureAwait(false);
        if (!info.Ok) return [new(DiffKind.Note, info.Message)];
        var p = info.StdOut.Trim().Split('\x1f');
        List<DiffLine> lines = p.Length == 4
            ? [new(DiffKind.Note, $"Commit {p[0]} by {p[1]}, {p[2]}"), new(DiffKind.Note, p[3])]
            : [];
        if (tag.IsAnnotated && tag.Subject != "") lines.Insert(0, new(DiffKind.Note, "Tag: " + tag.Subject));
        var diff = await Git("show", "--no-color", "--no-ext-diff", "--diff-merges=first-parent", "--format=", commit).ConfigureAwait(false);
        if (!diff.Ok) return [.. lines, new(DiffKind.Note, diff.Message)];
        return [.. lines, .. DiffLine.Parse(diff.StdOut, fileNames: true)];
    }

    /// <summary>origin, or the only remote there is.</summary>
    private async Task<(string? Name, string? Error)> PushRemoteAsync()
    {
        var remotes = (await Git("remote").ConfigureAwait(false)).StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return remotes.Contains("origin") ? ("origin", null) : remotes.Length == 1 ? (remotes[0], null)
            : (null, remotes.Length == 0 ? "No remote to push to" : "Several remotes and no origin: push from a console");
    }
}

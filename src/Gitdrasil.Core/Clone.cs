using System.Text.RegularExpressions;

namespace Gitdrasil.Core;

/// <summary>A repository to clone into <paramref name="Folder"/>/<paramref name="Name"/>.</summary>
public sealed partial record CloneRequest(string Url, string Folder, string Name)
{
    public string Target => Path.GetFullPath(Path.Combine(Folder, Name));

    /// <summary>The address as pasted: without spaces around it, quotes, or the "git clone" of a copied command.</summary>
    public static string CleanUrl(string text)
    {
        text = text.Trim();
        if (text.StartsWith("git clone ", StringComparison.OrdinalIgnoreCase)) text = text[10..].Trim();
        return text.Trim('"', '\'');
    }

    /// <summary>The folder name git would choose, with %20 and the like decoded. Empty when there is none.</summary>
    public static string NameFromUrl(string url)
    {
        url = CleanUrl(url).TrimEnd('/', '\\');
        if (url.EndsWith("/.git") || url.EndsWith("\\.git")) url = url[..^5];
        if (Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Host != "" && u.AbsolutePath.Trim('/') == "") return ""; // only a host
        var name = url[(url.LastIndexOfAny(['/', '\\', ':']) + 1)..];
        if (name.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        var decoded = Uri.UnescapeDataString(name);
        return IsFolderName(decoded) ? decoded : name;
    }

    private static bool IsFolderName(string name) =>
        name.Trim() == name && name is not ("" or "." or "..") && !name.EndsWith('.')
        && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !name.Contains('/') && !name.Contains('\\');

    /// <summary>Why this cannot be cloned, or null when it can be tried.</summary>
    public string? Problem()
    {
        if (Url == "") return "Enter the address of the repository";
        if (Url.StartsWith('-') || Url.Any(char.IsControl)) return "This is not a repository address";
        if (Folder == "") return "Choose the folder to clone into";
        if (!Path.IsPathFullyQualified(Folder)) return "Enter the full path of the folder";
        if (Name == "") return "Enter a name for the repository's folder";
        if (!IsFolderName(Name)) return "This name cannot be used for a folder";
        try
        {
            if (File.Exists(Target)) return $"{Target} already exists";
            if (Directory.Exists(Target) && Directory.EnumerateFileSystemEntries(Target).Any()) return $"{Target} already exists and is not empty";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return e.Message; }
        return null;
    }

    /// <summary>
    /// Clones. There is no time limit, since a repository can be large; cancelling removes what was copied so far.
    /// </summary>
    /// <param name="progress">Gets git's progress, e.g. "Receiving objects:  45% (450/1000)".</param>
    public async Task<OpResult> RunAsync(GitRunner git, bool interactive, CancellationToken ct, Action<string>? progress = null)
    {
        if (Problem() is { } problem) return new OpResult(Outcome.Failed, problem);
        // The target is now missing or an empty folder, so everything in it later comes from this clone.
        var existed = Directory.Exists(Target);
        GitResult r;
        try
        {
            r = await git.RunAsync(Path.GetTempPath(), ["-c", "gc.auto=0", "-c", "maintenance.auto=false",
                "clone", "--progress", "--", Url, Target], interactive, ct: ct,
                onError: progress == null ? null : l => { if (Progress().IsMatch(l)) progress(l); }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // git was killed, so it could not clean up itself.
            var left = await RemoveAsync(Target, existed).ConfigureAwait(false);
            return OpResult.Skip(left ? $"Cancelled; {Target} could not be removed completely" : "Cancelled");
        }
        if (r.Ok) return OpResult.Ok("Cloned");
        // Keep only what went wrong: progress is written to the same place, and the address may hold a password.
        var lines = r.StdErr.Split('\n').Select(l => l.TrimEnd('\r').Split('\r')[^1].Trim())
            .Where(l => l != "" && !Progress().IsMatch(l) && !l.StartsWith("Cloning into "));
        var message = string.Join("\n", lines).Replace(Url, RemoteInfo.FromUrl(Url).SafeUrl);
        return OpResult.Fail(r with { StdErr = message });
    }

    [GeneratedRegex(@"^(remote: )?(Enumerating|Counting|Compressing|Receiving|Resolving|Updating|Filtering|Total) .*\d")]
    private static partial Regex Progress();

    /// <summary>Removes an unfinished clone. Returns whether something is left.</summary>
    private static async Task<bool> RemoveAsync(string target, bool keepFolder)
    {
        for (var attempt = 1; ; attempt++) // git's child processes may take a moment to let go of their files
        {
            try
            {
                if (!Directory.Exists(target)) return false;
                // git makes its object files read-only, which stops Windows from deleting them. Links are not followed.
                if (OperatingSystem.IsWindows())
                    foreach (var f in new DirectoryInfo(target).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                        if (f.IsReadOnly) f.IsReadOnly = false;
                Directory.Delete(target, true);
                if (keepFolder) Directory.CreateDirectory(target);
                return false;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (attempt == 10) return true;
                await Task.Delay(200).ConfigureAwait(false);
            }
        }
    }
}

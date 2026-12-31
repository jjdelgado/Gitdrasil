namespace Gitdrasil.Core;

/// <summary>A named set of folders whose repositories are listed together.</summary>
public sealed class Project
{
    public string Name { get; set; } = "";

    /// <summary>Searched for repositories each time, so new ones appear by themselves. A folder can also be a repository.</summary>
    public List<string> Folders { get; set; } = [];

    /// <summary>Repositories in those folders that are not part of the project.</summary>
    public List<string> LeftOut { get; set; } = [];

    /// <summary>Pattern for commit messages, see <see cref="Core.CommitRule"/>. Empty means no rule.</summary>
    public string CommitRule { get; set; } = "";

    public static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>The path in the form the scanner gives, so that paths can be compared.</summary>
    public static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));

    public static bool IsRepo(string folder) => Path.Exists(Path.Combine(folder, ".git"));

    /// <summary>Whether the path is the folder or somewhere below it.</summary>
    public static bool IsIn(string path, string folder)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return path.Equals(folder, comparison)
            || path.StartsWith(Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar, comparison);
    }

    /// <summary>Finds the repositories, each once, and the folders that are not there (a drive that is not connected, say).</summary>
    public static (List<string> Repos, List<string> Missing) Scan(IEnumerable<string> folders, IEnumerable<string> leftOut, int depth)
    {
        var skip = new HashSet<string>(leftOut, PathComparer);
        var (repos, missing) = (new List<string>(), new List<string>());
        foreach (var folder in folders)
            if (!Directory.Exists(folder)) missing.Add(folder);
            else repos.AddRange(RepoScanner.Scan(Normalize(folder), depth).Where(skip.Add));
        return (repos, missing);
    }
}

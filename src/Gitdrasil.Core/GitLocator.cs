namespace Gitdrasil.Core;

public static class GitLocator
{
    private static string Exe => OperatingSystem.IsWindows() ? "git.exe" : "git";

    /// <summary>Finds git on the PATH, then in the usual install folders. Null when there is none.</summary>
    public static string? Detect()
    {
        // Relative PATH entries are ignored: they would run whatever the current folder contains.
        var path = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(d => d.Trim().Trim('"')).Where(Path.IsPathFullyQualified);
        string Dir(Environment.SpecialFolder f) => Environment.GetFolderPath(f);
        string[] usual = OperatingSystem.IsWindows()
            ?
            [
                Path.Combine(Dir(Environment.SpecialFolder.ProgramFiles), "Git", "cmd"),
                Path.Combine(Dir(Environment.SpecialFolder.ProgramFilesX86), "Git", "cmd"),
                Path.Combine(Dir(Environment.SpecialFolder.LocalApplicationData), "Programs", "Git", "cmd"),
            ]
            : ["/opt/homebrew/bin", "/usr/local/bin", "/usr/bin"]; // apps started from macOS Finder get a minimal PATH
        return path.Concat(usual).Select(d => Path.Combine(d, Exe)).FirstOrDefault(File.Exists);
    }

    /// <summary>Accepts the git executable, its folder, or the root of a git installation. Null when git is not there.</summary>
    public static string? Resolve(string configured)
    {
        var p = configured.Trim().Trim('"');
        if (!Path.IsPathFullyQualified(p)) return null;
        if (File.Exists(p)) return string.Equals(Path.GetFileName(p), Exe, StringComparison.OrdinalIgnoreCase) ? p : null;
        return new[] { "", "cmd", "bin", Path.Combine("ucrt64", "bin"), Path.Combine("mingw64", "bin") }
            .Select(sub => Path.Combine(p, sub, Exe)).FirstOrDefault(File.Exists);
    }
}

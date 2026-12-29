namespace Gitdrasil.Core;

/// <summary>A merge program Gitdrasil knows how to start on a conflicted file.</summary>
/// <param name="Programs">Names of its program, without extension.</param>
/// <param name="Windows">Where it installs, below Program Files or the user's Programs folder.</param>
public sealed record MergeTool(string Name, string[] Programs, string[] Windows, string[] Mac, Func<MergeFiles, string[]> Arguments);

public static class MergeTools
{
    /// <summary>In the order they are looked for.</summary>
    public static readonly IReadOnlyList<MergeTool> Known =
    [
        // The result is in the middle, to copy into from either side; the sides are read-only.
        new("WinMerge", ["WinMergeU", "WinMerge"], [@"WinMerge\WinMergeU.exe"], [],
            f => ["-e", "-u", "-wl", "-wr", "-dl", "Mine", "-dm", "Result", "-dr", "Theirs", f.Mine, f.Result, f.Theirs]),
        new("Meld", ["meld"], [@"Meld\Meld.exe"], ["/Applications/Meld.app/Contents/MacOS/Meld"],
            f => ["--output=" + f.Result, f.Mine, f.Base, f.Theirs]),
        new("KDiff3", ["kdiff3"], [@"KDiff3\kdiff3.exe", @"KDiff3\bin\kdiff3.exe"], ["/Applications/kdiff3.app/Contents/MacOS/kdiff3"],
            f => ["--L1", "Base", "--L2", "Mine", "--L3", "Theirs", "-o", f.Result, f.Base, f.Mine, f.Theirs]),
        new("Beyond Compare", ["BComp", "BCompare"], [@"Beyond Compare 5\BComp.exe", @"Beyond Compare 4\BComp.exe"],
            ["/Applications/Beyond Compare.app/Contents/MacOS/bcomp"],
            f => [f.Mine, f.Theirs, f.Base, "-mergeoutput=" + f.Result]),
        new("P4Merge", ["p4merge"], [@"Perforce\p4merge.exe"], ["/Applications/p4merge.app/Contents/MacOS/p4merge"],
            f => [f.Base, f.Theirs, f.Mine, f.Result]),
        new("VS Code", ["Code", "Code - Insiders", "code-insiders", "VSCodium", "codium"], [], [],
            f => ["--merge", f.Theirs, f.Mine, f.Base, f.Result]),
    ];

    public static string Names => string.Join(", ", Known.Select(t => t.Name));

    /// <summary>The tool a program is, by its name; null when Gitdrasil does not know how to start it.</summary>
    public static MergeTool? Find(string program) =>
        Path.GetExtension(program).ToLowerInvariant() is ".cmd" or ".bat" ? null // cannot be given file names safely
        : Known.FirstOrDefault(t => t.Programs.Contains(
            program.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? Path.GetFileNameWithoutExtension(program) : Path.GetFileName(program),
            StringComparer.OrdinalIgnoreCase));

    /// <summary>The first known tool installed on this computer.</summary>
    public static string? Detect() => Known.Select(Locate).FirstOrDefault(p => p != null);

    private static string? Locate(MergeTool t)
    {
        if (t.Name == "VS Code") return EditorLocator.Detect();
        IEnumerable<string> places = [];
        if (OperatingSystem.IsWindows())
            places = from root in new[]
                     {
                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                         Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"),
                     }
                     from w in t.Windows
                     select Path.Combine(root, w);
        else if (OperatingSystem.IsMacOS()) places = t.Mac;
        return places.FirstOrDefault(File.Exists)
            ?? t.Programs.SelectMany(p => EditorLocator.OnPath(OperatingSystem.IsWindows() ? p + ".exe" : p.ToLowerInvariant())).FirstOrDefault();
    }
}

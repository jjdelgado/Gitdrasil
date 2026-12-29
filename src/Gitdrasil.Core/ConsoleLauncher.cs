using System.Diagnostics;

namespace Gitdrasil.Core;

public interface IConsoleLauncher
{
    IReadOnlyList<string> Consoles { get; }

    /// <summary>Name of the file manager, also accepted by Open.</summary>
    string FolderName { get; }

    void Open(string path, string app);

    /// <summary>Shows the file selected in the file manager (its folder, when the file is gone).</summary>
    void Reveal(string file);

    /// <summary>Opens the file in the editor; empty uses the system's default app for the file.</summary>
    void Edit(string file, string editor);

    /// <summary>The merge tool to use when none is set, or null when none is installed.</summary>
    string? FindMergeTool();

    /// <summary>Opens a conflicted file in a merge tool.</summary>
    void Merge(MergeFiles files, string tool);
}

/// <summary>Finds Visual Studio Code, the editor used when none is set.</summary>
public static class EditorLocator
{
    public static string? Detect()
    {
        if (OperatingSystem.IsWindows())
        {
            // code.cmd sits in <install>\bin; starting Code.exe itself needs no console window.
            foreach (var cmd in OnPath("code.cmd"))
                if (Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(cmd))!, "Code.exe") is var exe && File.Exists(exe)) return exe;
            foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) + @"\Programs",
                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) })
                if (Path.Combine(root, "Microsoft VS Code", "Code.exe") is var exe && File.Exists(exe)) return exe;
            return null;
        }
        if (OperatingSystem.IsMacOS() && "/Applications/Visual Studio Code.app/Contents/Resources/app/bin/code" is var mac && File.Exists(mac))
            return mac;
        return OnPath("code").FirstOrDefault();
    }

    /// <summary>The editor to use: the one set, or VS Code. Null means the system default.</summary>
    public static string? Resolve(string configured) => configured.Trim().Trim('"') is { Length: > 0 } c ? c : Detect();

    internal static IEnumerable<string> OnPath(string exe) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        .Select(d => Path.Combine(d.Trim('"'), exe)).Where(File.Exists);
}

public sealed class ConsoleLauncher : IConsoleLauncher
{
    private readonly List<(string Name, Func<string, ProcessStartInfo?> Make)> _apps = [];
    private readonly GitRunner _git;

    public string FolderName { get; } =
        OperatingSystem.IsWindows() ? "Folder (File Explorer)" : OperatingSystem.IsMacOS() ? "Folder (Finder)" : "Folder";

    public ConsoleLauncher(GitRunner git)
    {
        _git = git;
        if (OperatingSystem.IsWindows())
        {
            // Looked up on every use, because it follows the configured git location.
            _apps.Add(("Git Bash", p => FindGitBash() is { } bash ? Start(bash, p, "--cd=" + p) : null));
            if (OnPath("wt.exe") is { } wt) Add("Windows Terminal", wt, p => ["-d", p]);
            Add("PowerShell", "powershell.exe", _ => ["-NoExit", "-NoLogo"]);
            Add("Command Prompt", "cmd.exe", _ => ["/K"]);
        }
        else if (OperatingSystem.IsMacOS())
        {
            Add("Terminal", "open", p => ["-a", "Terminal", p]);
            if (Directory.Exists("/Applications/iTerm.app")) Add("iTerm", "open", p => ["-a", "iTerm", p]);
        }
        else
        {
            if (OnPath("x-terminal-emulator") is { } xt) Add("Default terminal", xt, _ => []);
            if (OnPath("gnome-terminal") is { } gt) Add("GNOME Terminal", gt, p => ["--working-directory=" + p]);
            if (OnPath("konsole") is { } k) Add("Konsole", k, p => ["--workdir", p]);
            if (OnPath("xterm") is { } x) Add("xterm", x, _ => []);
        }
    }

    public IReadOnlyList<string> Consoles =>
        [.. _apps.Where(a => a.Name != "Git Bash" || FindGitBash() != null).Select(a => a.Name)];

    public void Open(string path, string app)
    {
        if (!Directory.Exists(path)) throw new InvalidOperationException("Folder not found: " + path);
        ProcessStartInfo? psi;
        if (app == FolderName)
            psi = Start(OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe")
                : OperatingSystem.IsMacOS() ? "open" : "xdg-open", path, path);
        else
            psi = _apps.FirstOrDefault(a => a.Name == app).Make?.Invoke(path)
                ?? _apps.Select(a => a.Make(path)).FirstOrDefault(s => s != null)
                ?? throw new InvalidOperationException("No terminal application found");
        Process.Start(psi)?.Dispose();
    }

    public void Reveal(string file)
    {
        var folder = Path.GetDirectoryName(file)!;
        while (!Directory.Exists(folder) && Path.GetDirectoryName(folder) is { } up) folder = up;
        ProcessStartInfo psi;
        if (!File.Exists(file)) psi = Start(OperatingSystem.IsWindows() ? Explorer : OperatingSystem.IsMacOS() ? "open" : "xdg-open", folder, folder);
        else if (OperatingSystem.IsWindows()) psi = new ProcessStartInfo(Explorer) { Arguments = $"/select,\"{file}\"", UseShellExecute = false };
        else if (OperatingSystem.IsMacOS()) psi = Start("open", folder, "-R", file);
        else psi = Start("xdg-open", folder, folder);
        Process.Start(psi)?.Dispose();
    }

    public void Edit(string file, string editor)
    {
        if (editor == "")
        {
            if (!File.Exists(file)) throw new InvalidOperationException("The file does not exist");
            Process.Start(new ProcessStartInfo(file) { UseShellExecute = true })?.Dispose(); // the system's default app
            return;
        }
        var dir = Path.GetDirectoryName(file)!;
        // A .cmd or .bat needs the shell; an executable is started directly, so the file name is passed as is.
        var script = OperatingSystem.IsWindows() && Path.GetExtension(editor).ToLowerInvariant() is ".cmd" or ".bat";
        var psi = script
            ? new ProcessStartInfo(editor) { Arguments = $"\"{file}\"", UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden }
            : new ProcessStartInfo(editor) { UseShellExecute = false, ArgumentList = { file } };
        psi.WorkingDirectory = Directory.Exists(dir) ? dir : "";
        Process.Start(psi)?.Dispose();
    }

    public string? FindMergeTool() => MergeTools.Detect();

    public void Merge(MergeFiles files, string tool)
    {
        var known = MergeTools.Find(tool) ?? throw new InvalidOperationException($"{Path.GetFileName(tool)} is not a merge tool Gitdrasil knows");
        var psi = new ProcessStartInfo(tool) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(files.Result)! };
        foreach (var a in known.Arguments(files)) psi.ArgumentList.Add(a);
        Process.Start(psi)?.Dispose();
    }

    private static string Explorer => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");

    private void Add(string name, string exe, Func<string, string[]> args) => _apps.Add((name, p => Start(exe, p, args(p))));

    private static ProcessStartInfo Start(string exe, string path, params string[] args)
    {
        // UseShellExecute gives console programs their own window on Windows.
        var psi = new ProcessStartInfo(exe) { WorkingDirectory = path, UseShellExecute = OperatingSystem.IsWindows() };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return psi;
    }

    private string? FindGitBash()
    {
        // git.exe lives in <root>\cmd, <root>\bin or <root>\mingw64\bin
        for (var d = Path.GetDirectoryName(_git.Executable); d != null; d = Path.GetDirectoryName(d))
            if (Path.Combine(d, "git-bash.exe") is var f && File.Exists(f)) return f;
        return null;
    }

    private static string? OnPath(string exe) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        .Select(d => Path.Combine(d.Trim('"'), exe)).FirstOrDefault(Path.Exists);
}

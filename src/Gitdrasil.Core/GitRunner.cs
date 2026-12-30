using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Gitdrasil.Core;

public sealed record GitResult(int ExitCode, string StdOut, string StdErr)
{
    public bool Ok => ExitCode == 0;
    public string Message => !string.IsNullOrWhiteSpace(StdErr) ? StdErr.Trim()
        : !string.IsNullOrWhiteSpace(StdOut) ? StdOut.Trim()
        : Ok ? "" : $"git stopped with exit code {ExitCode} (0x{ExitCode:X}) and no message";

    /// <summary>Windows could not start git (STATUS_DLL_INIT_FAILED): git never ran, so running it again is safe.</summary>
    internal bool NeverStarted => ExitCode == unchecked((int)0xC0000142) && StdOut == "" && StdErr == "";

    public bool IsAuthFailure => !Ok && AuthMarkers.Any(m => StdErr.Contains(m, StringComparison.OrdinalIgnoreCase));

    internal const string SignInTimeout = "Timed out waiting for sign-in";

    private static readonly string[] AuthMarkers =
    [
        "Authentication failed", "could not read Username", "could not read Password",
        "terminal prompts disabled", "user interactivity has been disabled", "Cannot prompt because",
        SignInTimeout,
    ];
}

/// <summary>
/// Runs the installed git executable. Credentials are left entirely to git's own credential helper
/// (Git Credential Manager on Windows), so any hosting provider works.
/// </summary>
public sealed class GitRunner
{
    /// <summary>Full path of git, or null when it could not be found.</summary>
    public string? Executable { get; set; } = GitLocator.Detect();

    /// <summary>Settings passed to every git command as -c key=value, e.g. the account per connection.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> ConfigOverrides { get; set; } = [];

    /// <param name="interactive">Whether the credential helper may show a sign-in window.</param>
    /// <param name="ct">Kills git. Only pass one to commands that do not write to the working tree.</param>
    /// <param name="onError">Gets each line git writes to its error output, where progress goes, as it comes. Not on the caller's thread.</param>
    public async Task<GitResult> RunAsync(string dir, IEnumerable<string> args, bool interactive = false,
        TimeSpan? timeout = null, CancellationToken ct = default, string input = "", Action<string>? onError = null)
    {
        var list = args.ToList();
        for (var attempt = 1; ; attempt++)
        {
            var r = await RunOnceAsync(dir, list, interactive, timeout, ct, input, onError).ConfigureAwait(false);
            if (!r.NeverStarted || attempt == 3) return r;
            await Task.Delay(100 * attempt, ct).ConfigureAwait(false);
        }
    }

    private async Task<GitResult> RunOnceAsync(string dir, List<string> args, bool interactive, TimeSpan? timeout,
        CancellationToken ct, string input, Action<string>? onError)
    {
        ct.ThrowIfCancellationRequested();
        if (Executable is not { } exe) return new GitResult(-1, "", "git was not found. Set its location in Preferences");
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = dir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), // otherwise Windows' console code page
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var (k, v) in ConfigOverrides) { psi.ArgumentList.Add("-c"); psi.ArgumentList.Add($"{k}={v}"); }
        foreach (var a in args) psi.ArgumentList.Add(a);

        // Never inherit a repository from whoever launched the app.
        foreach (var v in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE" }) psi.Environment.Remove(v);
        psi.Environment["LC_ALL"] = "C.UTF-8"; // messages are parsed
        psi.Environment["LANGUAGE"] = "en";
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0"; // there is no terminal to answer in
        if (!interactive)
        {
            psi.Environment["GCM_INTERACTIVE"] = "never";
            psi.Environment["GIT_ASKPASS"] = "";
            psi.Environment["SSH_ASKPASS_REQUIRE"] = "never";
        }

        using var p = new Process { StartInfo = psi };
        try { p.Start(); }
        catch (Win32Exception e)
        {
            return new GitResult(-1, "", Directory.Exists(dir) ? $"Could not start git: {e.Message}" : $"Folder not found: {dir}");
        }
        try
        {
            if (input != "") await p.StandardInput.WriteAsync(input).ConfigureAwait(false);
            p.StandardInput.Close();
        }
        catch (IOException) { } // git exited without reading it
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout is { } t) cts.CancelAfter(t);
        var stdout = p.StandardOutput.ReadToEndAsync(cts.Token);
        var stderr = onError == null ? p.StandardError.ReadToEndAsync(cts.Token) : ReadLinesAsync(p.StandardError, onError, cts.Token);
        try
        {
            await Task.WhenAll(stdout, stderr, p.WaitForExitAsync(cts.Token)).ConfigureAwait(false);
            return new GitResult(p.ExitCode, stdout.Result, stderr.Result);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } catch (Win32Exception) { }
            ct.ThrowIfCancellationRequested();
            return new GitResult(-1, "", interactive ? GitResult.SignInTimeout : $"Timed out after {timeout!.Value.TotalMinutes:0.#} minutes");
        }
    }

    /// <summary>Reads everything, reporting each line. Progress lines end with a carriage return only.</summary>
    private static async Task<string> ReadLinesAsync(StreamReader reader, Action<string> onLine, CancellationToken ct)
    {
        var (all, line, buffer) = (new StringBuilder(), new StringBuilder(), new char[1024]);
        int n;
        while ((n = await reader.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            all.Append(buffer, 0, n);
            foreach (var c in new ArraySegment<char>(buffer, 0, n))
                if (c is not ('\r' or '\n')) line.Append(c);
                else if (line.Length > 0) { onLine(line.ToString()); line.Clear(); }
        }
        if (line.Length > 0) onLine(line.ToString());
        return all.ToString();
    }
}

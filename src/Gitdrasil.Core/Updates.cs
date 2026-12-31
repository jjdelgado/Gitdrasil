using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace Gitdrasil.Core;

/// <summary>A version like 0.1.4 or 0.1.5-rc.2, compared the way semantic versioning orders them.</summary>
public sealed record AppVersion(int Major, int Minor, int Patch, string Suffix) : IComparable<AppVersion>
{
    /// <summary>Betas and release candidates. Released versions have no suffix.</summary>
    public bool IsPrerelease => Suffix != "";

    /// <summary>A local or CI test build, which is never updated.</summary>
    public bool IsDevelopment => Suffix == "dev" || Suffix.StartsWith("dev.") || Suffix.StartsWith("ci.");

    public static AppVersion? Parse(string? text)
    {
        var t = (text ?? "").Trim().TrimStart('v', 'V').Split('+')[0];
        var dash = t.IndexOf('-');
        var core = (dash < 0 ? t : t[..dash]).Split('.');
        if (core.Length != 3 || !core.All(p => p.Length > 0 && p.All(char.IsAsciiDigit))) return null;
        return int.TryParse(core[0], out var a) && int.TryParse(core[1], out var b) && int.TryParse(core[2], out var c)
            ? new AppVersion(a, b, c, dash < 0 ? "" : t[(dash + 1)..]) : null;
    }

    public int CompareTo(AppVersion? other)
    {
        if (other is null) return 1;
        var c = (Major, Minor, Patch).CompareTo((other.Major, other.Minor, other.Patch));
        if (c != 0) return c;
        if (Suffix == "" || other.Suffix == "") return (Suffix == "" ? 1 : 0) - (other.Suffix == "" ? 1 : 0); // 1.0.0-rc.1 < 1.0.0
        var (x, y) = (Suffix.Split('.'), other.Suffix.Split('.'));
        for (var i = 0; i < Math.Min(x.Length, y.Length); i++)
        {
            var (xn, yn) = (int.TryParse(x[i], out var xi), int.TryParse(y[i], out var yi));
            c = xn && yn ? xi.CompareTo(yi) : xn ? -1 : yn ? 1 : string.CompareOrdinal(x[i], y[i]);
            if (c != 0) return c;
        }
        return x.Length.CompareTo(y.Length);
    }

    public static bool operator >(AppVersion a, AppVersion b) => a.CompareTo(b) > 0;
    public static bool operator <(AppVersion a, AppVersion b) => a.CompareTo(b) < 0;

    public override string ToString() => $"{Major}.{Minor}.{Patch}" + (Suffix == "" ? "" : "-" + Suffix);
}

public sealed record ReleaseAsset(string Name, string Url, long Size);

public sealed record Release(AppVersion Version, string Tag, string PageUrl, IReadOnlyList<ReleaseAsset> Assets)
{
    /// <summary>The Windows installer, the only package that can update itself.</summary>
    public ReleaseAsset? Installer => Assets.FirstOrDefault(a => a.Name.EndsWith("-win-x64-setup.exe", StringComparison.OrdinalIgnoreCase));
    public ReleaseAsset? Checksums => Assets.FirstOrDefault(a => a.Name == "SHA256SUMS.txt");
}

public enum UpdateMode { Off, Download, Automatic }

/// <summary>How this copy was installed, which decides whether it can update itself.</summary>
public enum InstallKind { Installer, Portable, Linux, Development }

/// <summary>Finds, downloads and starts updates from this project's GitHub releases.</summary>
public sealed class Updater(HttpClient http, string downloadFolder)
{
    public const string Repository = "jjdelgado/Gitdrasil";
    public const string WebPage = $"https://github.com/{Repository}";
    private static readonly string DownloadPrefix = $"{WebPage}/releases/download/";

    public static HttpClient CreateHttpClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Gitdrasil-updater", "1"));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return http;
    }

    /// <summary>The newest release above the current version; betas and release candidates only when asked for.</summary>
    public async Task<Release?> FindAsync(AppVersion current, bool includePrereleases, CancellationToken ct = default)
    {
        using var r = await http.GetAsync($"https://api.github.com/repos/{Repository}/releases?per_page=30", ct).ConfigureAwait(false);
        r.EnsureSuccessStatusCode();
        await using var stream = await r.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return Pick(await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false), current, includePrereleases);
    }

    /// <summary>
    /// GitHub's own pre-release flag is not used: every 0.x release carries it. The version decides instead,
    /// so 0.1.4 counts as released and 0.1.5-rc.1 does not.
    /// </summary>
    public static Release? Pick(JsonDocument json, AppVersion current, bool includePrereleases)
    {
        Release? best = null;
        foreach (var e in json.RootElement.EnumerateArray())
        {
            if (e.TryGetProperty("draft", out var d) && d.GetBoolean()) continue;
            var tag = e.GetProperty("tag_name").GetString() ?? "";
            if (AppVersion.Parse(tag) is not { IsDevelopment: false } v || (v.IsPrerelease && !includePrereleases) || !(v > current)) continue;
            if (best != null && !(v > best.Version)) continue;
            var assets = e.TryGetProperty("assets", out var a)
                ? a.EnumerateArray().Select(x => new ReleaseAsset(x.GetProperty("name").GetString() ?? "",
                    x.GetProperty("browser_download_url").GetString() ?? "", x.TryGetProperty("size", out var s) ? s.GetInt64() : 0)).ToList()
                : [];
            best = new Release(v, tag, e.GetProperty("html_url").GetString() ?? $"https://github.com/{Repository}/releases", assets);
        }
        return best;
    }

    /// <summary>
    /// Downloads the installer and checks it against the release's SHA-256 list. Returns its path.
    /// Throws when anything does not match; a file that fails the check is deleted.
    /// </summary>
    public async Task<string> DownloadAsync(Release release, CancellationToken ct = default)
    {
        var installer = release.Installer ?? throw new InvalidOperationException("This release has no Windows installer");
        var sums = release.Checksums ?? throw new InvalidOperationException("This release has no checksums, so its installer cannot be checked");
        foreach (var asset in new[] { installer, sums })
            if (!asset.Url.StartsWith(DownloadPrefix, StringComparison.Ordinal) || asset.Name.IndexOfAny(['/', '\\']) >= 0 || asset.Name.Contains(".."))
                throw new InvalidOperationException("Unexpected download address: " + asset.Url);

        var expected = ParseChecksums(await http.GetStringAsync(sums.Url, ct).ConfigureAwait(false))
            .GetValueOrDefault(installer.Name) ?? throw new InvalidOperationException($"{installer.Name} is not in the checksum list");

        var folder = Path.Combine(downloadFolder, release.Version.ToString());
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, installer.Name);
        if (File.Exists(file) && await HashAsync(file, ct).ConfigureAwait(false) == expected) return file; // downloaded before

        var part = file + ".part";
        try
        {
            await using (var output = File.Create(part))
            await using (var input = await http.GetStreamAsync(installer.Url, ct).ConfigureAwait(false))
                await input.CopyToAsync(output, ct).ConfigureAwait(false);
            var actual = await HashAsync(part, ct).ConfigureAwait(false);
            if (actual != expected) throw new InvalidOperationException("The downloaded installer does not match its checksum, so it was deleted");
            File.Move(part, file, true);
            return file;
        }
        finally { if (File.Exists(part)) File.Delete(part); }
    }

    /// <summary>Removes downloads of other versions.</summary>
    public void CleanUp(AppVersion? keep)
    {
        if (!Directory.Exists(downloadFolder)) return;
        foreach (var d in Directory.GetDirectories(downloadFolder))
            if (Path.GetFileName(d) != keep?.ToString())
                try { Directory.Delete(d, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>Lines of `sha256sum` output: hash, space, then "*" or " ", then the file name.</summary>
    public static Dictionary<string, string> ParseChecksums(string text)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in text.Split('\n'))
        {
            var l = line.TrimEnd('\r');
            if (l.Length < 66 || l[64] != ' ') continue;
            var hash = l[..64].ToLowerInvariant();
            if (hash.All(char.IsAsciiHexDigit)) map[l[66..]] = hash;
        }
        return map;
    }

    private static async Task<string> HashAsync(string file, CancellationToken ct)
    {
        await using var s = File.OpenRead(file);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(s, ct).ConfigureAwait(false));
    }

    public static InstallKind DetectInstall(string appFolder, AppVersion? current)
    {
        if (current is null || current.IsDevelopment) return InstallKind.Development;
        if (!OperatingSystem.IsWindows()) return InstallKind.Linux;
        // Inno Setup leaves its uninstaller next to the program.
        return File.Exists(Path.Combine(appFolder, "unins000.exe")) ? InstallKind.Installer : InstallKind.Portable;
    }

    /// <summary>
    /// Arguments for a silent upgrade of the installed copy: for all users when it lives in Program Files
    /// (which asks for administrator rights), otherwise for this user only.
    /// </summary>
    public static IReadOnlyList<string> InstallerArguments(string appFolder, bool relaunch)
    {
        static string Norm(string p) => Path.GetFullPath(p).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        var programFiles = new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }
            .Select(Environment.GetFolderPath).Where(p => p != "").Select(Norm);
        var allUsers = programFiles.Any(p => Norm(appFolder).StartsWith(p, StringComparison.OrdinalIgnoreCase));
        List<string> args = ["/SILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/CLOSEAPPLICATIONS", allUsers ? "/ALLUSERS" : "/CURRENTUSER"];
        if (relaunch) args.Add("/RELAUNCH=1");
        return args;
    }

    /// <summary>Starts the installer; the app should exit right after, so the files can be replaced.</summary>
    public static void StartInstaller(string installer, IReadOnlyList<string> args)
    {
        var psi = new ProcessStartInfo(installer) { UseShellExecute = true, Arguments = string.Join(' ', args) };
        Process.Start(psi)?.Dispose();
    }
}

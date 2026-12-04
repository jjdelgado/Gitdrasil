using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Gitdrasil.Core;
using Xunit;

namespace Gitdrasil.Tests;

/// <summary>Answers requests from a table, as GitHub would. Anything else is a 404.</summary>
public sealed class FakeHttp : HttpMessageHandler
{
    public Dictionary<string, byte[]> Responses { get; } = [];
    public List<string> Requested { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var url = request.RequestUri!.ToString();
        Requested.Add(url);
        return Task.FromResult(Responses.TryGetValue(url, out var body)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
            : new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    public const string ReleasesUrl = "https://api.github.com/repos/jjdelgado/Gitdrasil/releases?per_page=30";
    public static string Download(string tag, string file) => $"https://github.com/jjdelgado/Gitdrasil/releases/download/{tag}/{file}";

    /// <summary>A release with an installer and a checksum list (correct unless told otherwise).</summary>
    public object AddRelease(string version, byte[]? installer = null, string? checksumFor = null, bool draft = false)
    {
        var tag = "v" + version;
        var name = $"Gitdrasil-{version}-win-x64-setup.exe";
        installer ??= Encoding.UTF8.GetBytes("installer " + version);
        Responses[Download(tag, name)] = installer;
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(checksumFor ?? Encoding.UTF8.GetString(installer))));
        Responses[Download(tag, "SHA256SUMS.txt")] = Encoding.UTF8.GetBytes($"{hash}  {name}\nabc  other.zip\n");
        return new
        {
            tag_name = tag, draft, prerelease = true, html_url = "https://github.com/jjdelgado/Gitdrasil/releases/tag/" + tag,
            assets = new[]
            {
                new { name, browser_download_url = Download(tag, name), size = (long)installer.Length },
                new { name = "SHA256SUMS.txt", browser_download_url = Download(tag, "SHA256SUMS.txt"), size = 100L },
            },
        };
    }

    public void SetReleases(params object[] releases) => Responses[ReleasesUrl] = JsonSerializer.SerializeToUtf8Bytes(releases);
}

public sealed class UpdatesTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("gitdrasil-updates-").FullName;
    private readonly FakeHttp _http = new();
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private Updater Make() => new(new HttpClient(_http), _dir);
    private static AppVersion V(string s) => AppVersion.Parse(s)!;

    [Fact]
    public void Versions_sort_like_semantic_versions()
    {
        string[] ordered = ["0.1.3", "0.1.4-beta.1", "0.1.4-beta.2", "0.1.4-rc.1", "0.1.4-rc.2", "0.1.4", "0.1.10", "0.2.0", "1.0.0"];
        for (var i = 1; i < ordered.Length; i++) Assert.True(V(ordered[i]) > V(ordered[i - 1]), $"{ordered[i]} > {ordered[i - 1]}");
        Assert.Equal("0.1.4-rc.1", V("v0.1.4-rc.1+abc").ToString());
        Assert.True(V("0.1.0-dev").IsDevelopment);
        Assert.True(V("0.1.5-ci.feature-x.12").IsDevelopment);
        Assert.False(V("0.1.5-rc.1").IsDevelopment);
        Assert.Null(AppVersion.Parse("latest"));
        Assert.Null(AppVersion.Parse("1.2"));
    }

    [Fact]
    public async Task Finds_the_newest_release_and_only_offers_betas_when_asked()
    {
        _http.SetReleases(_http.AddRelease("0.1.6-rc.1"), _http.AddRelease("0.1.7", draft: true), _http.AddRelease("0.1.5"),
            _http.AddRelease("0.1.4"), _http.AddRelease("0.1.2"));
        Assert.Equal("0.1.5", (await Make().FindAsync(V("0.1.3"), false))!.Version.ToString());
        Assert.Equal("0.1.6-rc.1", (await Make().FindAsync(V("0.1.3"), true))!.Version.ToString());
        Assert.Null(await Make().FindAsync(V("0.1.5"), false));
        Assert.Equal("0.1.5", (await Make().FindAsync(V("0.1.5-rc.2"), false))!.Version.ToString()); // an rc moves on to its release
    }

    [Fact]
    public async Task Download_is_checked_against_the_checksum_list()
    {
        _http.SetReleases(_http.AddRelease("0.1.5"));
        var release = (await Make().FindAsync(V("0.1.4"), false))!;
        var file = await Make().DownloadAsync(release);
        Assert.Equal("installer 0.1.5", File.ReadAllText(file));
        Assert.Equal(Path.Combine(_dir, "0.1.5", "Gitdrasil-0.1.5-win-x64-setup.exe"), file);

        _http.Requested.Clear();
        Assert.Equal(file, await Make().DownloadAsync(release)); // already there and still matching: not downloaded again
        Assert.DoesNotContain(_http.Requested, u => u.EndsWith(".exe"));
    }

    [Fact]
    public async Task A_download_that_does_not_match_is_deleted_and_never_offered()
    {
        _http.SetReleases(_http.AddRelease("0.1.5", checksumFor: "something else"));
        var release = (await Make().FindAsync(V("0.1.4"), false))!;
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => Make().DownloadAsync(release));
        Assert.Contains("does not match", e.Message);
        Assert.Empty(Directory.GetFiles(_dir, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Downloads_only_come_from_this_projects_releases()
    {
        var release = new Release(V("0.1.5"), "v0.1.5", "https://example.invalid",
        [
            new("Gitdrasil-0.1.5-win-x64-setup.exe", "https://example.invalid/Gitdrasil-0.1.5-win-x64-setup.exe", 10),
            new("SHA256SUMS.txt", FakeHttp.Download("v0.1.5", "SHA256SUMS.txt"), 10),
        ]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Make().DownloadAsync(release));
        Assert.Empty(_http.Requested);
    }

    [Fact]
    public void Checksum_lists_are_read_in_text_and_binary_form()
    {
        var a = new string('a', 64);
        var b = new string('B', 64);
        var map = Updater.ParseChecksums($"{a}  one.exe\r\n{b} *two.zip\nnot a line\n");
        Assert.Equal(a, map["one.exe"]);
        Assert.Equal(new string('b', 64), map["two.zip"]);
        Assert.Equal(2, map.Count);
    }

    [Fact]
    public void Installer_runs_silently_for_the_same_users_as_before()
    {
        var mine = Updater.InstallerArguments(Path.Combine(_dir, "Programs", "Gitdrasil"), relaunch: true);
        Assert.Equal(["/SILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/CLOSEAPPLICATIONS", "/CURRENTUSER", "/RELAUNCH=1"], mine);
        if (OperatingSystem.IsWindows())
        {
            var all = Updater.InstallerArguments(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Gitdrasil"), relaunch: false);
            Assert.Contains("/ALLUSERS", all);
            Assert.DoesNotContain("/RELAUNCH=1", all);
        }
    }

    [Fact]
    public void Install_kind_follows_the_build_and_the_uninstaller()
    {
        Assert.Equal(InstallKind.Development, Updater.DetectInstall(_dir, V("0.1.0-dev")));
        Assert.Equal(InstallKind.Development, Updater.DetectInstall(_dir, null));
        var expected = OperatingSystem.IsWindows() ? InstallKind.Portable : InstallKind.Linux;
        Assert.Equal(expected, Updater.DetectInstall(_dir, V("0.1.4")));
        File.WriteAllText(Path.Combine(_dir, "unins000.exe"), "");
        Assert.Equal(OperatingSystem.IsWindows() ? InstallKind.Installer : InstallKind.Linux, Updater.DetectInstall(_dir, V("0.1.4")));
    }
}

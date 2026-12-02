using System.Net;
using System.Text;
using Gitdrasil.Core;
using Xunit;

namespace Gitdrasil.Tests;

public sealed class FeatureTests : IDisposable
{
    private readonly Sandbox _s = new();
    public void Dispose() => _s.Dispose();

    // ---- new branch ----

    [Fact]
    public async Task New_branch_keeps_changes_and_tracks_nothing()
    {
        var d = _s.Clone("r"); Sandbox.Write(d, "file.txt", "wip");
        Assert.Equal(OpResult.Ok("Created feature/new"), await _s.Repo(d).CreateBranchAsync("feature/new"));
        var st = (await _s.Repo(d).GetStatusAsync()).Status!;
        Assert.Equal(("feature/new", null, 1), (st.Branch, st.Upstream, st.Unstaged));
    }

    [Theory]
    [InlineData("feature/a")]           // local
    [InlineData("FEATURE/A")]           // differs only in case
    [InlineData("feature/remote-only")] // only on the server
    public async Task New_branch_refuses_existing_names(string name)
    {
        var d = _s.Clone("r");
        Assert.Equal(Outcome.Failed, (await _s.Repo(d).CreateBranchAsync(name)).Outcome);
        Assert.Equal("master", _s.Head(d));
    }

    [Theory]
    [InlineData("feature/TT-1", true)]
    [InlineData("", false)]
    [InlineData("-f", false)]
    [InlineData("@{-1}", false)]
    [InlineData("HEAD", false)]
    [InlineData("a b", false)]
    [InlineData("a..b", false)]
    public async Task Branch_names_are_validated(string name, bool ok) =>
        Assert.Equal(ok, await GitRepo.CheckBranchNameAsync(Sandbox.Runner, _s.Work, name) == null);

    // ---- remotes and accounts ----

    [Theory]
    [InlineData("https://github.com/o/r.git", "GitHub", "o/r", "https://github.com")]
    [InlineData("git@github.com:o/r.git", "GitHub", "o/r", "https://github.com")]
    [InlineData("https://contoso@dev.azure.com/contoso/P/_git/r", "Azure DevOps", "contoso / P / r", "azure:contoso")]
    [InlineData("git@ssh.dev.azure.com:v3/o/p/r", "Azure DevOps", "o / p / r", "azure:o")]
    [InlineData("https://org.visualstudio.com/p/_git/r", "Azure DevOps", "org / p / r", "azure:org")]
    [InlineData("https://gitlab.com/g/sub/r.git", "GitLab", "g/sub/r", "https://gitlab.com")]
    [InlineData("https://gitlab.example.com/g/r.git", "GitLab", "g/r", "https://gitlab.example.com")]
    [InlineData("https://me@bitbucket.org/team/r.git", "Bitbucket", "team/r", "https://bitbucket.org")]
    [InlineData("git@bitbucket.org:team/r.git", "Bitbucket", "team/r", null)] // keys, not accounts
    [InlineData("https://codeberg.org/o/r", "Gitea", "o/r", "https://codeberg.org")]
    [InlineData("https://git.example.com:8443/r", "Other (git.example.com:8443)", "r", "https://git.example.com:8443")]
    [InlineData("ssh://git@gitlab.example.com/g/r", "GitLab", "g/r", null)]
    [InlineData("git@gitlab.example.com:g/r", "GitLab", "g/r", null)]
    [InlineData("C:\\repos\\r", "Other (folder)", "C:\\repos\\r", null)]
    [InlineData("", "Local only", "No remote", null)]
    public void Remotes_are_recognised(string url, string title, string detail, string? connection)
    {
        var r = RemoteInfo.FromUrl(url);
        Assert.Equal((title, detail, connection), (r.Title, r.Detail, r.Connection?.Key));
    }

    [Theory]
    [InlineData("https://me@bitbucket.org/t/r.git", "me")]
    [InlineData("https://contoso@dev.azure.com/contoso/P/_git/r", "")] // the organisation, not a person
    [InlineData("https://dev.azure.com/contoso/P/_git/r", "")]
    [InlineData("https://a%40b.example@git.example.com/r", "a@b.example")]
    public void User_names_in_remote_urls_are_read(string url, string user) => Assert.Equal(user, RemoteInfo.FromUrl(url).User);

    [Fact]
    public async Task Known_accounts_come_from_git_settings_and_remote_urls()
    {
        var d = _s.Clone("r");
        _s.Git(d, "config", "credential.https://git.example.com.username", "bob");
        _s.Git(d, "config", "credential.azrepos:org/contoso.username", "carol@example.com");
        _s.Git(d, "config", "credential.https://elsewhere.example.username", "dave");
        Connection[] cs = [Connection.FromKey("https://git.example.com")!, Connection.FromKey("azure:contoso")!];
        var found = await KnownAccounts.FindAsync(Sandbox.Runner, cs, [RemoteInfo.FromUrl("https://alice@git.example.com/r")], d);
        Assert.Equal(["alice", "bob"], found["https://git.example.com"]);
        Assert.Contains("carol@example.com", found["azure:contoso"]);
        Assert.DoesNotContain(found.Values, v => v.Contains("dave"));
    }

    [Fact]
    public void Passwords_in_remote_urls_are_never_shown() =>
        Assert.Equal("https://me@git.example.com/r", RemoteInfo.FromUrl("https://me:s3cret@git.example.com/r").SafeUrl);

    [Theory]
    [InlineData("azure:contoso", "credential.azrepos:org/contoso.username", "Azure DevOps · contoso")]
    [InlineData("https://github.com", "credential.https://github.com.username", "GitHub")]
    [InlineData("https://gitlab.example.com", "credential.https://gitlab.example.com.username", "GitLab · gitlab.example.com")]
    [InlineData("https://bitbucket.org", "credential.https://bitbucket.org.username", "Bitbucket")]
    [InlineData("https://git.example.com:8443", "credential.https://git.example.com:8443.username", "git.example.com:8443")]
    public void Connections_map_to_the_credential_setting(string key, string config, string title)
    {
        var c = Connection.FromKey(key)!;
        Assert.Equal((config, title), (c.ConfigKey, c.Title));
    }

    [Theory]
    [InlineData("core.sshCommand")]                // any other setting could run commands
    [InlineData("https://h.example/x")]
    [InlineData("https://u@h.example")]
    [InlineData("azure:a/b")]
    [InlineData("azure:a b")]
    [InlineData("azure:")]
    [InlineData("https://h.example\"x")]
    public void Preferences_cannot_name_other_settings(string key) => Assert.Null(Connection.FromKey(key));

    [Fact]
    public async Task Chosen_account_reaches_the_credential_helper()
    {
        var d = _s.Clone("r");
        _s.Git(d, "config", "--add", "credential.helper", "");
        // Answers with the user name git asked about, so the test can see which account was requested.
        _s.Git(d, "config", "--add", "credential.helper", "!f() { while read l; do case \"$l\" in username=*) echo \"password=for-${l#username=}\";; esac; done; }; f");
        var git = new GitRunner { ConfigOverrides = [KeyValuePair.Create("credential.https://example.com.username", "alice")] };
        var q = "protocol=https\nhost=example.com\npath=o/r\n\n";
        var r = await git.RunAsync(d, ["credential", "fill"], input: q);
        Assert.Contains("password=for-alice", r.StdOut);
        r = await new GitRunner().RunAsync(d, ["credential", "fill"], input: q);
        Assert.False(r.Ok); // without a choice, git has no user name and cannot ask here
    }

    // ---- git location ----

    [Fact]
    public void Git_is_found_from_executable_folder_or_install_root()
    {
        var exe = GitLocator.Detect()!;
        Assert.True(File.Exists(exe));
        Assert.Equal(exe, GitLocator.Resolve(exe));
        Assert.Equal(exe, GitLocator.Resolve($"\"{Path.GetDirectoryName(exe)}\""));
        if (Path.GetFileName(Path.GetDirectoryName(exe)) is "cmd" or "bin")
            Assert.NotNull(GitLocator.Resolve(Path.GetDirectoryName(Path.GetDirectoryName(exe))!));
        Assert.Null(GitLocator.Resolve(_s.Work));
        Assert.Null(GitLocator.Resolve("git"));
        var other = Path.Combine(_s.Work, "other.exe"); File.WriteAllText(other, "");
        Assert.Null(GitLocator.Resolve(other));
    }

    [Fact]
    public async Task Missing_git_is_an_error_and_does_not_throw()
    {
        var r = await new GitRunner { Executable = null }.RunAsync(_s.Work, ["status"]);
        Assert.Contains("not found", r.Message);
    }

    // ---- pull requests ----

    [Theory]
    [InlineData("https://github.com/o/r.git", "https://api.github.com/repos/o/r/pulls?state=open&base=develop&per_page=100")]
    [InlineData("git@github.com:o/r.git", "https://api.github.com/repos/o/r/pulls?state=open&base=develop&per_page=100")]
    [InlineData("https://u@dev.azure.com/o/My%20P/_git/r", "https://dev.azure.com/o/My%20P/_apis/git/repositories/r/pullrequests?")]
    [InlineData("https://dev.azure.com/o/_git/r", "https://dev.azure.com/o/r/_apis/git/repositories/r/pullrequests?")]
    [InlineData("git@ssh.dev.azure.com:v3/o/p/r", "https://dev.azure.com/o/p/_apis/git/repositories/r/pullrequests?")]
    [InlineData("https://o.visualstudio.com/DefaultCollection/p/_git/r", "https://o.visualstudio.com/p/_apis/git/repositories/r/pullrequests?")]
    public void Remote_urls_map_to_the_right_api(string url, string api) =>
        Assert.StartsWith(api, RemoteRepo.Parse(url)!.ApiUrl("develop"));

    [Theory]
    [InlineData("http://github.com/o/r")]          // would expose the sign-in
    [InlineData("https://notgithub.com/o/r")]
    [InlineData("https://dev.azure.com.evil.test/o/p/_git/r")]
    [InlineData("https://github.com/o%0Ahost=evil/r")] // would inject a line into the credential query
    [InlineData("https://u%0Ahost=evil@github.com/o/r")]
    [InlineData("C:\\repos\\r")]
    [InlineData("")]
    public void Other_remotes_are_not_queried(string url) => Assert.Null(RemoteRepo.Parse(url));

    private sealed class FakeHttp(Func<HttpRequestMessage, HttpResponseMessage> f) : HttpMessageHandler
    {
        public List<(string Url, string? Auth)> Calls { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage m, CancellationToken ct)
        {
            lock (Calls) Calls.Add((m.RequestUri!.AbsoluteUri, m.Headers.Authorization?.ToString()));
            return Task.FromResult(f(m));
        }
    }

    private static HttpResponseMessage Json(string s) => new(HttpStatusCode.OK) { Content = new StringContent(s) };

    private async Task<(PullRequestResult Result, FakeHttp Http)> Query(string url, Func<HttpRequestMessage, HttpResponseMessage> f, bool signedIn = true)
    {
        var d = _s.Clone("r"); _s.Git(d, "remote", "set-url", "origin", url);
        var http = new FakeHttp(f);
        var client = new PullRequestClient((_, _, _) => Task.FromResult<(string, string)?>(signedIn ? ("u", "secret") : null), http);
        return (await client.GetAsync(_s.Repo(d), ["develop"], default), http);
    }

    private static string GitHubPr(int n, string head, int repo = 1) =>
        """{"number":N,"title":"tN","head":{"ref":"HEAD","repo":{"id":REPO}},"base":{"repo":{"id":1}}}"""
            .Replace("N,", n + ",").Replace("tN", "t" + n).Replace("HEAD", head).Replace("REPO", repo.ToString());

    [Fact]
    public async Task GitHub_pull_requests_are_read_and_forks_are_not_mistaken_for_own_branches()
    {
        var (r, http) = await Query("https://github.com/o/r", _ => Json($"[{GitHubPr(7, "feature/a")},{GitHubPr(8, "master", 2)},"
            + """{"number":9,"title":"x","head":{"ref":"y","repo":null},"base":{"repo":{"id":1}}}]"""));
        Assert.Null(r.Error);
        Assert.Equal([new(7, "t7", "feature/a", "develop", "https://github.com/o/r/pull/7")], r.Items.Take(1));
        Assert.All(r.Items.Skip(1), p => Assert.Null(p.Head));
        Assert.Equal("Bearer secret", http.Calls.Single().Auth);
    }

    [Fact]
    public async Task GitHub_results_are_paged()
    {
        var full = "[" + string.Join(",", Enumerable.Range(1, 100).Select(i => GitHubPr(i, "b" + i))) + "]";
        var (r, _) = await Query("https://github.com/o/r", m => Json(m.RequestUri!.Query.Contains("&page=2") ? $"[{GitHubPr(101, "last")}]" : full));
        Assert.Equal(101, r.Items.Count);
    }

    [Fact]
    public async Task Azure_pull_requests_are_read()
    {
        var (r, http) = await Query("https://dev.azure.com/o/My%20P/_git/r", _ => Json(
            """{"value":[{"pullRequestId":5,"title":"t","sourceRefName":"refs/heads/feature/a"},{"pullRequestId":6,"title":"t","sourceRefName":"refs/heads/feature/a","forkSource":{"name":"x"}}]}"""));
        Assert.Equal(new PullRequest(5, "t", "feature/a", "develop", "https://dev.azure.com/o/My%20P/_git/r/pullrequest/5"), r.Items[0]);
        Assert.Null(r.Items[1].Head);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("u:secret")), http.Calls.Single().Auth);
        Assert.Contains("targetRefName=refs%2Fheads%2Fdevelop", http.Calls[0].Url);
    }

    [Fact]
    public async Task Redirects_never_take_the_sign_in_to_another_host()
    {
        var (r, http) = await Query("https://github.com/o/r", _ => new(HttpStatusCode.MovedPermanently) { Headers = { Location = new("https://evil.test/x") } });
        Assert.NotNull(r.Error);
        Assert.Single(http.Calls);
    }

    [Theory]
    [InlineData(203)]
    [InlineData(302)]
    [InlineData(401)]
    [InlineData(404)]
    [InlineData(500)]
    public async Task Server_refusals_are_unknown_rather_than_no_pull_requests(int code) =>
        Assert.NotNull((await Query("https://dev.azure.com/o/p/_git/r", _ => new((HttpStatusCode)code))).Result.Error);

    [Fact]
    public async Task Odd_answers_and_missing_sign_in_are_unknown()
    {
        Assert.NotNull((await Query("https://github.com/o/r", _ => Json("<html>"))).Result.Error);
        var (r, http) = await QueryAgain();
        Assert.Contains("Sign-in needed", r.Error);
        Assert.Empty(http.Calls);

        async Task<(PullRequestResult, FakeHttp)> QueryAgain()
        {
            var h = new FakeHttp(_ => Json("[]"));
            var c = new PullRequestClient((_, _, _) => Task.FromResult<(string, string)?>(null), h);
            return (await c.GetAsync(_s.Repo(Path.Combine(_s.Work, "r")), ["develop"], default), h);
        }
    }

    [Fact]
    public async Task Credential_comes_from_the_git_helper()
    {
        var d = _s.Clone("r");
        _s.Git(d, "config", "--add", "credential.helper", "");
        _s.Git(d, "config", "--add", "credential.helper", "!f() { echo username=me; echo password=a=b; }; f");
        Assert.Equal(("me", "a=b"), await _s.Repo(d).GetCredentialAsync(RemoteRepo.Parse("https://github.com/o/r")!.CredentialQuery, default));
        _s.Git(d, "config", "--unset-all", "credential.helper"); _s.Git(d, "config", "credential.helper", "");
        Assert.Null(await _s.Repo(d).GetCredentialAsync(RemoteRepo.Parse("https://github.com/o/r")!.CredentialQuery, default));
    }
}

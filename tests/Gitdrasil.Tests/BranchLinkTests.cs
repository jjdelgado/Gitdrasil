using Gitdrasil.Core;
using Xunit;

namespace Gitdrasil.Tests;

public sealed class BranchLinkTests : IDisposable
{
    private readonly Sandbox _s = new();
    public void Dispose() => _s.Dispose();

    [Theory]
    [InlineData("https://github.com/o/r.git", "feature/x", "https://github.com/o/r/tree/feature/x")]
    [InlineData("git@github.com:o/r.git", "fix #1", "https://github.com/o/r/tree/fix%20%231")]
    [InlineData("https://github.example.com/o/r", "main", "https://github.example.com/o/r/tree/main")]
    [InlineData("https://dev.azure.com/org/proj/_git/repo", "feature/x", "https://dev.azure.com/org/proj/_git/repo?version=GBfeature%2Fx")]
    [InlineData("git@ssh.dev.azure.com:v3/org/proj/repo", "main", "https://dev.azure.com/org/proj/_git/repo?version=GBmain")]
    [InlineData("https://gitlab.com/group/sub/r.git", "feature/x", "https://gitlab.com/group/sub/r/-/tree/feature/x")]
    [InlineData("ssh://git@gitlab.example.com:2222/g/r.git", "a", "https://gitlab.example.com/g/r/-/tree/a")]
    [InlineData("https://gitlab.example.com:8443/g/r.git", "a", "https://gitlab.example.com:8443/g/r/-/tree/a")]
    [InlineData("git@bitbucket.org:team/r.git", "feature/x", "https://bitbucket.org/team/r/branch/feature/x")]
    [InlineData("https://bitbucket.example.com/scm/PRJ/r.git", "feature/x", "https://bitbucket.example.com/projects/PRJ/repos/r/browse?at=refs%2Fheads%2Ffeature%2Fx")]
    [InlineData("https://codeberg.org/o/r.git", "dev", "https://codeberg.org/o/r/src/branch/dev")]
    public void Branch_pages_per_service(string remote, string branch, string page) => Assert.Equal(page, BranchLinks.For(remote, branch));

    [Theory]
    [InlineData("git@github.com:o/r.git", "https://github.com/o/r")]
    [InlineData("https://dev.azure.com/org/proj/_git/repo", "https://dev.azure.com/org/proj/_git/repo")]
    [InlineData("https://gitlab.com/group/sub/r.git", "https://gitlab.com/group/sub/r")]
    [InlineData("https://bitbucket.example.com/scm/PRJ/r.git", "https://bitbucket.example.com/projects/PRJ/repos/r/browse")]
    [InlineData("https://codeberg.org/o/r.git", "https://codeberg.org/o/r")]
    public void Repository_pages_per_service(string remote, string page) => Assert.Equal(page, BranchLinks.Home(remote));

    [Theory]
    [InlineData("C:/repos/server", "main")]
    [InlineData("https://git.example.com/o/r.git", "main")] // unknown service
    [InlineData("https://github.com/o/r.git", "")]
    [InlineData("https://gitlab.com/", "main")] // no repository path
    public void No_page_without_a_known_service(string remote, string branch) => Assert.Null(BranchLinks.For(remote, branch));

    [Fact]
    public async Task Local_branches_link_to_their_upstream_and_remote_branches_to_their_remote()
    {
        var d = _s.Clone("r");
        _s.Git(d, "remote", "add", "fork", "git@gitlab.com:me/r.git");
        _s.Git(d, "remote", "set-url", "origin", "https://github.com/o/r.git");
        _s.Git(d, "branch", "--set-upstream-to", "origin/feature/remote-only", "feature/a"); // pushed under another name
        _s.Git(d, "branch", "mine");
        var repo = _s.Repo(d);

        Assert.Equal(("https://github.com/o/r/tree/feature/remote-only", null), await repo.GetBranchWebUrlAsync(new Branch("feature/a", "feature/a", false, false)));
        Assert.Equal(("https://github.com/o/r/tree/feature/a", null),
            await repo.GetBranchWebUrlAsync(new Branch("origin/feature/a", "feature/a", true, false)));
        _s.Git(d, "update-ref", "refs/remotes/fork/x/y", "HEAD");
        Assert.Equal(("https://gitlab.com/me/r/-/tree/x/y", null), await repo.GetBranchWebUrlAsync(new Branch("fork/x/y", "x/y", true, false)));

        var (url, problem) = await repo.GetBranchWebUrlAsync(new Branch("mine", "mine", false, false));
        Assert.Null(url);
        Assert.Equal("mine is not on a remote yet: push it first", problem);
        // The repository menu: the current branch where it is pushed, otherwise the repository.
        Assert.Equal(("https://github.com/o/r/tree/master", null), await repo.GetRepoWebUrlAsync());
        _s.Git(d, "checkout", "-q", "mine");
        Assert.Equal(("https://github.com/o/r", null), await repo.GetRepoWebUrlAsync());
        _s.Git(d, "checkout", "-q", "--detach");
        Assert.Equal(("https://github.com/o/r", null), await repo.GetRepoWebUrlAsync());
        _s.Git(d, "checkout", "-q", "master");

        _s.Git(d, "remote", "set-url", "origin", "C:/somewhere/else");
        Assert.StartsWith("No web page is known for origin", (await repo.GetBranchWebUrlAsync(new Branch("master", "master", false, true))).Problem);
        Assert.StartsWith("No web page is known for", (await repo.GetRepoWebUrlAsync()).Problem);
    }
}

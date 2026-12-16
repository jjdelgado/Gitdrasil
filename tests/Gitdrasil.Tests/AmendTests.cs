using Gitdrasil.Core;
using Xunit;

namespace Gitdrasil.Tests;

public sealed class AmendTests : IDisposable
{
    private readonly Sandbox _s = new();
    public void Dispose() => _s.Dispose();

    private string Repo()
    {
        var d = _s.Clone("r");
        foreach (var (k, v) in new[] { ("user.name", "t"), ("user.email", "t@example.invalid"), ("commit.gpgsign", "false") }) _s.Git(d, "config", k, v);
        return d;
    }

    [Fact]
    public async Task Amending_replaces_the_message_and_adds_the_staged_files()
    {
        var d = Repo();
        _s.Commit(d, "a.txt", "a");
        var parent = _s.Git(d, "rev-parse", "HEAD~1");
        var tree = new WorkingTree(d, Sandbox.Runner);

        var r = await tree.CommitAsync("  Better message\n\nWith a body  ", amend: true);
        Assert.Equal(Outcome.Success, r.Outcome);
        Assert.StartsWith("Amended ", r.Message);
        Assert.Equal("Better message\n\nWith a body", _s.Git(d, "log", "-1", "--format=%B"));
        Assert.Equal(parent, _s.Git(d, "rev-parse", "HEAD~1")); // replaced, not added

        Sandbox.Write(d, "b.txt", "b");
        _s.Git(d, "add", "b.txt");
        await tree.CommitAsync("Better message", amend: true);
        Assert.Equal(["a.txt", "b.txt"], _s.Git(d, "show", "--name-only", "--format=", "HEAD").Split('\n'));
        Assert.Equal(parent, _s.Git(d, "rev-parse", "HEAD~1"));
    }

    [Fact]
    public async Task The_last_commit_says_where_it_is_pushed()
    {
        var d = Repo();
        var tree = new WorkingTree(d, Sandbox.Runner);
        var last = await tree.GetLastCommitAsync();
        Assert.Equal("1", last!.Message);
        Assert.True(last.IsPushed);
        Assert.Contains("origin/master", last.PushedTo); // the first commit is on every branch of the server
        Assert.DoesNotContain("origin", last.PushedTo); // origin/HEAD, which git shortens to "origin"
        Assert.DoesNotContain("origin/HEAD", last.PushedTo);

        _s.Commit(d, "a.txt", "a");
        last = await tree.GetLastCommitAsync();
        Assert.Equal(("local", false), (last!.Message, last.IsPushed));

        var empty = Path.Combine(_s.Work, "empty");
        Directory.CreateDirectory(empty);
        _s.Git(empty, "init", "-q");
        Assert.Null(await new WorkingTree(empty, Sandbox.Runner).GetLastCommitAsync());
    }
}

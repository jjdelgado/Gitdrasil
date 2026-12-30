using System.Net;
using System.Net.Sockets;
using Gitdrasil.Core;
using Xunit;

namespace Gitdrasil.Tests;

public sealed class CloneTests : IDisposable
{
    private readonly Sandbox _s = new();
    public void Dispose() => _s.Dispose();
    private string Server(string name) => Path.Combine(_s.Work, "..", "server-" + name);

    [Theory]
    [InlineData("https://github.com/o/repo.git", "repo")]
    [InlineData("  git clone https://github.com/o/repo/ ", "repo")]
    [InlineData("\"git@github.com:o/my.repo.git\"", "my.repo")]
    [InlineData("git@host:repo", "repo")]
    [InlineData("https://org@dev.azure.com/org/My%20Project/_git/My%20Repo", "My Repo")]
    [InlineData("git@ssh.dev.azure.com:v3/org/P/repo", "repo")]
    [InlineData(@"C:\code\repo\.git", "repo")]
    [InlineData("/srv/git/repo.git/", "repo")]
    [InlineData("https://example.com/a%2Fb", "a%2Fb")]
    [InlineData("https://github.com", "")]
    [InlineData("", "")]
    public void The_name_comes_from_the_address(string url, string name) => Assert.Equal(name, CloneRequest.NameFromUrl(url));

    [Fact]
    public void Requests_that_cannot_work_say_why()
    {
        var full = _s.Clone("full");
        Directory.CreateDirectory(Path.Combine(_s.Work, "empty"));
        string? P(string url, string folder, string name) => new CloneRequest(url, folder, name).Problem();
        Assert.Null(P("u", _s.Work, "new"));
        Assert.Null(P("u", _s.Work, "empty"));
        Assert.Null(P("u", Path.Combine(_s.Work, "not", "there", "yet"), "new"));
        Assert.Contains("not empty", P("u", _s.Work, "full"));
        Assert.Contains("already exists", P("u", full, "file.txt"));
        foreach (var bad in new[] { "", "..", ".", "a/b", "a\\b", "end." }) Assert.NotNull(P("u", _s.Work, bad));
        Assert.NotNull(P("", _s.Work, "new"));
        Assert.NotNull(P("--upload-pack=x", _s.Work, "new"));
        Assert.NotNull(P("u", "", "new"));
        Assert.NotNull(P("u", "relative", "new"));
    }

    [Fact]
    public async Task Clones_with_progress_into_a_folder_that_does_not_exist_yet()
    {
        _s.Clone("r");
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var c = new CloneRequest(new Uri(Path.GetFullPath(Server("r"))).AbsoluteUri, Path.Combine(_s.Work, "deep er", "x"), "copy");
        var r = await c.RunAsync(Sandbox.Runner, false, default, lines.Enqueue);
        Assert.Equal((Outcome.Success, "Cloned"), (r.Outcome, r.Message));
        Assert.Equal("master", _s.Head(c.Target));
        Assert.Equal("1", File.ReadAllText(Path.Combine(c.Target, "file.txt")));
        Assert.Contains(lines, l => l.StartsWith("Receiving objects: 100%"));
        Assert.DoesNotContain(lines, l => l.Contains('\r') || l.StartsWith("Cloning"));
        Assert.DoesNotContain("gc.auto", File.ReadAllText(Path.Combine(c.Target, ".git", "config")));
    }

    [Fact]
    public async Task A_failure_leaves_nothing_and_shows_only_what_went_wrong()
    {
        var c = new CloneRequest(Path.Combine(_s.Work, "nothing-here"), _s.Work, "new");
        var r = await c.RunAsync(Sandbox.Runner, false, default);
        Assert.Equal(Outcome.Failed, r.Outcome);
        Assert.StartsWith("fatal:", r.Message);
        Assert.False(Directory.Exists(c.Target));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancelling_removes_the_unfinished_clone(bool folderExists)
    {
        using var silent = new TcpListener(IPAddress.Loopback, 0); // accepts, and never answers
        silent.Start();
        var c = new CloneRequest($"http://127.0.0.1:{((IPEndPoint)silent.LocalEndpoint).Port}/r.git", _s.Work, "new");
        if (folderExists) Directory.CreateDirectory(c.Target);
        using var cts = new CancellationTokenSource();
        var run = c.RunAsync(Sandbox.Runner, false, cts.Token);
        for (var i = 0; i < 500 && !File.Exists(Path.Combine(c.Target, ".git", "HEAD")); i++) await Task.Delay(20);
        Assert.True(File.Exists(Path.Combine(c.Target, ".git", "HEAD")));
        cts.Cancel();
        Assert.Equal((Outcome.Skipped, "Cancelled"), ((await run).Outcome, (await run).Message));
        Assert.Equal(folderExists, Directory.Exists(c.Target));
        if (folderExists) Assert.Empty(Directory.EnumerateFileSystemEntries(c.Target));
    }

    [Fact]
    public async Task A_server_that_wants_a_sign_in_is_recognised_and_passwords_are_not_shown()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    using var client = await server.AcceptTcpClientAsync();
                    var stream = client.GetStream();
                    _ = await stream.ReadAsync(new byte[8192]);
                    await stream.WriteAsync("HTTP/1.1 401 Unauthorized\r\nWWW-Authenticate: Basic realm=\"x\"\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray());
                }
            }
            catch (Exception e) when (e is SocketException or IOException or ObjectDisposedException) { }
        });
        var port = ((IPEndPoint)server.LocalEndpoint).Port;
        var runner = new GitRunner { ConfigOverrides = [KeyValuePair.Create("credential.helper", "")] }; // not this machine's
        var r = await new CloneRequest($"http://127.0.0.1:{port}/r.git", _s.Work, "new").RunAsync(runner, false, default);
        Assert.Equal(Outcome.NeedsSignIn, r.Outcome);
        r = await new CloneRequest($"http://bob:hunter2@127.0.0.1:{port}/r.git", _s.Work, "new").RunAsync(runner, false, default);
        Assert.Equal(Outcome.NeedsSignIn, r.Outcome);
        Assert.DoesNotContain("hunter2", r.Message);
    }
}

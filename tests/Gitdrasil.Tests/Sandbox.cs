using Gitdrasil.Core;

[assembly: Xunit.CollectionBehavior(DisableTestParallelization = true)]

namespace Gitdrasil.Tests;

/// <summary>A temp folder with bare "servers" and clones of them. Never touches real repositories.</summary>
public sealed class Sandbox : IDisposable
{
    public static readonly GitRunner Runner = new();
    private readonly string _root = Directory.CreateTempSubdirectory("gitdrasil-").FullName;
    public string Work => Path.Combine(_root, "work");
    public string SettingsFile => Path.Combine(_root, "settings.json");

    public Sandbox() => Directory.CreateDirectory(Work);

    public string Git(string dir, params string[] args)
    {
        var r = Runner.RunAsync(dir, ["-c", "user.name=t", "-c", "user.email=t@example.invalid", "-c", "commit.gpgsign=false", .. args])
            .GetAwaiter().GetResult();
        return r.Ok ? r.StdOut.Trim() : throw new Exception($"git {string.Join(' ', args)}: {r.Message}");
    }

    /// <summary>Server with main branch + feature/a + feature/remote-only; clone has main and feature/a.</summary>
    public string Clone(string name, string main = "master", string sub = "")
    {
        var seed = Path.Combine(_root, "seed-" + name);
        Directory.CreateDirectory(seed);
        Git(seed, "init", "-q", "-b", main);
        Write(seed, "file.txt", "1");
        Git(seed, "add", "."); Git(seed, "commit", "-qm", "1");
        Git(seed, "branch", "feature/a"); Git(seed, "branch", "feature/remote-only");
        Git(_root, "clone", "-q", "--bare", seed, "server-" + name);
        Git(seed, "remote", "add", "origin", Path.Combine(_root, "server-" + name));
        var dir = Path.Combine(Work, sub, name);
        Git(_root, "clone", "-q", Path.Combine(_root, "server-" + name), dir);
        Git(dir, "branch", "-q", "--track", "feature/a", "origin/feature/a");
        return dir;
    }

    /// <summary>Someone else pushes a commit.</summary>
    public void Push(string name, string file = "file.txt", string text = "server", string branch = "master")
    {
        var seed = Path.Combine(_root, "seed-" + name);
        Git(seed, "checkout", "-q", branch);
        Write(seed, file, text);
        Git(seed, "add", "."); Git(seed, "commit", "-qm", "server"); Git(seed, "push", "-q", "origin", branch);
    }

    public void Commit(string dir, string file, string text)
    {
        Write(dir, file, text);
        Git(dir, "add", "."); Git(dir, "commit", "-qm", "local");
    }

    public string Head(string dir) => Git(dir, "rev-parse", "--abbrev-ref", "HEAD");
    public static void Write(string dir, string file, string text) => File.WriteAllText(Path.Combine(dir, file), text);
    public GitRepo Repo(string dir) => new(dir, Runner);

    public void Dispose()
    {
        foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
        try { Directory.Delete(_root, true); } catch (IOException) { } // a git process may still be letting go
    }
}

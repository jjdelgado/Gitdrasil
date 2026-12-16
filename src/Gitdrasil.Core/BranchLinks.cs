namespace Gitdrasil.Core;

/// <summary>The web page of a branch on its hosting service.</summary>
public static class BranchLinks
{
    /// <summary>
    /// The https page showing <paramref name="branch"/> of the repository at <paramref name="remoteUrl"/>, or null when the
    /// service is not known (a folder, or a host that is not in <see cref="HostingProvider.Known"/>).
    /// </summary>
    public static string? For(string remoteUrl, string branch) =>
        branch == "" || branch.Any(char.IsControl) ? null : Page(remoteUrl, branch);

    /// <summary>The repository's home page at <paramref name="remoteUrl"/>, or null when the service is not known.</summary>
    public static string? Home(string remoteUrl) => Page(remoteUrl, null);

    private static string? Page(string remoteUrl, string? branch)
    {
        if (RemoteRepo.Parse(remoteUrl) is { } known) return branch == null ? known.HomeWebUrl() : known.BranchWebUrl(branch); // GitHub and Azure DevOps

        if (Parse(remoteUrl) is not var (host, segments, isHttps) || segments.Length == 0) return null;
        var provider = HostingProvider.Detect(host);
        if (provider == null || provider == HostingProvider.GitHub || provider == HostingProvider.AzureDevOps) return null;
        if (segments[^1].EndsWith(".git")) segments[^1] = segments[^1][..^4];
        // An https remote keeps its port, which is the web server's; an SSH port is not.
        var site = "https://" + (isHttps ? host : host.Split(':')[0]);
        var b = branch == null ? null : Path(branch);

        if (provider == HostingProvider.Bitbucket && !host.StartsWith("bitbucket.org"))
        {
            // Bitbucket Server: https://host/scm/PROJ/repo.git or ssh://git@host:7999/proj/repo.git
            if (segments is ["scm", ..]) segments = segments[1..];
            if (segments is not [var project, var repo]) return null;
            var browse = $"{site}/projects/{E(project)}/repos/{E(repo)}/browse";
            return branch == null ? browse : $"{browse}?at={E("refs/heads/" + branch)}";
        }
        var repoPage = $"{site}/{string.Join('/', segments.Select(E))}";
        if (b == null) return repoPage;
        return provider == HostingProvider.GitLab ? $"{repoPage}/-/tree/{b}"
            : provider == HostingProvider.Bitbucket ? $"{repoPage}/branch/{b}"
            : $"{repoPage}/src/branch/{b}"; // Gitea and Forgejo
    }

    /// <summary>Host (with port) and path segments of an https, ssh or scp-like (git@host:path) URL.</summary>
    private static (string Host, string[] Segments, bool IsHttps)? Parse(string url)
    {
        url = url.Trim();
        string host, path;
        bool https;
        if (Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "https" or "ssh" or "http" && u.Host != "")
            (host, path, https) = (u.IsDefaultPort ? u.Host : $"{u.Host}:{u.Port}", u.AbsolutePath, u.Scheme != "ssh");
        else if (url.IndexOf(':') is > 1 and var colon && !url.Contains("://") && url.IndexOf('@') is var at && at < colon)
            (host, path, https) = (url[(at + 1)..colon], url[(colon + 1)..], false);
        else return null;
        var s = path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();
        return s.Any(x => x is "." or ".." || x.Any(char.IsControl)) ? null : (host.ToLowerInvariant(), s, https);
    }

    private static string E(string s) => Uri.EscapeDataString(s);

    /// <summary>A branch name in a URL path: each part escaped, the slashes kept.</summary>
    public static string Path(string branch) => string.Join('/', branch.Split('/').Select(E));
}

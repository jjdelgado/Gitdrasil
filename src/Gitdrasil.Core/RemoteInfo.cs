namespace Gitdrasil.Core;

/// <summary>A git hosting service, recognised by host name. Add a line to <see cref="Known"/> to support another.</summary>
/// <param name="Id">Short id, also used in the preferences to map a self-hosted server to it.</param>
/// <param name="Hosts">Exact host names (the public service).</param>
/// <param name="Prefixes">Host name starts that usually mean a self-hosted copy, e.g. "gitlab." for gitlab.example.com.</param>
public sealed record HostingProvider(string Id, string Name, string[] Hosts, string[] Prefixes)
{
    public static readonly HostingProvider GitHub = new("github", "GitHub", ["github.com", "ssh.github.com"], ["github."]);
    public static readonly HostingProvider AzureDevOps = new("azure", "Azure DevOps", ["dev.azure.com", "ssh.dev.azure.com", "vs-ssh.visualstudio.com"], []);
    public static readonly HostingProvider GitLab = new("gitlab", "GitLab", ["gitlab.com"], ["gitlab."]);
    public static readonly HostingProvider Bitbucket = new("bitbucket", "Bitbucket", ["bitbucket.org"], ["bitbucket."]);
    public static readonly HostingProvider Gitea = new("gitea", "Gitea", ["codeberg.org", "gitea.com"], ["gitea.", "forgejo."]);

    public static readonly IReadOnlyList<HostingProvider> Known = [GitHub, AzureDevOps, GitLab, Bitbucket, Gitea];

    /// <param name="host">Host name, with or without a port.</param>
    public static HostingProvider? Detect(string host)
    {
        host = host.Split(':')[0].ToLowerInvariant();
        if (host.EndsWith(".visualstudio.com")) return AzureDevOps;
        return Known.FirstOrDefault(p => p.Hosts.Contains(host)) ?? Known.FirstOrDefault(p => p.Prefixes.Any(host.StartsWith));
    }
}

/// <summary>A sign-in target that git's credential helper tells apart: an Azure DevOps organisation or an https host.</summary>
/// <param name="Key">"azure:&lt;org&gt;" or "https://&lt;host&gt;". Saved in the preferences.</param>
public sealed record Connection(string Key)
{
    public static Connection? FromKey(string key)
    {
        if (key.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '"' or '\\' or '@' or '?' or '#')) return null;
        if (key.StartsWith("azure:") && key.Length > 6 && !key[6..].Contains('/')) return new(key);
        if (key.StartsWith("https://") && key.Length > 8 && !key[8..].Contains('/') && Uri.TryCreate(key, UriKind.Absolute, out var u)
            && u.Host != "" && u.UserInfo == "") return new(key);
        return null;
    }

    public bool IsAzure => Key.StartsWith("azure:");
    public string Host => IsAzure ? "dev.azure.com" : Key[8..];

    public HostingProvider? Provider => HostingProvider.Detect(Host);

    /// <summary>"GitHub", "GitLab · gitlab.example.com", "Azure DevOps · org", or the host when the service is unknown.</summary>
    public string Title => IsAzure ? $"Azure DevOps · {Key[6..]}"
        : Provider is not { } p ? Host
        : p.Hosts.Contains(Host) ? p.Name
        : $"{p.Name} · {Host}";

    /// <summary>The git setting naming the account. Derived from the key, so preferences can set nothing else.</summary>
    public string ConfigKey => IsAzure ? $"credential.azrepos:org/{Key[6..]}.username" : $"credential.{Key}.username";
}

/// <summary>Where a repository's remote lives, for showing it and for choosing an account.</summary>
/// <param name="Provider">Null for an unknown host, a folder, or no remote.</param>
/// <param name="User">User name written in the remote URL, if any.</param>
public sealed record RemoteInfo(HostingProvider? Provider, string Title, string Detail, string SafeUrl, Connection? Connection, string User = "")
{
    public static readonly RemoteInfo Local = new(null, "Local only", "No remote", "", null);

    public static RemoteInfo FromUrl(string url)
    {
        url = url.Trim();
        if (url == "") return Local;
        var safe = StripPassword(url);

        // Azure DevOps paths name an organisation, and sign-ins are per organisation.
        if (RemoteRepo.Parse(url) is { Provider: Gitdrasil.Core.Provider.AzureDevOps } az)
        {
            var org = az.Owner != "" ? az.Owner : az.Host.Split('.')[0]; // org.visualstudio.com
            return new(HostingProvider.AzureDevOps, "Azure DevOps", $"{org} / {az.Project} / {az.Name}", safe,
                Connection.FromKey($"azure:{org}"), az.User.Equals(org, StringComparison.OrdinalIgnoreCase) ? "" : az.User);
        }

        string host, path, scheme, user = "";
        if (Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Host != "")
        {
            (scheme, host, path) = (u.Scheme, u.IsDefaultPort ? u.Host.ToLowerInvariant() : $"{u.Host.ToLowerInvariant()}:{u.Port}", u.AbsolutePath);
            user = Uri.UnescapeDataString(u.UserInfo.Split(':')[0]);
        }
        else if (url.IndexOf(':') is > 1 and var colon && url.IndexOf('@') is >= 0 and var at && at < colon) // git@host:path
            (scheme, host, path) = ("ssh", url[(at + 1)..colon].ToLowerInvariant(), url[(colon + 1)..]);
        else
            return new(null, "Other (folder)", url, safe, null);

        var provider = HostingProvider.Detect(host);
        var detail = path.Trim('/');
        if (detail.EndsWith(".git")) detail = detail[..^4];
        // https remotes sign in through git's credential helper, per host. SSH signs in with keys, except that
        // GitHub's pull request lookup still uses the https sign-in.
        var signsInHost = scheme == "https" ? host : provider == HostingProvider.GitHub ? (host == "ssh.github.com" ? "github.com" : host) : null;
        var connection = signsInHost == null || user.Any(char.IsControl) ? null : Connection.FromKey($"https://{signsInHost}");
        return new(provider, provider?.Name ?? $"Other ({host})", detail, safe, connection, scheme == "https" ? user : "");
    }

    /// <summary>A user name git can pass on: no spaces or control characters.</summary>
    public static bool IsValidUser(string user) => user.Length is > 0 and < 256 && !user.Any(c => char.IsWhiteSpace(c) || char.IsControl(c));

    private static string StripPassword(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.UserInfo.Contains(':')
            ? url.Replace(u.UserInfo + "@", u.UserInfo.Split(':')[0] + "@")
            : url;
}

/// <summary>Finds the accounts already known for each connection, to offer them in a list.</summary>
public static class KnownAccounts
{
    /// <summary>
    /// Combines: user names set in git config, the credential manager's own lists (GitHub accounts, Azure DevOps
    /// bindings) and names written in remote URLs. Only names are read, never secrets.
    /// </summary>
    public static async Task<Dictionary<string, SortedSet<string>>> FindAsync(GitRunner git, IReadOnlyCollection<Connection> connections,
        IEnumerable<RemoteInfo> remotes, string? dir = null)
    {
        var found = connections.ToDictionary(c => c.Key, _ => new SortedSet<string>(StringComparer.OrdinalIgnoreCase));
        void Add(string key, string user)
        {
            user = user.Trim();
            if (found.TryGetValue(key, out var set) && RemoteInfo.IsValidUser(user)) set.Add(user);
        }

        foreach (var r in remotes)
            if (r.Connection != null && r.User != "") Add(r.Connection.Key, r.User);

        dir ??= Path.GetTempPath(); // outside any repository, so only user and system settings are read
        var config = await git.RunAsync(dir, ["config", "--get-regexp", @"^credential\..*\.username$"]).ConfigureAwait(false);
        foreach (var line in config.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var (key, user) = (line.Split(' ', 2)[0], line.Split(' ', 2).ElementAtOrDefault(1) ?? "");
            foreach (var c in connections.Where(c => c.ConfigKey.Equals(key, StringComparison.OrdinalIgnoreCase))) Add(c.Key, user);
        }

        // Git Credential Manager, when it is installed. Its absence is not an error.
        foreach (var c in connections)
        {
            string[] args = c.IsAzure ? ["credential-manager", "azure-repos", "list", c.Key[6..]]
                : c.Provider == HostingProvider.GitHub
                    ? ["credential-manager", "github", "list", "--no-ui", .. c.Host == "github.com" ? Array.Empty<string>() : ["--url", c.Key]]
                    : [];
            if (args.Length == 0) continue;
            var r = await git.RunAsync(dir, args, timeout: TimeSpan.FromSeconds(20)).ConfigureAwait(false);
            if (!r.Ok) continue;
            foreach (var line in r.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (c.IsAzure) { if (line.Contains("->")) Add(c.Key, line[(line.IndexOf("->") + 2)..]); }
                else Add(c.Key, line);
        }
        return found;
    }
}

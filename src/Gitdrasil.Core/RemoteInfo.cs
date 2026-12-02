namespace Gitdrasil.Core;

public enum RemoteKind { None, GitHub, AzureDevOps, Other }

/// <summary>A sign-in target that git's credential helper tells apart: an Azure DevOps organisation or an https host.</summary>
/// <param name="Key">"azure:&lt;org&gt;" or "https://&lt;host&gt;". Saved in the preferences.</param>
public sealed record Connection(string Key)
{
    public static Connection? FromKey(string key)
    {
        if (key.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '"' or '\\' or '/' && !key.StartsWith("https://"))) return null;
        if (key.StartsWith("azure:") && key.Length > 6 && !key[6..].Contains('/')) return new(key);
        if (key.StartsWith("https://") && key.Length > 8 && !key[8..].Contains('/') && Uri.TryCreate(key, UriKind.Absolute, out var u)
            && u.Host != "" && u.UserInfo == "") return new(key);
        return null;
    }

    public string Title => Key.StartsWith("azure:") ? $"Azure DevOps · {Key[6..]}"
        : Key[8..] == "github.com" ? "GitHub"
        : Key[8..].StartsWith("github.") ? $"GitHub · {Key[8..]}"
        : Key[8..];

    /// <summary>The git setting naming the account. Derived from the key, so preferences can set nothing else.</summary>
    public string ConfigKey => Key.StartsWith("azure:") ? $"credential.azrepos:org/{Key[6..]}.username" : $"credential.{Key}.username";
}

/// <summary>Where a repository's remote lives, for showing it and for choosing an account.</summary>
public sealed record RemoteInfo(RemoteKind Kind, string Title, string Detail, string SafeUrl, Connection? Connection)
{
    public static readonly RemoteInfo Local = new(RemoteKind.None, "Local only", "No remote", "", null);

    public static RemoteInfo FromUrl(string url)
    {
        url = url.Trim();
        if (url == "") return Local;
        var safe = StripPassword(url);
        if (RemoteRepo.Parse(url) is { } r)
        {
            if (r.Provider == Provider.GitHub)
                return new(RemoteKind.GitHub, "GitHub", $"{r.Owner}/{r.Name}", safe, Connection.FromKey($"https://{r.Host}"));
            var org = r.Owner != "" ? r.Owner : r.Host.Split('.')[0]; // org.visualstudio.com
            return new(RemoteKind.AzureDevOps, "Azure DevOps", $"{org} / {r.Project} / {r.Name}", safe, Connection.FromKey($"azure:{org}"));
        }
        // Any other https host signs in through git's per-host setting. SSH signs in with keys, not accounts.
        if (Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Host != "")
        {
            var host = u.IsDefaultPort ? u.Host.ToLowerInvariant() : $"{u.Host.ToLowerInvariant()}:{u.Port}";
            return new(RemoteKind.Other, $"Other ({host})", u.AbsolutePath.Trim('/'), safe,
                u.Scheme == "https" ? Connection.FromKey($"https://{host}") : null);
        }
        if (url.IndexOf(':') is > 1 and var colon && url.IndexOf('@') is >= 0 and var at && at < colon) // git@host:path
            return new(RemoteKind.Other, $"Other ({url[(at + 1)..colon]})", url[(colon + 1)..], safe, null);
        return new(RemoteKind.Other, "Other (folder)", url, safe, null);
    }

    /// <summary>A user name git can pass on: no spaces or control characters.</summary>
    public static bool IsValidUser(string user) => user.Length is > 0 and < 256 && !user.Any(c => char.IsWhiteSpace(c) || char.IsControl(c));

    private static string StripPassword(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.UserInfo.Contains(':')
            ? url.Replace(u.UserInfo + "@", u.UserInfo.Split(':')[0] + "@")
            : url;
}

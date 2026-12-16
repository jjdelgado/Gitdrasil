using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Gitdrasil.Core;

/// <param name="Head">Source branch, or null when it lives in a fork (so it is not a branch of this repository).</param>
public sealed record PullRequest(int Number, string Title, string? Head, string Target, string Url);

/// <summary>Error is set when the answer is unknown, which is not the same as having no pull requests.</summary>
public sealed record PullRequestResult(IReadOnlyList<PullRequest> Items, string? Error = null);

public interface IPullRequestSource
{
    Task<PullRequestResult> GetAsync(GitRepo repo, IReadOnlyList<string> targets, CancellationToken ct);

    /// <summary>Forgets sign-ins, so that ones made since are noticed.</summary>
    void Reset();
}

public enum Provider { GitHub, AzureDevOps }

/// <summary>What a remote URL points at. Host is where the sign-in belongs; nothing is ever sent to another provider.</summary>
public sealed record RemoteRepo(Provider Provider, string Host, string Owner, string Project, string Name, string User)
{
    public static RemoteRepo? Parse(string url)
    {
        url = url.Trim();
        string host, path, user = "";
        if (Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "https" or "ssh" && u is not null)
        {
            (host, path) = (u.Host, u.AbsolutePath);
            if (u.Scheme == "https")
            {
                if (!u.IsDefaultPort) return null;
                user = Uri.UnescapeDataString(u.UserInfo.Split(':')[0]);
            }
        }
        else if (url.IndexOf(':') is > 1 and var colon && !url.Contains("://") && url.IndexOf('@') is var at && at < colon) // git@host:path
            (host, path) = (url[(at + 1)..colon], url[(colon + 1)..]);
        else return null;

        var s = path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();
        host = host.ToLowerInvariant();
        if (s.Any(x => x is "." or ".." || x.Any(char.IsControl)) || user.Any(char.IsControl)) return null;

        if (host is "ssh.dev.azure.com" or "vs-ssh.visualstudio.com")
            return s is ["v3", var o, var p, var r] ? new(Provider.AzureDevOps, "dev.azure.com", o, p, r, "") : null;
        if (host == "dev.azure.com")
            return s switch
            {
                [var o, var p, "_git", var r] => new(Provider.AzureDevOps, host, o, p, r, user),
                [var o, "_git", var r] => new(Provider.AzureDevOps, host, o, r, r, user), // project named like the repo
                _ => null,
            };
        if (host.EndsWith(".visualstudio.com"))
        {
            if (s is ["DefaultCollection", ..]) s = s[1..];
            return s switch
            {
                [var p, "_git", var r] => new(Provider.AzureDevOps, host, "", p, r, user),
                ["_git", var r] => new(Provider.AzureDevOps, host, "", r, r, user),
                _ => null,
            };
        }
        if (host is "github.com" or "ssh.github.com" || host.StartsWith("github."))
            return s is [var owner, var name]
                ? new(Provider.GitHub, host == "ssh.github.com" ? "github.com" : host, owner, "", name.EndsWith(".git") ? name[..^4] : name, user) : null;
        return null;
    }

    private static string E(string s) => Uri.EscapeDataString(s);
    private string AzureBase => $"https://{Host}/{(Owner == "" ? "" : E(Owner) + "/")}{E(Project)}";

    public string ApiUrl(string target) => Provider == Provider.GitHub
        ? $"https://{(Host == "github.com" ? "api.github.com" : Host + "/api/v3")}/repos/{E(Owner)}/{E(Name)}/pulls?state=open&base={E(target)}&per_page=100"
        : $"{AzureBase}/_apis/git/repositories/{E(Name)}/pullrequests?searchCriteria.status=active&searchCriteria.targetRefName={E("refs/heads/" + target)}&$top=500&api-version=7.1";

    public string WebUrl(int number) => Provider == Provider.GitHub
        ? $"https://{Host}/{E(Owner)}/{E(Name)}/pull/{number}"
        : $"{AzureBase}/_git/{E(Name)}/pullrequest/{number}";

    public string HomeWebUrl() => Provider == Provider.GitHub
        ? $"https://{Host}/{E(Owner)}/{E(Name)}"
        : $"{AzureBase}/_git/{E(Name)}";

    public string BranchWebUrl(string branch) => Provider == Provider.GitHub
        ? $"https://{Host}/{E(Owner)}/{E(Name)}/tree/{BranchLinks.Path(branch)}"
        : $"{AzureBase}/_git/{E(Name)}?version=GB{E(branch)}";

    /// <summary>Input for `git credential fill`.</summary>
    public string CredentialQuery =>
        $"protocol=https\nhost={Host}\npath={(Provider == Provider.GitHub ? $"{Owner}/{Name}" : $"{(Owner == "" ? "" : Owner + "/")}{Project}/_git/{Name}")}\n"
        + (User == "" ? "" : $"username={User}\n") + "\n";

    public string AccountKey => $"{Host}/{Owner}/{User}";
}

/// <summary>Reads open pull requests from GitHub and Azure DevOps with the sign-in git already has.</summary>
public sealed class PullRequestClient : IPullRequestSource
{
    private readonly Func<GitRepo, string, CancellationToken, Task<(string User, string Password)?>> _credentials;
    private readonly HttpClient _http;
    private ConcurrentDictionary<string, Lazy<Task<(string User, string Password)?>>> _signIns = new();

    public PullRequestClient(Func<GitRepo, string, CancellationToken, Task<(string, string)?>>? credentials = null, HttpMessageHandler? handler = null)
    {
        _credentials = credentials ?? ((r, q, ct) => r.GetCredentialAsync(q, ct));
        _http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Gitdrasil");
    }

    public void Reset() => _signIns = new();

    public async Task<PullRequestResult> GetAsync(GitRepo repo, IReadOnlyList<string> targets, CancellationToken ct)
    {
        try
        {
            var url = await repo.GetRemoteUrlAsync().ConfigureAwait(false);
            if (url == "") return new([]); // local-only repository
            if (RemoteRepo.Parse(url) is not { } remote) return new([]); // no pull request lookup for this service yet
            var cred = await _signIns.GetOrAdd(remote.AccountKey,
                _ => new(() => _credentials(repo, remote.CredentialQuery, CancellationToken.None))).Value.WaitAsync(ct).ConfigureAwait(false);
            if (cred == null) return new([], "Sign-in needed. Fetch this repository to sign in");

            var all = new List<PullRequest>();
            foreach (var t in targets)
            {
                var (items, error) = await QueryAsync(remote, t, cred.Value, ct).ConfigureAwait(false);
                if (error != null) return new([], error);
                all.AddRange(items);
            }
            return new(all);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new([], "No answer from the server"); }
        catch (Exception e) when (e is HttpRequestException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return new([], "Could not read pull requests: " + e.Message);
        }
    }

    private async Task<(List<PullRequest>, string?)> QueryAsync(RemoteRepo remote, string target, (string User, string Password) cred, CancellationToken ct)
    {
        var list = new List<PullRequest>();
        var github = remote.Provider == Provider.GitHub;
        var first = remote.ApiUrl(target);
        var url = first;
        for (int page = 1, redirects = 0; ;)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Accept.ParseAdd(github ? "application/vnd.github+json" : "application/json");
            req.Headers.Authorization = github
                ? new AuthenticationHeaderValue("Bearer", cred.Password)
                : new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{cred.User}:{cred.Password}")));
            using var res = await _http.SendAsync(req, ct).ConfigureAwait(false);

            // GitHub redirects renamed repositories. Followed only within the same host, so the sign-in cannot leak.
            if (github && (int)res.StatusCode is 301 or 302 or 307 or 308 && res.Headers.Location is { } loc && redirects++ < 3)
            {
                var next = new Uri(new Uri(url), loc);
                if (next.Scheme == "https" && next.Authority == new Uri(url).Authority) { first = url = next.ToString(); continue; }
            }
            if (res.StatusCode != HttpStatusCode.OK)
                return (list, (int)res.StatusCode switch
                {
                    203 or 302 or 401 => "Sign-in expired. Fetch this repository to sign in again",
                    403 => "The saved sign-in may not read pull requests, or the request limit was reached",
                    404 => "Not found, or the saved sign-in cannot see this repository",
                    var c => $"The server answered {c}",
                });

            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var rows = github ? doc.RootElement : doc.RootElement.GetProperty("value");
            foreach (var pr in rows.EnumerateArray())
            {
                var number = pr.GetProperty(github ? "number" : "pullRequestId").GetInt32();
                list.Add(new PullRequest(number, pr.GetProperty("title").GetString() ?? "", github ? GitHubHead(pr) : AzureHead(pr), target, remote.WebUrl(number)));
            }
            if (!github || rows.GetArrayLength() < 100 || ++page > 10) return (list, null);
            url = $"{first}&page={page}";
        }
    }

    private static string? GitHubHead(JsonElement pr)
    {
        var head = pr.GetProperty("head");
        var from = head.GetProperty("repo"); // null when the fork was deleted
        var sameRepo = from.ValueKind == JsonValueKind.Object
            && from.GetProperty("id").GetInt64() == pr.GetProperty("base").GetProperty("repo").GetProperty("id").GetInt64();
        return sameRepo ? head.GetProperty("ref").GetString() : null;
    }

    private static string? AzureHead(JsonElement pr)
    {
        if (pr.TryGetProperty("forkSource", out var fork) && fork.ValueKind == JsonValueKind.Object) return null;
        var name = pr.GetProperty("sourceRefName").GetString() ?? "";
        return name.StartsWith("refs/heads/") ? name[11..] : name;
    }
}

using System.Text;
using System.Text.RegularExpressions;

namespace Gitdrasil.Core;

/// <summary>
/// What commit messages of a project look like: a regular expression that the first line starts with, in which
/// {branch} stands for the branch name without its prefix ("feature/ABC-12" gives "ABC-12").
/// </summary>
public sealed record CommitRule(string Pattern)
{
    private const string Placeholder = "{branch}";

    public static string ShortBranch(string branch) => branch[(branch.LastIndexOf('/') + 1)..];

    /// <summary>Why the pattern cannot be used, or null.</summary>
    public string? Problem()
    {
        try { _ = Build("x"); return null; }
        catch (ArgumentException e) { return "This pattern does not work: " + e.Message; }
    }

    // In a group, so that it stays one unit in front of a * or ?. The time limit is for patterns that would take forever.
    private Regex Build(string branch) => new("^(?:" + Pattern.Replace(Placeholder, $"(?:{Regex.Escape(ShortBranch(branch))})") + ")",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    /// <param name="branch">The checked-out branch, or null when there is none; a rule that needs it then does not apply.</param>
    public bool IsMatch(string message, string? branch)
    {
        if (string.IsNullOrWhiteSpace(Pattern) || branch == null && Pattern.Contains(Placeholder)) return true;
        try { return Build(branch ?? "").IsMatch(message.Trim().Split('\n')[0].TrimEnd()); }
        catch (Exception e) when (e is ArgumentException or RegexMatchTimeoutException) { return true; } // a rule that does not work stops nobody
    }

    /// <summary>The pattern with the branch filled in, to show.</summary>
    public string Describe(string? branch) => branch == null ? Pattern : Pattern.Replace(Placeholder, ShortBranch(branch));

    /// <summary>The text every message starts with, as far as the pattern fixes it: "ABC-12: " for "{branch}: .+".</summary>
    public string FixedStart(string? branch)
    {
        if (Pattern.Contains('|') || branch == null && Pattern.Contains(Placeholder)) return "";
        var (text, last) = (new StringBuilder(), 0); // last: length before the latest part, which a ? or * makes optional
        for (var i = Pattern.StartsWith('^') ? 1 : 0; i < Pattern.Length; i++)
        {
            var part = "";
            if (string.CompareOrdinal(Pattern, i, Placeholder, 0, Placeholder.Length) == 0) { part = ShortBranch(branch!); i += Placeholder.Length - 1; }
            else if (Pattern[i] == '\\' && i + 1 < Pattern.Length && !char.IsLetterOrDigit(Pattern[i + 1])) part = Pattern[++i].ToString();
            else if (Pattern[i] is '?' or '*' or '{') { text.Length = last; break; }
            else if (@"\.+[]()^$".Contains(Pattern[i])) break;
            else part = Pattern[i].ToString();
            last = text.Length;
            text.Append(part);
        }
        return text.ToString();
    }
}

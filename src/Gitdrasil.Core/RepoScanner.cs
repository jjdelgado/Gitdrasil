namespace Gitdrasil.Core;

public static class RepoScanner
{
    /// <summary>Finds repositories up to maxDepth levels below root. Does not look inside repositories (submodules).</summary>
    public static List<string> Scan(string root, int maxDepth)
    {
        var found = new List<string>();
        Visit(new DirectoryInfo(Path.GetFullPath(root)), 0);
        return found;

        void Visit(DirectoryInfo dir, int depth)
        {
            // .git is a file in worktrees. The root's own .git does not hide repos below it.
            if (Path.Exists(Path.Combine(dir.FullName, ".git")))
            {
                found.Add(dir.FullName);
                if (depth > 0) return;
            }
            if (depth >= maxDepth) return;
            try
            {
                foreach (var sub in dir.EnumerateDirectories())
                    if (!sub.Attributes.HasFlag(FileAttributes.ReparsePoint) && !sub.Name.StartsWith('.') && sub.Name != "node_modules")
                        Visit(sub, depth + 1);
            }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
        }
    }
}

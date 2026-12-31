using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Gitdrasil.Core;

namespace Gitdrasil.App;

public enum RowState { Idle, Queued, Running, Success, Skipped, Failed }

public sealed record BranchViewModel(RepoViewModel Repo, Branch Branch)
{
    public string Name => Branch.Name;
    public bool IsCurrent => Branch.IsCurrent;
}

public partial class RepoViewModel(GitRepo repo, MainViewModel main) : ObservableObject
{
    public GitRepo Repo { get; } = repo;
    public MainViewModel Main { get; } = main;
    public string Path => Repo.Path;
    public string Name { get; } = System.IO.Path.GetFileName(repo.Path.TrimEnd('/', '\\'));

    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isFavourite;
    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private string _branchName = "";
    [ObservableProperty] private bool _isDetached;
    [ObservableProperty] private string _changes = "";
    [ObservableProperty] private string _changesTip = "";
    [ObservableProperty] private string _sync = "";
    [ObservableProperty] private string _syncTip = "";
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private string _details = "";
    [ObservableProperty] private string _prLabel = "";
    [ObservableProperty] private string _prTip = "";
    [ObservableProperty] private bool _hasOwnPr;
    [ObservableProperty] private bool _hasOtherPr;
    [ObservableProperty] private bool _isPrUnknown;
    private PullRequestResult? _prs;
    private string? _upstream;
    private string? _prUrl;
    [ObservableProperty] private RemoteInfo _remote = RemoteInfo.Local;
    [ObservableProperty] private string _accountText = "";
    [ObservableProperty] private bool _isShared;
    [ObservableProperty] private IBrush? _branchFill;
    [ObservableProperty] private IBrush? _branchText;
    [ObservableProperty] private IBrush? _branchBar;
    [ObservableProperty] private IReadOnlyList<BranchViewModel> _localBranches = [];
    [ObservableProperty] private IReadOnlyList<BranchViewModel> _remoteBranches = [];
    [ObservableProperty] private bool _showLocal = true;
    [ObservableProperty] private bool _showRemote;
    [ObservableProperty] private int _ahead;
    private WorkingTreeViewModel? _tree;

    /// <summary>While searching for a branch: the match, when it is not the branch checked out.</summary>
    [ObservableProperty] private string _foundBranch = "";
    [ObservableProperty] private string _foundBranchTip = "";
    private IReadOnlyList<Branch> _branches = [];

    /// <summary>Changed files, diff and commit box, shown when the row is expanded.</summary>
    public WorkingTreeViewModel Tree => _tree ??= new WorkingTreeViewModel(this);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy), nameof(IsRunning), nameof(IsFailed), nameof(IsSkipped), nameof(IsSuccess), nameof(StateIcon))]
    private RowState _state;

    public bool IsBusy => State is RowState.Queued or RowState.Running;
    public bool IsRunning => State == RowState.Running;
    public bool IsFailed => State == RowState.Failed;
    public bool IsSkipped => State == RowState.Skipped;
    public bool IsSuccess => State == RowState.Success;
    public string StateIcon => State switch { RowState.Success => "✓", RowState.Failed => "✕", RowState.Skipped => "!", RowState.Queued => "…", _ => "" };

    partial void OnIsSelectedChanged(bool value) => Main.OnSelectionChanged();
    partial void OnIsExpandedChanged(bool value) { if (value) _ = Task.WhenAll(LoadBranchesAsync(), LoadRemoteAsync(), Tree.LoadAsync()); }

    [RelayCommand] private void ToggleFavourite() => Main.SetFavourite(this, !IsFavourite);
    [RelayCommand] private void ToggleExpanded() => IsExpanded = !IsExpanded;
    [RelayCommand] private void ToggleLocal() => ShowLocal = !ShowLocal;
    [RelayCommand] private void ToggleRemote() => ShowRemote = !ShowRemote;
    [RelayCommand] private void SearchBranch() => Main.SearchBranch(BranchName);

    [RelayCommand] private Task OpenPrAsync() => _prUrl == null ? Task.CompletedTask : Main.OpenUri(new Uri(_prUrl));
    [RelayCommand] private void OpenConsole() => Main.OpenConsole(this);
    [RelayCommand] private void OpenFolder() => Main.OpenFolder(this);
    [RelayCommand] private Task OpenWebPageAsync() => Main.OpenRepoPageAsync(this);

    public void SetPullRequests(PullRequestResult? prs)
    {
        _prs = prs;
        ShowPullRequests();
    }

    /// <summary>Works out which pull request belongs to the current branch; called again when the branch changes.</summary>
    private void ShowPullRequests()
    {
        var items = _prs?.Items ?? [];
        // A local branch may be named differently from its remote one. A branch that merely tracks a target
        // (git checkout -b x origin/develop) has not been pushed, so develop's own pull requests are not its.
        var remote = _upstream?.IndexOf('/') is > 0 and var i ? _upstream[(i + 1)..] : null;
        if (remote != null && Main.Settings.PullRequestTargetNames().Contains(remote)) remote = null;
        var own = IsDetached ? [] : items.Where(p => p.Head != null && (p.Head == BranchName || p.Head == remote)).ToList();
        var others = items.Except(own).ToList();
        IsPrUnknown = _prs?.Error != null;
        HasOwnPr = own.Count > 0;
        HasOtherPr = !HasOwnPr && others.Count > 0;
        _prUrl = (own.FirstOrDefault() ?? others.FirstOrDefault())?.Url;
        PrLabel = HasOwnPr ? string.Join(" ", own.Select(p => $"PR #{p.Number} → {p.Target}"))
            : HasOtherPr ? $"{others.Count} other PR{(others.Count == 1 ? "" : "s")}"
            : IsPrUnknown ? "PR ?" : "";
        PrTip = IsPrUnknown ? _prs!.Error!
            : string.Join("\n", own.Concat(others).Take(15).Select(p => $"#{p.Number} {p.Title}\n     {p.Head ?? "fork"} → {p.Target}"))
              + (items.Count > 15 ? $"\n… and {items.Count - 15} more" : "") + "\nClick to open in the browser";
    }

    public async Task ReloadAsync()
    {
        var (s, error) = await Repo.GetStatusAsync();
        if (s == null)
        {
            (BranchName, IsDetached, Changes, Sync, _upstream) = ("", false, "", "", null);
            ShowPullRequests();
            SetResult(RowState.Failed, error);
            return;
        }
        BranchName = s.Branch;
        IsDetached = s.IsDetached;
        _upstream = s.Upstream;
        Ahead = s.Ahead;
        ShowPullRequests();
        var parts = new List<(int N, string Short, string Long)>
        {
            (s.Conflicts, "conflict", "conflicted"), (s.Staged, "staged", "staged"),
            (s.Unstaged, "modified", "not staged"), (s.Untracked, "new", "untracked"),
        }.Where(p => p.N > 0).ToList();
        Changes = string.Join(" · ", parts.Select(p => $"{p.N} {p.Short}"));
        ChangesTip = string.Join("\n", parts.Select(p => $"{p.N} file(s) {p.Long}"));
        Sync = string.Join(" ", new[] { s.Ahead > 0 ? $"↑{s.Ahead}" : "", s.Behind > 0 ? $"↓{s.Behind}" : "" }.Where(x => x != ""));
        SyncTip = $"{s.Ahead} commit(s) to push, {s.Behind} to pull ({s.Upstream})";
        if (IsExpanded) await Task.WhenAll(LoadBranchesAsync(), Tree.LoadAsync());
        else if (Main.IsBranchSearch) await FindBranchesAsync();
        _tree?.RuleChanged(); // another branch, or another project
    }

    /// <summary>Reads the branches for the search only, so a failure shows nothing.</summary>
    public async Task FindBranchesAsync()
    {
        try { _branches = await Repo.GetBranchesAsync(); }
        catch (InvalidOperationException) { _branches = []; }
    }

    /// <summary>Whether the repository has a matching branch, checked out, local or remote; empty text matches everything.</summary>
    public bool MatchBranch(string text)
    {
        if (IsOnBranch(text)) { (FoundBranch, FoundBranchTip) = ("", ""); return true; }
        // "origin" alone would match every remote branch, so the remote's name counts only when a slash is typed.
        var found = _branches.Where(b => b.LocalName.Contains(text, StringComparison.OrdinalIgnoreCase)
                                         || text.Contains('/') && b.Name.Contains(text, StringComparison.OrdinalIgnoreCase))
            .GroupBy(b => b.LocalName).Select(g => (Name: g.Key, IsLocal: g.Any(b => !b.IsRemote), All: g.ToList()))
            .OrderBy(g => g.Name.Length).ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToList(); // the closest match first
        if (found.Count == 0) { (FoundBranch, FoundBranchTip) = ("", ""); return false; }
        FoundBranch = $"has {found[0].Name}{(found[0].IsLocal ? "" : " (remote)")}{(found.Count > 1 ? $" and {found.Count - 1} more" : "")}";
        FoundBranchTip = string.Join("\n", found.SelectMany(g => g.All).Take(20).Select(b => b.Name + (b.IsRemote ? "  (remote)" : "  (local)")))
            + (found.Sum(g => g.All.Count) > 20 ? "\n…" : "");
        return true;
    }

    public bool IsOnBranch(string text) => BranchName.Contains(text, StringComparison.OrdinalIgnoreCase);

    public bool IsGitHub => Remote.Provider == HostingProvider.GitHub;
    public bool IsAzure => Remote.Provider == HostingProvider.AzureDevOps;
    public bool IsGitLab => Remote.Provider == HostingProvider.GitLab;
    public bool IsBitbucket => Remote.Provider == HostingProvider.Bitbucket;
    public bool IsOtherRemote => !(IsGitHub || IsAzure || IsGitLab || IsBitbucket);
    /// <summary>The remote is on a known hosting service, so its branches have web pages.</summary>
    public bool HasWebPage => Remote.Provider != null;

    partial void OnRemoteChanged(RemoteInfo value)
    {
        OnPropertyChanged(nameof(IsGitHub));
        OnPropertyChanged(nameof(IsAzure));
        OnPropertyChanged(nameof(IsGitLab));
        OnPropertyChanged(nameof(IsBitbucket));
        OnPropertyChanged(nameof(IsOtherRemote));
        OnPropertyChanged(nameof(HasWebPage));
        ShowAccount();
    }

    public async Task LoadRemoteAsync() => Remote = RemoteInfo.FromUrl(await Repo.GetRemoteUrlAsync());

    public void ShowAccount() => AccountText = Remote.Connection is not { } c ? ""
        : Main.Settings.Accounts.TryGetValue(c.Key, out var user) ? $"Signs in as {user}" : "Account: git decides";

    public async Task LoadBranchesAsync()
    {
        try
        {
            _branches = await Repo.GetBranchesAsync();
            var all = _branches.Select(b => new BranchViewModel(this, b)).ToList();
            LocalBranches = all.Where(b => !b.Branch.IsRemote).ToList();
            RemoteBranches = all.Where(b => b.Branch.IsRemote).ToList();
        }
        catch (InvalidOperationException e) { SetResult(RowState.Failed, e.Message); }
    }

    public void SetResult(RowState state, string message)
    {
        var lines = message.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        // git prints progress and hints around the line that matters
        Message = lines.FirstOrDefault(l => l.StartsWith("error:") || l.StartsWith("fatal:")) ?? lines.FirstOrDefault() ?? "";
        Details = message;
        State = state;
    }

    public void Paint(int? colour, bool dark)
    {
        _tree?.RepaintHistory(dark);
        IsShared = colour != null;
        if (colour is { } c)
        {
            var hue = BranchPalette.Hues[c];
            BranchFill = Brush(hue, dark ? .50 : .75, dark ? .25 : .87);
            BranchText = Brush(hue, dark ? .85 : .80, dark ? .85 : .20);
            BranchBar = Brush(hue, .65, dark ? .60 : .48);
        }
        else
        {
            BranchFill = Brush(220, .10, dark ? .22 : .92);
            BranchText = Brush(220, .10, dark ? .78 : .30);
            BranchBar = Brushes.Transparent;
        }
    }

    private static SolidColorBrush Brush(double h, double s, double l) => new(new HslColor(1, h, s, l).ToRgb());
}

/// <summary>Gives each branch checked out in two or more repos its own colour, stable while the app runs.</summary>
public sealed class BranchPalette
{
    public static readonly double[] Hues = [212, 28, 145, 280, 350, 180, 50, 318, 95, 245];
    private readonly Dictionary<string, int> _assigned = [];

    public IReadOnlyDictionary<string, int> Assign(IEnumerable<string> branches)
    {
        var shared = branches.GroupBy(b => b).Where(g => g.Count() > 1).Select(g => g.Key)
            .Order(StringComparer.Ordinal).ToList();
        foreach (var gone in _assigned.Keys.Except(shared).ToList()) _assigned.Remove(gone);
        foreach (var b in shared.Where(b => !_assigned.ContainsKey(b)))
            _assigned[b] = Enumerable.Range(0, Hues.Length).MinBy(i => _assigned.Values.Count(v => v == i));
        return _assigned;
    }
}

public partial class GroupViewModel(string title) : ObservableObject
{
    private bool _updating;
    public string Title { get; } = title;
    public ObservableCollection<RepoViewModel> Repos { get; } = [];
    [ObservableProperty] private bool? _isChecked = false;
    [ObservableProperty] private bool _isVisible;
    [ObservableProperty] private int _count;

    partial void OnIsCheckedChanged(bool? value)
    {
        if (_updating || value == null) return;
        foreach (var r in Repos) r.IsSelected = value.Value;
    }

    public void SetRepos(List<RepoViewModel> repos)
    {
        if (!Repos.SequenceEqual(repos))
        {
            Repos.Clear();
            foreach (var r in repos) Repos.Add(r);
        }
        Count = repos.Count;
        IsVisible = repos.Count > 0;
        UpdateCheck();
    }

    public void UpdateCheck()
    {
        _updating = true;
        var n = Repos.Count(r => r.IsSelected);
        IsChecked = n == 0 ? false : n == Repos.Count ? true : null;
        _updating = false;
    }
}

public partial class MainViewModel : ObservableObject
{
    private static readonly StringComparer PathComparer = Gitdrasil.Core.Project.PathComparer;

    private readonly SettingsStore _store;
    private readonly IConsoleLauncher _launcher;
    private readonly GitRunner _git;
    private readonly IPullRequestSource _prSource;
    private CancellationTokenSource? _prCts;
    private readonly BranchPalette _palette = new();
    private readonly List<RepoViewModel> _all = [];
    private readonly HashSet<string> _favourites;
    private CancellationTokenSource? _cts;
    private bool _bulkSelecting;
    private bool _refreshing;
    private string _notFound = "";
    private RepoViewModel? _anchor;

    public Settings Settings { get; }
    public GitRunner Git => _git;
    public GroupViewModel Favourites { get; } = new("Favourites");
    public GroupViewModel Others { get; } = new("Repositories");
    public GroupViewModel[] Groups => [Favourites, Others];
    public IReadOnlyList<RepoViewModel> All => _all;

    /// <summary>Connections of the listed repositories, plus any with a saved account.</summary>
    public System.Collections.ObjectModel.ObservableCollection<ConnectionViewModel> Connections { get; } = [];
    /// <summary>What a double-click can open: the consoles, then the file manager.</summary>
    public IReadOnlyList<string> OpenTargets { get; private set; } = [];
    public string[] Themes { get; } = ["System", "Light", "Dark"];

    /// <summary>Set by the window: asks the user to confirm (title, text, label of the button that goes ahead).</summary>
    public Func<string, string, string, Task<bool>> Confirm { get; set; } = (_, _, _) => Task.FromResult(false);

    /// <summary>A merge conflicts: true to resolve it, false to undo it.</summary>
    public Func<string, string, Task<bool>> AskResolve { get; set; } = (_, _) => Task.FromResult(false);
    /// <summary>Set by the window: shows a message (title, text) until it is closed.</summary>
    public Func<string, string, Task> ShowMessage { get; set; } = (_, _) => Task.CompletedTask;
    /// <summary>Set by the window: puts text on the clipboard.</summary>
    public Func<string, Task> CopyText { get; set; } = _ => Task.CompletedTask;
    /// <summary>Set by the window: asks for a branch name, given the repository names and a validator.</summary>
    public Func<IReadOnlyList<string>, Func<string, Task<string?>>, Task<string?>> AskBranchName { get; set; } = (_, _) => Task.FromResult<string?>(null);
    /// <summary>Set by the window: asks for a text, such as a stash message or a tag name. Null when cancelled.</summary>
    public Func<Question, Task<Answer?>> Ask { get; set; } = _ => Task.FromResult<Answer?>(null);
    /// <summary>Set by the window: asks what to clone, and where to, offering these folders. Null when cancelled.</summary>
    public Func<IReadOnlyList<string>, Task<CloneRequest?>> AskClone { get; set; } = _ => Task.FromResult<CloneRequest?>(null);
    /// <summary>Set by the window: scrolls the list to a repository.</summary>
    public Action<RepoViewModel> ScrollTo { get; set; } = _ => { };
    public Func<Uri, Task> OpenUri { get; set; } = _ => Task.CompletedTask;
    public Func<bool> IsDark { get; set; } = () => false;
    public event Action<string>? ThemeChanged;

    /// <summary>New versions. Tests replace it before the window opens.</summary>
    [ObservableProperty] private UpdatesViewModel _updates = null!;

    [ObservableProperty] private string _folder = "";
    [ObservableProperty] private string _nameFilter = "";
    [ObservableProperty] private string _branchFilter = "";
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private string _emptyText = "";
    [ObservableProperty] private string _fetchLabel = "Fetch";
    [ObservableProperty] private string _pullLabel = "Pull";
    [ObservableProperty] private string _purgeLabel = "Purge";
    [ObservableProperty] private string _mainLabel = "Master";
    [ObservableProperty] private string _selectionText = "";
    [ObservableProperty] private string _prText = "";
    [ObservableProperty] private string _gitInfo = "";
    [ObservableProperty] private bool _isGitMissing;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(NewBranchCommand))]
    private bool _hasSelection;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    [NotifyCanExecuteChangedFor(nameof(FetchCommand), nameof(PullCommand), nameof(PurgeCommand), nameof(UpdateMainCommand), nameof(RefreshCommand), nameof(NewBranchCommand), nameof(CloneCommand),
        nameof(OpenProjectCommand), nameof(ChooseFolderCommand), nameof(NewProjectCommand), nameof(SaveAsProjectCommand), nameof(EditProjectCommand), nameof(EditListedProjectCommand))]
    private bool _isBusy;

    public bool IsIdle => !IsBusy;

    public static MainViewModel Create()
    {
        var git = new GitRunner();
        return new MainViewModel(new SettingsStore(SettingsStore.DefaultFile), new ConsoleLauncher(git), git, new PullRequestClient());
    }

    /// <summary>Finds the accounts to offer per connection. Tests replace it to stay away from the real ones.</summary>
    public delegate Task<Dictionary<string, SortedSet<string>>> AccountFinder(GitRunner git, IReadOnlyCollection<Connection> connections,
        IEnumerable<RemoteInfo> remotes);

    private readonly AccountFinder _findAccounts;

    public MainViewModel(SettingsStore store, IConsoleLauncher launcher, GitRunner git, IPullRequestSource prSource,
        AccountFinder? findAccounts = null)
    {
        (_store, _launcher, _git, _prSource) = (store, launcher, git, prSource);
        _findAccounts = findAccounts ?? ((g, c, r) => KnownAccounts.FindAsync(g, c, r));
        Settings = store.Load();
        ApplyGitPath();
        ApplyEditor();
        ApplyMergeTool();
        ApplyAccounts();
        UpdateConnections();
        _favourites = new HashSet<string>(Settings.Favourites, PathComparer);
        _folder = Settings.Folder;
        _project = Settings.Projects.FirstOrDefault(p => p.Name == Settings.Project);
        _updates = UpdatesViewModel.CreateDefault(this);
        UpdateView();
    }

    /// <summary>Height of an open repository's panels. Saved by <see cref="SavePanelHeight"/>, not on every step of a drag.</summary>
    public double PanelHeight
    {
        get => Math.Clamp(Settings.PanelHeight, 320, 4000);
        set
        {
            var old = PanelHeight;
            Settings.PanelHeight = Math.Round(value);
            Settings.PanelHeight = PanelHeight;
            if (PanelHeight != old) OnPropertyChanged();
        }
    }

    public void SavePanelHeight() => Save();

    // ---- preferences ----

    public string Theme
    {
        get => Settings.Theme;
        set { if (value is null || value == Settings.Theme) return; Settings.Theme = value; Save(); OnPropertyChanged(); ThemeChanged?.Invoke(value); }
    }

    public string Console
    {
        get => OpenTargets.Contains(Settings.Console) ? Settings.Console : OpenTargets[0];
        set { if (value is null || value == Console) return; Settings.Console = value; Save(); OnPropertyChanged(); }
    }

    public string MainBranches
    {
        get => Settings.MainBranches;
        set { Settings.MainBranches = value; Save(); UpdateLabels(); }
    }

    public string PullRequestTargets
    {
        get => Settings.PullRequestTargets;
        set
        {
            value = (value ?? "").Trim();
            if (value == Settings.PullRequestTargets) return;
            Settings.PullRequestTargets = value;
            Save();
            OnPropertyChanged();
            _ = CheckPullRequestsAsync();
        }
    }

    /// <summary>Git executable or folder; empty detects it.</summary>
    public string GitPath
    {
        get => Settings.GitPath;
        set
        {
            value = (value ?? "").Trim().Trim('"');
            if (value == Settings.GitPath) return;
            Settings.GitPath = value;
            Save();
            ApplyGitPath();
            OnPropertyChanged();
            if (RefreshCommand.CanExecute(null)) RefreshCommand.Execute(null);
        }
    }

    private void ApplyGitPath()
    {
        // A configured location that is wrong is reported, rather than quietly using another git.
        _git.Executable = Settings.GitPath == "" ? GitLocator.Detect() : GitLocator.Resolve(Settings.GitPath);
        IsGitMissing = _git.Executable == null;
        GitInfo = _git.Executable is { } exe ? (Settings.GitPath == "" ? "Detected: " : "Using: ") + exe
            : Settings.GitPath == "" ? "git was not found. Set its location here." : "There is no git in this location.";
        OpenTargets = [.. _launcher.Consoles, _launcher.FolderName];
        OnPropertyChanged(nameof(OpenTargets));
        OnPropertyChanged(nameof(Console));
    }

    /// <summary>Editor executable; empty uses VS Code when found, otherwise the system default.</summary>
    public string Editor
    {
        get => Settings.Editor;
        set
        {
            value = (value ?? "").Trim().Trim('"');
            if (value == Settings.Editor) return;
            Settings.Editor = value;
            Save();
            OnPropertyChanged();
            ApplyEditor();
        }
    }

    [ObservableProperty] private string _editorInfo = "";
    [ObservableProperty] private bool _isEditorMissing;

    private void ApplyEditor()
    {
        var resolved = EditorLocator.Resolve(Settings.Editor);
        IsEditorMissing = Settings.Editor != "" && !File.Exists(Settings.Editor);
        EditorInfo = IsEditorMissing ? "There is no editor at this location."
            : Settings.Editor != "" ? "Using: " + Settings.Editor
            : resolved != null ? "Detected VS Code: " + resolved
            : "VS Code was not found, so files open in the system's default app.";
    }

    /// <summary>Returns an error, or null.</summary>
    public string? EditFile(string file)
    {
        try { _launcher.Edit(file, IsEditorMissing ? throw new InvalidOperationException("The editor set in Preferences was not found") : EditorLocator.Resolve(Settings.Editor) ?? ""); return null; }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or IOException) { return "Could not open the editor: " + e.Message; }
    }

    /// <summary>Merge tool executable; empty uses the first known one found.</summary>
    public string MergeTool
    {
        get => Settings.MergeTool;
        set
        {
            value = (value ?? "").Trim().Trim('"');
            if (value == Settings.MergeTool) return;
            Settings.MergeTool = value;
            Save();
            OnPropertyChanged();
            ApplyMergeTool();
        }
    }

    [ObservableProperty] private string _mergeToolInfo = "";
    [ObservableProperty] private bool _isMergeToolWrong;

    private void ApplyMergeTool()
    {
        var tool = FindMergeTool(out var problem);
        IsMergeToolWrong = tool == null && Settings.MergeTool != "";
        MergeToolInfo = tool == null ? problem
            : (Settings.MergeTool == "" ? "Detected " : "Using ") + $"{MergeTools.Find(tool)?.Name}: {tool}";
    }

    /// <summary>The program to use, or null with what is wrong.</summary>
    public string? FindMergeTool(out string problem)
    {
        problem = "";
        if (Settings.MergeTool is { Length: > 0 } set)
        {
            if (!File.Exists(set)) problem = "There is no merge tool at the location set in Preferences.";
            else if (MergeTools.Find(set) == null) problem = $"Gitdrasil does not know how to start {Path.GetFileName(set)}. It knows {MergeTools.Names}.";
            return problem == "" ? set : null;
        }
        var found = _launcher.FindMergeTool();
        if (found == null) problem = $"No merge tool was found. Install one, or set its location in Preferences: {MergeTools.Names}.";
        return found;
    }

    /// <summary>Returns an error, or null.</summary>
    public string? OpenMergeTool(MergeFiles files, string tool)
    {
        try { _launcher.Merge(files, tool); return null; }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or IOException) { return "Could not open the merge tool: " + e.Message; }
    }

    /// <summary>Returns an error, or null.</summary>
    public string? RevealFile(string file)
    {
        try { _launcher.Reveal(file); return null; }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or IOException) { return "Could not open the folder: " + e.Message; }
    }

    /// <summary>Sets the account for a connection; empty clears it. Returns an error, or null.</summary>
    public string? SetAccount(Connection c, string user)
    {
        user = (user ?? "").Trim();
        if (user != "" && !RemoteInfo.IsValidUser(user)) return "No spaces or control characters";
        if (user == (Settings.Accounts.GetValueOrDefault(c.Key) ?? "")) return null;
        if (user == "") Settings.Accounts.Remove(c.Key); else Settings.Accounts[c.Key] = user;
        Save();
        ApplyAccounts();
        _all.ForEach(r => r.ShowAccount());
        _ = CheckPullRequestsAsync();
        return null;
    }

    /// <summary>Fills each connection's list with the accounts git and the credential manager already know.</summary>
    public async Task FindAccountsAsync()
    {
        var connections = Connections.ToList();
        if (connections.Count == 0 || _git.Executable == null) return;
        try
        {
            var found = await _findAccounts(_git, [.. connections.Select(c => c.Connection)], [.. _all.Select(r => r.Remote)]);
            foreach (var c in connections)
                if (found.TryGetValue(c.Connection.Key, out var users)) c.SetKnown(users);
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            // The list stays as it is; the account can still be typed.
        }
    }

    private void ApplyAccounts() => _git.ConfigOverrides =
    [
        .. Settings.Accounts.Where(a => RemoteInfo.IsValidUser(a.Value))
            .Select(a => (Connection.FromKey(a.Key), a.Value)).Where(a => a.Item1 != null)
            .Select(a => KeyValuePair.Create(a.Item1!.ConfigKey, a.Value)),
    ];

    private bool UpdateConnections()
    {
        var keys = _all.Select(r => r.Remote.Connection?.Key).OfType<string>()
            .Concat(Settings.Accounts.Keys).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(Connection.FromKey).OfType<Connection>().OrderBy(c => c.Title, StringComparer.OrdinalIgnoreCase).ToList();
        if (keys.Select(k => k.Key).SequenceEqual(Connections.Select(c => c.Connection.Key))) return false; // keep what is being typed
        Connections.Clear();
        foreach (var c in keys) Connections.Add(new ConnectionViewModel(this, c));
        OnPropertyChanged(nameof(HasConnections));
        _ = FindAccountsAsync();
        return true;
    }

    public bool HasConnections => Connections.Count > 0;

    public decimal? ScanDepth
    {
        get => Settings.ScanDepth;
        set
        {
            if (value is not { } v) return; // being typed
            var depth = (int)Math.Clamp(v, 1, 6);
            if (depth == Settings.ScanDepth) return;
            Settings.ScanDepth = depth;
            Save();
            _ = RefreshSoonAsync(depth);
        }
    }

    /// <summary>Once the number stays the same for a moment, and whatever is running has finished.</summary>
    private async Task RefreshSoonAsync(int depth)
    {
        await Task.Delay(500);
        while (IsBusy) await Task.Delay(100);
        if (depth == Settings.ScanDepth && depth != _scannedDepth) await RefreshAsync();
    }

    private int _scannedDepth;

    public decimal? Parallel
    {
        get => Settings.Parallel;
        set { Settings.Parallel = (int)Math.Clamp(value ?? 6, 1, 16); Save(); }
    }

    public void SaveSettings() => Save();

    private void Save()
    {
        try { _store.Save(Settings); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { StatusText = "Could not save preferences: " + e.Message; }
    }

    // ---- loading ----

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task RefreshAsync()
    {
        var (folders, leftOut) = (OpenFolders, Project?.LeftOut ?? []);
        _notFound = "";
        if (folders.Count == 0)
        {
            _all.Clear();
            StatusText = "";
            UpdateView();
            _ = CheckPullRequestsAsync(); // clears what was there
            return;
        }
        IsBusy = true;
        StatusText = "Looking for repositories…";
        try
        {
            var depth = _scannedDepth = Settings.ScanDepth;
            var (paths, missing) = await Task.Run(() => Gitdrasil.Core.Project.Scan(folders, leftOut, depth));
            if (missing.Count > 0) _notFound = "Folder not found: " + string.Join(", ", missing);
            else if (Project == null && Settings.Folder != folders[0]) { Settings.Folder = folders[0]; Save(); }
            var known = _all.ToDictionary(r => r.Path, PathComparer);
            _all.Clear();
            foreach (var p in paths)
                _all.Add(known.TryGetValue(p, out var r) ? r
                    : new RepoViewModel(new GitRepo(p, _git), this) { IsFavourite = _favourites.Contains(p) });
            foreach (var r in _all) r.SetResult(RowState.Idle, "");
            await ReloadAllAsync();
            using (var gate = new SemaphoreSlim(8))
                await Task.WhenAll(_all.Select(async r =>
                {
                    await gate.WaitAsync();
                    try { await r.LoadRemoteAsync(); } finally { gate.Release(); }
                }));
            if (!UpdateConnections()) _ = FindAccountsAsync(); // accounts may have been added since
            var count = _all.Count == 1 ? "1 repository" : $"{_all.Count} repositories";
            StatusText = IsGitMissing ? GitInfo
                : _notFound == "" ? count
                : _all.Count == 0 ? _notFound : $"{count}. {_notFound}";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            StatusText = e.Message;
        }
        finally { IsBusy = false; }
        UpdateView();
        _ = CheckPullRequestsAsync();
    }

    /// <summary>Looks up open pull requests in the background. Starting again replaces a check still under way.</summary>
    public async Task CheckPullRequestsAsync()
    {
        _prCts?.Cancel();
        var cts = _prCts = new CancellationTokenSource();
        var targets = Settings.PullRequestTargetNames();
        var repos = _all.ToList();
        if (targets.Count == 0 || IsGitMissing || repos.Count == 0)
        {
            repos.ForEach(r => r.SetPullRequests(null));
            PrText = "";
            return;
        }
        PrText = "Checking pull requests…";
        _prSource.Reset();
        using var gate = new SemaphoreSlim(6);
        await Task.WhenAll(repos.Select(async r =>
        {
            await gate.WaitAsync();
            try
            {
                if (cts.IsCancellationRequested) return;
                PullRequestResult result;
                try { result = await _prSource.GetAsync(r.Repo, targets, cts.Token); }
                catch (OperationCanceledException) { return; }
                catch (Exception e) { result = new([], e.Message); }
                if (!cts.IsCancellationRequested) r.SetPullRequests(result);
            }
            finally { gate.Release(); }
        }));
        if (cts.IsCancellationRequested) return;
        var unknown = repos.Count(r => r.IsPrUnknown);
        PrText = $"{repos.Count(r => r.HasOwnPr)} on a branch with a PR to {string.Join(", ", targets)}" + (unknown > 0 ? $" · {unknown} not checked" : "");
    }

    /// <summary>Re-reads statuses without rescanning, e.g. when coming back from a console.</summary>
    public async Task RefreshStatusesAsync()
    {
        if (IsBusy || _refreshing) return;
        _refreshing = true;
        try { await ReloadAllAsync(); }
        finally { _refreshing = false; }
        UpdateView();
    }

    private async Task ReloadAllAsync()
    {
        using var gate = new SemaphoreSlim(8);
        await Task.WhenAll(_all.ToList().Select(async r =>
        {
            await gate.WaitAsync();
            try { await r.ReloadAsync(); } finally { gate.Release(); }
        }));
        Repaint();
    }

    public void Repaint()
    {
        var colours = _palette.Assign(_all.Where(r => r.BranchName != "" && !r.IsDetached).Select(r => r.BranchName));
        var dark = IsDark();
        foreach (var r in _all)
            r.Paint(!r.IsDetached && colours.TryGetValue(r.BranchName, out var c) ? c : null, dark);
    }

    // ---- filtering, favourites, selection ----

    partial void OnNameFilterChanged(string value) => UpdateView();
    partial void OnBranchFilterChanged(string? oldValue, string newValue)
    {
        if (string.IsNullOrWhiteSpace(oldValue) && IsBranchSearch) _ = FindBranchesAsync();
        UpdateView();
    }

    public bool IsBranchSearch => !string.IsNullOrWhiteSpace(BranchFilter);
    private bool _findingBranches;

    /// <summary>
    /// Reads every repository's branches when a search starts; until then nothing needs them. While the search is on,
    /// they are read again with the status.
    /// </summary>
    private async Task FindBranchesAsync()
    {
        if (_findingBranches) return;
        _findingBranches = true;
        try
        {
            using var gate = new SemaphoreSlim(8);
            await Task.WhenAll(_all.ToList().Select(async r =>
            {
                await gate.WaitAsync();
                try { await r.FindBranchesAsync(); } finally { gate.Release(); }
            }));
        }
        finally { _findingBranches = false; }
        UpdateView();
    }

    /// <summary>A click on a branch label searches for that branch; a second click ends the search.</summary>
    public void SearchBranch(string branch) => BranchFilter = BranchFilter == branch ? "" : branch;

    private void UpdateView()
    {
        var name = (NameFilter ?? "").Trim();
        var branch = (BranchFilter ?? "").Trim();
        var shown = _all
            .Where(r => r.Name.Contains(name, StringComparison.OrdinalIgnoreCase)
                     && r.MatchBranch(branch))
            .OrderBy(r => r.IsOnBranch(branch) ? 0 : 1) // while searching for a branch, those on it come first
            .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Path, PathComparer).ToList();
        Favourites.SetRepos(shown.Where(r => r.IsFavourite).ToList());
        Others.SetRepos(shown.Where(r => !r.IsFavourite).ToList());
        EmptyText = shown.Count > 0 ? ""
            : OpenFolders.Count == 0 ? "Open a folder, or create a project, to list its git repositories."
            : _all.Count == 0 && _notFound != "" ? _notFound
            : _all.Count == 0 ? $"No git repositories found in this {(Project == null ? "folder" : "project")}."
            : _findingBranches ? "Searching the branches…"
            : "No repository matches the search.";
        UpdateLabels();
    }

    public void SetFavourite(RepoViewModel r, bool value)
    {
        r.IsFavourite = value;
        if (value) _favourites.Add(r.Path); else _favourites.Remove(r.Path);
        Settings.Favourites = [.. _favourites.Order(PathComparer)];
        Save();
        UpdateView();
    }

    public void OnSelectionChanged()
    {
        if (_bulkSelecting) return;
        foreach (var g in Groups) g.UpdateCheck();
        UpdateLabels();
    }

    private IEnumerable<RepoViewModel> Shown => Favourites.Repos.Concat(Others.Repos);

    private void Select(Action change)
    {
        _bulkSelecting = true;
        try { change(); } finally { _bulkSelecting = false; }
        OnSelectionChanged();
    }

    public void ToggleSelection(RepoViewModel r)
    {
        _anchor = r;
        r.IsSelected = !r.IsSelected;
    }

    public void SelectRange(RepoViewModel to)
    {
        var list = Shown.ToList();
        int a = _anchor == null ? -1 : list.IndexOf(_anchor), b = list.IndexOf(to);
        if (a < 0) a = b;
        Select(() => { for (var i = Math.Min(a, b); i <= Math.Max(a, b); i++) list[i].IsSelected = true; });
        _anchor ??= to;
    }

    [RelayCommand]
    private void ClearSelection() => Select(() => _all.ForEach(r => r.IsSelected = false));

    /// <summary>Selected repositories (even when the search hides them), or everything listed when none are selected.</summary>
    private List<RepoViewModel> Targets()
    {
        var selected = _all.Where(r => r.IsSelected).ToList();
        return selected.Count > 0 ? selected : Shown.ToList();
    }

    private string MainName => Settings.MainNames().FirstOrDefault() ?? "master";

    private void UpdateLabels()
    {
        var n = Targets().Count;
        HasSelection = _all.Any(r => r.IsSelected);
        var hidden = _all.Count(r => r.IsSelected) - Shown.Count(r => r.IsSelected);
        SelectionText = !HasSelection ? "" : $"{n} selected" + (hidden > 0 ? $" ({hidden} hidden by search)" : "");
        var scope = HasSelection ? $"{n} selected" : $"all {n}";
        FetchLabel = $"Fetch {scope}";
        PullLabel = $"Pull {scope}";
        PurgeLabel = $"Purge {scope}";
        MainLabel = $"Update {MainName} · {scope}";
    }

    // ---- operations ----

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private Task FetchAsync() => RunAsync("Fetch", (r, i, ct) => r.FetchAsync(i, ct));

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private Task PullAsync() => RunAsync("Pull", (r, i, ct) => r.PullAsync(i, ct));

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task PurgeAsync()
    {
        if (!HasSelection && Shown.Any() && !await Confirm($"Purge branches in all {Shown.Count()} repositories?",
                "Nothing is selected, so this applies to every repository listed. Local branches whose remote branch is gone are deleted, " +
                "unless they have commits that were never pushed, are checked out, or are a main branch.", "Purge"))
            return;
        var names = Settings.MainNames();
        await RunAsync("Purge", (r, i, ct) => r.PurgeAsync(names, i, ct));
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task UpdateMainAsync()
    {
        var names = Settings.MainNames();
        if (names.Count == 0) { StatusText = "Set a main branch name in Preferences first"; return; }
        if (!HasSelection && Shown.Any() && !await Confirm($"Switch all {Shown.Count()} repositories to {MainName}?",
                "Nothing is selected, so this applies to every repository listed. Repositories with uncommitted changes on another branch are skipped.", "Switch"))
            return;
        await RunAsync($"Update {MainName}", (r, i, ct) => r.UpdateMainAsync(names, i, ct));
    }

    [RelayCommand(CanExecute = nameof(CanCreateBranch))]
    private async Task NewBranchAsync()
    {
        var targets = _all.Where(r => r.IsSelected).ToList();
        if (targets.Count == 0) return;
        var name = await AskBranchName([.. targets.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).Select(r => $"{r.Name}  (from {r.BranchName})")],
            n => GitRepo.CheckBranchNameAsync(_git, targets[0].Path, n));
        if (name != null) await RunAsync("New branch", (r, _, _) => r.CreateBranchAsync(name), targets, checkPrs: false);
    }

    private bool CanCreateBranch => IsIdle && HasSelection;

    /// <summary>Clones a repository into a chosen folder, then shows it in the list.</summary>
    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task CloneAsync()
    {
        // Next to a repository rather than inside it.
        string[] places = [.. OpenFolders.Select(f => Gitdrasil.Core.Project.IsRepo(f) ? System.IO.Path.GetDirectoryName(f) ?? f : f).Distinct(PathComparer)];
        if (await AskClone(places) is not { } request || IsBusy) return;
        IsBusy = true;
        var running = true;
        var result = OpResult.Skip("Cancelled");
        using (var cts = _cts = new CancellationTokenSource())
            try
            {
                StatusText = $"Cloning {request.Name}…";
                var progress = new Progress<string>(l => { if (running && !cts.IsCancellationRequested) StatusText = $"Cloning {request.Name}: {l}"; });
                var report = ((IProgress<string>)progress).Report;
                // As for the other operations: a sign-in window only when git cannot do without.
                result = await request.RunAsync(_git, false, cts.Token, report);
                if (result.Outcome == Outcome.NeedsSignIn && !cts.IsCancellationRequested)
                {
                    StatusText = $"Cloning {request.Name}: waiting for sign-in";
                    result = await request.RunAsync(_git, true, cts.Token, report);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { result = new OpResult(Outcome.Failed, e.Message); }
            finally
            {
                running = false;
                _cts = null;
                IsBusy = false;
            }

        // git keeps the clone when only checking out its files failed, so it is listed then too.
        var target = request.Target;
        if (!System.IO.Path.Exists(System.IO.Path.Combine(target, ".git")))
        {
            StatusText = $"Clone {request.Name}: {FirstLine(result.Message)}";
            if (result.Outcome is Outcome.Failed or Outcome.NeedsSignIn) await ShowMessage($"{request.Name} was not cloned", result.Message);
            return;
        }
        RepoViewModel? Listed() => _all.FirstOrDefault(r => PathComparer.Equals(r.Path, target));
        var parent = System.IO.Path.GetDirectoryName(target)!;
        if (Project is { } project)
        {
            if (project.LeftOut.Contains(target, PathComparer)) AddToProject(project, target); // cloned again, so it is wanted
            await RefreshAsync();
            if (Listed() == null && await Confirm($"Add {request.Name} to {project.Name}?",
                    $"It is cloned into {parent}, which is not one of the project's folders.", "Add"))
            {
                AddToProject(project, target);
                await RefreshAsync();
            }
        }
        else
        {
            if (Directory.Exists(Folder.Trim())) await RefreshAsync(); else await OpenFolderAsync(parent);
            if (Listed() == null && await Confirm($"Open {parent}?",
                    $"{request.Name} is cloned there, but the folder open now does not list it. Open its folder instead?", "Open"))
                await OpenFolderAsync(parent);
        }
        if (Listed() is not { } row)
        {
            StatusText = $"Cloned {target}";
            return;
        }
        if (!Shown.Contains(row)) (NameFilter, BranchFilter) = ("", "");
        row.SetResult(result.Outcome == Outcome.Success ? RowState.Success : RowState.Failed, result.Message);
        StatusText = $"{row.Name}: {row.Message}";
        ScrollTo(row);
    }

    private static string FirstLine(string text) => text.Split('\n')[0].Trim();

    [RelayCommand]
    private void Cancel()
    {
        StatusText = "Cancelling…";
        _cts?.Cancel();
    }

    private async Task RunAsync(string verb, Func<GitRepo, bool, CancellationToken, Task<OpResult>> op,
        List<RepoViewModel>? targets = null, bool checkPrs = true)
    {
        targets ??= Targets();
        if (IsBusy || targets.Count == 0) return;
        IsBusy = true;
        using var cts = _cts = new CancellationTokenSource();
        try
        {
            foreach (var r in targets) r.SetResult(RowState.Queued, "");
            var done = 0;
            StatusText = $"{verb}: 0 of {targets.Count}";
            var signIn = new List<RepoViewModel>();

            // First pass: in parallel, with sign-in windows suppressed so many repos cannot open many windows.
            using (var gate = new SemaphoreSlim(Settings.Parallel))
                await Task.WhenAll(targets.Select(async r =>
                {
                    await gate.WaitAsync();
                    try
                    {
                        if (await StepAsync(r, false) == Outcome.NeedsSignIn) signIn.Add(r);
                        StatusText = $"{verb}: {++done} of {targets.Count}";
                    }
                    finally { gate.Release(); }
                }));

            // Second pass: one repo per account may show a sign-in window, one account at a time.
            // Once that worked the account's other repos need no window and run in parallel.
            var accounts = new Dictionary<string, List<RepoViewModel>>();
            foreach (var r in signIn)
            {
                var key = await r.Repo.GetSignInKeyAsync();
                if (!accounts.TryGetValue(key, out var list)) accounts[key] = list = [];
                list.Add(r);
            }
            foreach (var (key, repos) in accounts)
            {
                StatusText = $"{verb}: waiting for sign-in to {key}";
                var signedIn = await StepAsync(repos[0], true) != Outcome.NeedsSignIn;
                using var gate = new SemaphoreSlim(Settings.Parallel);
                await Task.WhenAll(repos.Skip(1).Select(async r =>
                {
                    if (!signedIn && !cts.IsCancellationRequested)
                    {
                        r.SetResult(RowState.Failed, "Sign-in needed\n" + r.Details);
                        return;
                    }
                    await gate.WaitAsync();
                    try { await StepAsync(r, true); } finally { gate.Release(); }
                }));
            }
            Repaint();
            UpdateView();
            int Count(RowState s) => targets.Count(r => r.State == s);
            StatusText = string.Join(", ", new[]
            {
                $"{verb}: {Count(RowState.Success)} succeeded",
                Count(RowState.Skipped) is > 0 and var s ? $"{s} skipped" : "",
                Count(RowState.Failed) is > 0 and var f ? $"{f} failed" : "",
                Count(RowState.Idle) is > 0 and var c ? $"{c} cancelled" : "",
            }.Where(x => x != ""));
        }
        finally
        {
            _cts = null;
            IsBusy = false;
        }
        if (checkPrs) _ = CheckPullRequestsAsync();

        async Task<Outcome> StepAsync(RepoViewModel r, bool interactive)
        {
            if (cts.IsCancellationRequested) { r.SetResult(RowState.Idle, "Cancelled"); return Outcome.Skipped; }
            return await RunOneAsync(r, () => op(r.Repo, interactive, cts.Token));
        }
    }

    /// <summary>Runs one operation. Every failure ends up on the row, so the other repos always continue.</summary>
    private static async Task<Outcome> RunOneAsync(RepoViewModel r, Func<Task<OpResult>> op)
    {
        r.SetResult(RowState.Running, "");
        OpResult result;
        var cancelled = false;
        try { result = await op(); }
        catch (OperationCanceledException) { (result, cancelled) = (OpResult.Skip("Cancelled"), true); }
        catch (Exception e) { result = new OpResult(Outcome.Failed, e.Message); }
        await r.ReloadAsync();
        r.SetResult(cancelled ? RowState.Idle : result.Outcome switch
        {
            Outcome.Success => RowState.Success,
            Outcome.Skipped => RowState.Skipped,
            _ => RowState.Failed,
        }, result.Message);
        return result.Outcome;
    }

    [RelayCommand]
    public async Task CheckoutAsync(BranchViewModel b)
    {
        if (b.IsCurrent) return;
        await RunOnRowAsync(b.Repo, () => b.Repo.Repo.CheckoutAsync(b.Branch));
    }

    /// <summary>Branch menu: the branch's page on its hosting service, where it is pushed.</summary>
    [RelayCommand]
    public async Task OpenBranchPageAsync(BranchViewModel b)
    {
        var (url, problem) = await b.Repo.Repo.GetBranchWebUrlAsync(b.Branch);
        if (url == null)
        {
            b.Repo.SetResult(RowState.Skipped, problem ?? "No web page for this branch");
            StatusText = $"{b.Repo.Name}: {b.Repo.Message}";
            return;
        }
        await OpenUri(new Uri(url));
    }

    /// <summary>Repository menu: the current branch's page where it is pushed, otherwise the repository's page.</summary>
    public async Task OpenRepoPageAsync(RepoViewModel r)
    {
        var (url, problem) = await r.Repo.GetRepoWebUrlAsync();
        if (url == null)
        {
            r.SetResult(RowState.Skipped, problem ?? "No web page for this repository");
            StatusText = $"{r.Name}: {r.Message}";
            return;
        }
        await OpenUri(new Uri(url));
    }

    /// <summary>Branch menu: merges the branch into the checked-out one, after asking.</summary>
    [RelayCommand]
    public async Task MergeAsync(BranchViewModel b)
    {
        if (b.IsCurrent) return;
        var into = b.Repo.BranchName;
        if (!await Confirm($"Merge {b.Name} into {into}?",
                $"{b.Repo.Name}: the commits of {b.Name} are added to {into}, with a merge commit when needed. " +
                "Nothing is pushed. If the merge conflicts, you can resolve it or undo it.", "Merge")) return;
        var resolving = false;
        await RunOnRowAsync(b.Repo, async () =>
        {
            var r = await b.Repo.Repo.MergeAsync(b.Branch, keepConflicts: true);
            if (!r.InConflict) return r;
            resolving = await AskResolve("This merge has conflicts", $"{b.Repo.Name}: {r.Message}. " +
                "Resolve them now, or undo the merge and leave the repository as it was.");
            if (resolving) return r with { Message = r.Message + "; resolve them to finish the merge" };
            var undo = await b.Repo.Repo.AbortMergeAsync();
            return undo.Outcome == Outcome.Success ? OpResult.Skip($"{r.Message}; the merge was undone") : undo;
        });
        if (!resolving) return;
        b.Repo.IsExpanded = true;
        await b.Repo.Tree.ShowConflictsAsync();
    }

    /// <summary>Runs one operation on one repository, with its result on the row and in the status bar.</summary>
    public async Task RunOnRowAsync(RepoViewModel r, Func<Task<OpResult>> op)
    {
        if (IsBusy || r.IsBusy) return;
        IsBusy = true; // also keeps bulk operations away from this repository
        try
        {
            await RunOneAsync(r, op);
            StatusText = $"{r.Name}: {r.Message}";
        }
        finally { IsBusy = false; }
        Repaint();
        UpdateView();
    }

    public void OpenConsole(RepoViewModel r)
    {
        if (_launcher.Consoles is not [var first, ..]) { StatusText = "No terminal application found"; return; }
        Open(r, Console == _launcher.FolderName ? first : Console);
    }

    public void OpenFolder(RepoViewModel r) => Open(r, _launcher.FolderName);

    /// <summary>Double-click: whatever is chosen in Preferences.</summary>
    public void OpenDefault(RepoViewModel r) => Open(r, Console);

    private void Open(RepoViewModel r, string app)
    {
        try { _launcher.Open(r.Path, app); }
        catch (Exception e) { r.SetResult(RowState.Failed, $"Could not open {app}: {e.Message}"); }
    }
}

/// <summary>One connection in the preferences: a list of accounts, starting with "Git decides".</summary>
public partial class ConnectionViewModel : ObservableObject
{
    // Both contain a space, so they cannot be confused with a user name.
    public const string GitDecides = "Git decides";
    public const string OtherAccount = "Other account…";

    private readonly MainViewModel _main;
    private SortedSet<string> _known = new(StringComparer.OrdinalIgnoreCase);

    public ConnectionViewModel(MainViewModel main, Connection connection)
    {
        (_main, Connection) = (main, connection);
        UpdateChoices();
    }

    public Connection Connection { get; }
    public string Title => Connection.Title;
    public System.Collections.ObjectModel.ObservableCollection<string> Choices { get; } = [];

    [ObservableProperty] private string _error = "";
    [ObservableProperty] private bool _isTyping;
    [ObservableProperty] private string _typed = "";

    /// <summary>The saved account; empty when git decides.</summary>
    public string User
    {
        get => _main.Settings.Accounts.GetValueOrDefault(Connection.Key) ?? "";
        set
        {
            Error = _main.SetAccount(Connection, value) ?? "";
            if (Error == "") IsTyping = false;
            UpdateChoices();
            OnPropertyChanged();
            OnPropertyChanged(nameof(Selected));
        }
    }

    /// <summary>The item shown in the list. Picking "Other account…" opens a box to type one.</summary>
    public string? Selected
    {
        get => IsTyping ? OtherAccount : User == "" ? GitDecides : User;
        set
        {
            if (value is null || value == Selected) return;
            if (value == OtherAccount) { (Typed, Error, IsTyping) = ("", "", true); OnPropertyChanged(); return; }
            IsTyping = false;
            User = value == GitDecides ? "" : value;
        }
    }

    /// <summary>Applies what was typed in the "Other account…" box.</summary>
    public void ApplyTyped()
    {
        if (Typed.Trim() == "") { CancelTyping(); return; }
        User = Typed;
    }

    public void CancelTyping()
    {
        (IsTyping, Error) = (false, "");
        OnPropertyChanged(nameof(Selected));
    }

    public void SetKnown(IEnumerable<string> users)
    {
        _known = new(users, StringComparer.OrdinalIgnoreCase);
        UpdateChoices();
    }

    private void UpdateChoices()
    {
        var users = new SortedSet<string>(_known, StringComparer.OrdinalIgnoreCase);
        if (User != "") users.Add(User);
        string[] wanted = [GitDecides, .. users, OtherAccount];
        if (wanted.SequenceEqual(Choices)) return;
        // Change the list in place, so the item shown does not flicker to empty.
        for (var i = Choices.Count - 1; i >= 0; i--) if (!wanted.Contains(Choices[i])) Choices.RemoveAt(i);
        for (var i = 0; i < wanted.Length; i++)
            if (i >= Choices.Count || Choices[i] != wanted[i]) Choices.Insert(i, wanted[i]);
        OnPropertyChanged(nameof(Selected));
    }
}

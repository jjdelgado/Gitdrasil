using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Gitdrasil.App;
using Gitdrasil.Core;
using Xunit;

namespace Gitdrasil.Tests;

/// <summary>Drives the real window with simulated input. Set GITDRASIL_SHOTS to a folder to save screenshots.</summary>
public sealed class UiTests : IDisposable
{
    private sealed class FakeLauncher : IConsoleLauncher
    {
        public List<string> Opened { get; } = [];
        public List<string> Apps { get; } = [];
        public IReadOnlyList<string> Consoles => ["Git Bash", "Other"];
        public string FolderName => "Folder";
        public void Open(string path, string app) { Opened.Add(Path.GetFileName(path)); Apps.Add(app); }
        public List<string> Revealed { get; } = [];
        public List<(string File, string Editor)> Edited { get; } = [];
        public void Reveal(string file) => Revealed.Add(file);
        public void Edit(string file, string editor) => Edited.Add((file, editor));
        public List<(MergeFiles Files, string Tool)> Merged { get; } = [];
        public string? MergeTool { get; set; } = "/tools/meld";
        public string? FindMergeTool() => MergeTool;
        public void Merge(MergeFiles files, string tool) => Merged.Add((files, tool));
    }

    private sealed class FakePrs : IPullRequestSource
    {
        public Dictionary<string, PullRequestResult> Results { get; } = [];
        public int Calls;
        public void Reset() { }
        public Task<PullRequestResult> GetAsync(GitRepo repo, IReadOnlyList<string> targets, CancellationToken ct)
        {
            Calls++;
            var r = Results.GetValueOrDefault(Path.GetFileName(repo.Path), new([]));
            return Task.FromResult(r with { Items = [.. r.Items.Where(p => targets.Contains(p.Target))] });
        }
    }

    public static class HeadlessApp
    {
        public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App.App>().UseSkia().WithInterFont()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
    }

    private static readonly HeadlessUnitTestSession Session = HeadlessUnitTestSession.StartNew(typeof(HeadlessApp));
    private readonly Sandbox _s = new();
    private readonly FakeLauncher _launcher = new();
    private readonly FakePrs _prs = new();
    private MainViewModel _vm = null!;
    private MainWindow _w = null!;

    private bool UseRealPrs { get; set; }
    private Func<MainViewModel, UpdatesViewModel>? MakeUpdates { get; set; }

    public void Dispose() => _s.Dispose();

    private Task Ui(Func<Task> test) => Session.Dispatch(async () =>
    {
        new SettingsStore(_s.SettingsFile).Save(new Settings { Folder = _s.Work, Theme = "Light" });
        await Open();
        try { await test(); } finally { _w.Close(); }
        return 0;
    }, CancellationToken.None);

    private async Task Open()
    {
        _vm = new MainViewModel(new SettingsStore(_s.SettingsFile), _launcher, new GitRunner(), UseRealPrs ? new PullRequestClient() : _prs,
            UseRealPrs ? null : FakeAccounts);
        if (MakeUpdates != null) _vm.Updates = MakeUpdates(_vm);
        _w = new MainWindow(_vm) { Width = 1280, Height = 800 };
        _w.Show();
        await Idle();
    }

    /// <summary>Accounts offered in the lists, instead of the real ones on this machine.</summary>
    private static Task<Dictionary<string, SortedSet<string>>> FakeAccounts(GitRunner git, IReadOnlyCollection<Connection> cs, IEnumerable<RemoteInfo> remotes) =>
        Task.FromResult(cs.ToDictionary(c => c.Key, c => new SortedSet<string>(c.IsAzure ? ["bob@example.com", "alice@example.com"] : ["octo"])));

    private async Task Idle()
    {
        for (var i = 0; i < 1500; i++)
        {
            await Task.Delay(20);
            if (!_vm.IsBusy) { _w.UpdateLayout(); return; }
        }
        throw new TimeoutException(_vm.StatusText);
    }

    private RepoViewModel Row(string name) => _vm.All.Single(r => r.Name == name);
    private string[] Shown(GroupViewModel g) => g.Repos.Select(r => r.Name).ToArray();

    private IEnumerable<T> Find<T>(Func<T, bool> f) where T : Control =>
        _w.GetVisualDescendants().OfType<T>().Where(c => c.IsEffectivelyVisible && f(c));

    private TextBlock Text(string text, object? context = null) =>
        Find<TextBlock>(t => t.Text == text && (context == null || t.DataContext == context)).First();

    private void Click(Control c, int times = 1, RawInputModifiers mods = RawInputModifiers.None)
    {
        _w.UpdateLayout();
        var p = c.TranslatePoint(new Point(Math.Min(8, c.Bounds.Width / 2), c.Bounds.Height / 2), _w)!.Value;
        // As a real mouse does, leave the last place first: its tooltip would catch the click if it covers the target.
        _w.MouseMove(new Point(1, 1), mods);
        Dispatcher.UIThread.RunJobs();
        _w.UpdateLayout();
        _w.MouseMove(p, mods);
        for (var i = 0; i < times; i++)
        {
            _w.MouseDown(p, MouseButton.Left, mods);
            _w.MouseUp(p, MouseButton.Left, mods);
        }
        Dispatcher.UIThread.RunJobs();
        _w.UpdateLayout();
    }

    private async Task Until(Func<bool> condition, string what)
    {
        for (var i = 0; i < 500; i++)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition()) { _w.UpdateLayout(); return; }
            await Task.Delay(20);
        }
        throw new TimeoutException(what);
    }

    /// <summary>
    /// An HTTP server on a free local port. A random port can be one Windows has reserved (Hyper-V and Docker reserve
    /// ranges), so the system picks one, and another is tried if it is taken before the server gets it.
    /// </summary>
    private static (System.Net.HttpListener Server, int Port) StartLocalServer()
    {
        for (var attempt = 0; ; attempt++)
        {
            int port;
            using (var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
            {
                probe.Start();
                port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
            }
            var server = new System.Net.HttpListener();
            server.Prefixes.Add($"http://127.0.0.1:{port}/");
            try { server.Start(); return (server, port); }
            catch (System.Net.HttpListenerException) when (attempt < 10) { server.Close(); }
        }
    }

    private void Shot(string name)
    {
        if (Environment.GetEnvironmentVariable("GITDRASIL_SHOTS") is { Length: > 0 } dir)
#pragma warning disable CS0618 // the encoder-options overload adds nothing here
            _w.CaptureRenderedFrame()?.Save(Path.Combine(dir, name + ".png"));
#pragma warning restore CS0618
    }

    [Fact]
    public Task Lists_sorted_and_favourites_persist() => Ui(async () =>
    {
        foreach (var n in new[] { "zeta", "Alpha", "mid" }) _s.Clone(n);
        _vm.RefreshCommand.Execute(null); await Idle();
        Assert.Equal(["Alpha", "mid", "zeta"], Shown(_vm.Others));
        Click(Text("☆", Row("zeta")));
        Assert.Equal(["zeta"], Shown(_vm.Favourites));
        Assert.Equal(["Alpha", "mid"], Shown(_vm.Others));
        _w.Close(); await Open();
        Assert.Equal(["zeta"], Shown(_vm.Favourites));
    });

    [Fact]
    public Task Search_by_name_and_branch() => Ui(async () =>
    {
        _s.Clone("one"); _s.Git(_s.Clone("two"), "checkout", "-q", "feature/a");
        _vm.RefreshCommand.Execute(null); await Idle();
        _vm.BranchFilter = "FEAT"; Assert.Equal(["two"], Shown(_vm.Others)); // on it: listed at once
        await Until(() => _vm.Others.Repos.Count == 2, "the one that only has it follows");
        Assert.Equal(["two", "one"], Shown(_vm.Others));
        _vm.NameFilter = "on"; Assert.Equal(["one"], Shown(_vm.Others));
        _vm.BranchFilter = ""; Assert.Equal(["one"], Shown(_vm.Others));

        // The ✕ shows only in a box with text, and empties it.
        Button Cross(string box) => Find<Button>(b => b.Classes.Contains("clearText") &&
                                                       b.FindAncestorOfType<TextBox>()?.Name == box).SingleOrDefault()!;
        _w.UpdateLayout();
        Assert.Null(Cross("BranchBox"));
        Click(Cross("NameBox"));
        Assert.Equal("", _vm.NameFilter);
        Assert.Equal(["one", "two"], Shown(_vm.Others));
        Assert.Null(Cross("NameBox"));
    });

    [Fact]
    public Task A_branch_is_found_in_every_repository_that_has_it() => Ui(async () =>
    {
        var a = _s.Clone("a"); var b = _s.Clone("b"); var c = _s.Clone("c");
        _s.Git(c, "checkout", "-q", "-b", "topic/ABC-1"); // checked out here
        _s.Git(b, "branch", "topic/abc-12");              // only a local branch here
        _vm.RefreshCommand.Execute(null); await Idle();

        _vm.BranchFilter = "abc-1";
        await Until(() => _vm.Others.Repos.Count == 2, "found in two");
        Assert.Equal(["c", "b"], Shown(_vm.Others)); // the one on it first
        Assert.Equal(("", "has topic/abc-12"), (Row("c").FoundBranch, Row("b").FoundBranch));
        Assert.True(Find<TextBlock>(t => t.Name == "FoundBranch" && t.Text == "has topic/abc-12").Any());

        // Someone pushes it: found after a fetch, without searching again.
        _s.Git(Path.Combine(_s.Work, "..", "seed-a"), "branch", "topic/ABC-1");
        _s.Push("a", "x.txt", "x", "topic/ABC-1");
        _vm.ClearSelectionCommand.Execute(null);
        Row("a").IsSelected = true;
        await _vm.FetchCommand.ExecuteAsync(null); await Idle();
        Assert.Equal(["c", "a", "b"], Shown(_vm.Others));
        Assert.Equal(("has topic/ABC-1 (remote)", "origin/topic/ABC-1  (remote)"), (Row("a").FoundBranch, Row("a").FoundBranchTip));
        _w.UpdateLayout(); Shot("branch-search");
        _vm.Theme = "Dark"; Dispatcher.UIThread.RunJobs(); _w.UpdateLayout(); Shot("branch-search-dark"); _vm.Theme = "Light";

        // The remote's name counts only with a slash.
        _vm.BranchFilter = "origin"; Assert.Empty(Shown(_vm.Others));
        Assert.Equal("No repository matches the search.", _vm.EmptyText);
        _vm.BranchFilter = "origin/topic"; Assert.Equal(["a"], Shown(_vm.Others));
        _vm.BranchFilter = "feature/";
        Assert.Equal(["a", "b", "c"], Shown(_vm.Others));
        Assert.Equal("has feature/a and 1 more", Row("a").FoundBranch);
        Assert.Equal("feature/a  (local)\norigin/feature/a  (remote)\norigin/feature/remote-only  (remote)", Row("a").FoundBranchTip);
        _vm.BranchFilter = "";
        Assert.Equal(["a", "b", "c"], Shown(_vm.Others));
        Assert.All(_vm.All, r => Assert.Equal("", r.FoundBranch));
    });

    [Fact]
    public Task Selection_by_group_branch_and_modifier_keys() => Ui(async () =>
    {
        foreach (var n in new[] { "a", "b", "c" }) _s.Clone(n);
        _s.Git(Path.Combine(_s.Work, "c"), "checkout", "-q", "feature/a");
        _vm.RefreshCommand.Execute(null); await Idle();
        string[] Sel() => _vm.All.Where(r => r.IsSelected).Select(r => r.Name).Order().ToArray();
        var group = Find<CheckBox>(c => c.DataContext is GroupViewModel).First();
        Click(group); Assert.Equal(["a", "b", "c"], Sel());
        Click(group); Assert.Empty(Sel());
        // A branch label searches for its branch, and a second click ends the search. Nothing is selected.
        await Task.Delay(700); // not a double-click
        Click(Text("feature/a", Row("c"))); Assert.Equal("feature/a", _vm.BranchFilter);
        await Until(() => _vm.Others.Repos.Count == 3, "all three have it");
        Assert.Equal(["c", "a", "b"], Shown(_vm.Others));
        await Task.Delay(700);
        Click(Text("feature/a", Row("c"))); Assert.Equal("", _vm.BranchFilter);
        Assert.Equal(["a", "b", "c"], Shown(_vm.Others));
        Assert.Empty(Sel());
        Row("a").IsSelected = Row("b").IsSelected = true;
        Assert.Null(_vm.Others.IsChecked);
        Assert.Equal("Fetch 2 selected", _vm.FetchLabel);
        _vm.NameFilter = "b"; Assert.Equal("2 selected (1 hidden by search)", _vm.SelectionText); _vm.NameFilter = "";
        _vm.ClearSelectionCommand.Execute(null);
        _w.UpdateLayout();
        Click(Text("a", Row("a")), mods: RawInputModifiers.Control); Assert.Equal(["a"], Sel());
        Click(Text("c", Row("c")), mods: RawInputModifiers.Shift); Assert.Equal(["a", "b", "c"], Sel());
        Click(Text("c", Row("c"))); Assert.Equal(["a", "b", "c"], Sel());
    });

    [Fact]
    public Task Double_click_opens_console_but_not_from_the_controls() => Ui(async () =>
    {
        _s.Clone("repo");
        _vm.RefreshCommand.Execute(null); await Idle();
        Click(Text("repo", Row("repo")), 2);
        Assert.Equal(["repo"], _launcher.Opened);
        Click(Find<CheckBox>(c => c.DataContext is RepoViewModel).First(), 2);
        Click(Text("☆", Row("repo")), 2);
        Assert.Single(_launcher.Opened);
    });

    [Fact]
    public Task Expanding_lists_branches_and_double_click_checks_out() => Ui(async () =>
    {
        var d = _s.Clone("repo");
        _vm.RefreshCommand.Execute(null); await Idle();
        Click(Text("▶", Row("repo")));
        await Task.Delay(800); _w.UpdateLayout();
        Shot("expanded");
        Click(Text("feature/a")); Assert.Equal("master", _s.Head(d));
        await Task.Delay(700);
        Assert.Empty(Find<TextBlock>(t => t.Text == "origin/feature/remote-only")); // remote branches start closed
        Click(Find<Button>(b => b.Name == "RemoteToggle" && b.DataContext == Row("repo")).Single());
        Click(Text("origin/feature/remote-only"), 2);
        await Idle();
        Assert.Equal("feature/remote-only", _s.Head(d));
        Assert.Equal("feature/remote-only", Row("repo").BranchName);
        Assert.Equal(3, Row("repo").LocalBranches.Count);
        Assert.Empty(_launcher.Opened);
    });

    [Fact]
    public Task Failing_repo_is_marked_and_the_rest_continue() => Ui(async () =>
    {
        foreach (var n in new[] { "aaa", "bad", "ccc" }) { _s.Clone(n); _s.Push(n); }
        _s.Git(Path.Combine(_s.Work, "bad"), "remote", "set-url", "origin", Path.Combine(_s.Work, "nowhere"));
        _s.Git(Path.Combine(_s.Work, "ccc"), "checkout", "-qb", "feature/shared");
        _s.Clone("ddd"); _s.Git(Path.Combine(_s.Work, "ddd"), "checkout", "-qb", "feature/shared");
        Sandbox.Write(Path.Combine(_s.Work, "ddd"), "new.txt", "");
        _vm.RefreshCommand.Execute(null); await Idle();
        _vm.SetFavourite(Row("ddd"), true);
        Click(_w.FindControl<Button>("PullButton")!); await Idle();
        Assert.Equal((RowState.Success, RowState.Failed, RowState.Skipped), (Row("aaa").State, Row("bad").State, Row("ccc").State));
        Assert.Equal("Pull: 1 succeeded, 2 skipped, 1 failed", _vm.StatusText);
        Assert.Equal(Row("ccc").BranchFill!.ToString(), Row("ddd").BranchFill!.ToString());
        Assert.NotEqual(Row("aaa").BranchFill!.ToString(), Row("ddd").BranchFill!.ToString());
        Shot("pull-light");
        _vm.Theme = "Dark"; Dispatcher.UIThread.RunJobs(); Shot("pull-dark");
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Expired_sign_in_asks_once_per_account(bool accepts) => Ui(async () =>
    {
        // Local server: 401 without credentials; with them, an empty repository or 401 again.
        var (server, port) = StartLocalServer();
        using var listening = server;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                var c = await server.GetContextAsync();
                if (c.Request.Headers["Authorization"] == null || !accepts)
                {
                    c.Response.StatusCode = 401;
                    c.Response.AddHeader("WWW-Authenticate", "Basic realm=\"x\"");
                }
                else c.Response.ContentType = "text/plain"; // "dumb" protocol: no refs
                c.Response.Close();
            }
        });
        // Stand-in for the credential manager: logs each time it would show a window.
        var windows = Path.Combine(_s.Work, "windows.log").Replace('\\', '/');
        var helper = $"!f() {{ [ \"$1\" = get ] || exit 0; [ \"$GCM_INTERACTIVE\" = never ] && exit 1; echo x >> '{windows}'; echo username=u; echo password=p; }}; f";
        foreach (var n in new[] { "a", "b", "c" })
        {
            var d = _s.Clone(n);
            _s.Git(d, "config", "--add", "credential.helper", "");
            _s.Git(d, "config", "--add", "credential.helper", helper);
            _s.Git(d, "config", "core.askPass", "true"); // no GUI fallback
            _s.Git(d, "remote", "set-url", "origin", $"http://127.0.0.1:{port}/org/{n}");
        }
        _s.Clone("ok");
        _vm.RefreshCommand.Execute(null); await Idle();
        Click(_w.FindControl<Button>("FetchButton")!); await Idle();
        Assert.True(Row("a").State == (accepts ? RowState.Success : RowState.Failed), Row("a").Details);
        Assert.Equal(accepts ? "Fetch: 4 succeeded" : "Fetch: 1 succeeded, 3 failed", _vm.StatusText);
        if (!accepts) Assert.Single(File.ReadAllLines(windows)); // the other two were not asked again
    });

    [Fact]
    public Task Only_selected_repos_are_touched() => Ui(async () =>
    {
        foreach (var n in new[] { "a", "b" }) { _s.Clone(n); _s.Push(n); }
        _vm.RefreshCommand.Execute(null); await Idle();
        Row("a").IsSelected = true;
        Click(_w.FindControl<Button>("FetchButton")!); await Idle();
        Assert.Equal(("↓1", ""), (Row("a").Sync, Row("b").Sync));
    });

    [Fact]
    public Task Update_master_on_everything_asks_first() => Ui(async () =>
    {
        var d = _s.Clone("a"); _s.Git(d, "checkout", "-q", "feature/a"); _s.Push("a");
        _vm.RefreshCommand.Execute(null); await Idle();
        var button = _w.FindControl<Button>("MainButton")!;
        Click(button);
        var dialog = _w.OwnedWindows.Single();
        dialog.Close(false); await Idle();
        Assert.Equal("feature/a", _s.Head(d));
        Row("a").IsSelected = true;
        Click(button); await Idle();
        Assert.Equal("master", _s.Head(d));
        Assert.Equal("On master. Pulled 1 commit", Row("a").Message);
    });

    [Fact]
    public Task Purge_on_everything_asks_first_then_deletes_gone_branches() => Ui(async () =>
    {
        var a = _s.Clone("a"); var b = _s.Clone("b");
        foreach (var d in new[] { a, b }) _s.Git(d, "push", "-q", "origin", "--delete", "feature/a");
        _s.Git(a, "branch", "-q", "--track", "feature/a2", "origin/feature/remote-only");
        _vm.RefreshCommand.Execute(null); await Idle();
        var button = _w.FindControl<Button>("PurgeButton")!;
        Assert.Equal("Purge all 2", button.Content);

        Click(button);
        _w.OwnedWindows.Single().Close(false); await Idle();
        Assert.Contains("feature/a", _s.Git(a, "branch"));

        Row("a").IsSelected = true;
        Assert.Equal("Purge 1 selected", button.Content);
        Click(button); await Idle();
        Assert.Equal(("Deleted 1: feature/a", RowState.Success), (Row("a").Message, Row("a").State));
        Assert.DoesNotContain("feature/a", _s.Git(a, "branch").Split('\n').Select(l => l.Trim()));
        Assert.Contains("feature/a2", _s.Git(a, "branch"));
        Assert.Contains("feature/a", _s.Git(b, "branch")); // not selected, not touched
        Assert.Equal("Purge: 1 succeeded", _vm.StatusText);
    });

    private static PullRequest Pr(int n, string? head, string target = "develop") => new(n, "Title " + n, head, target, "https://example.invalid/" + n);

    [Fact]
    public Task Pull_requests_are_shown_for_the_current_branch() => Ui(async () =>
    {
        foreach (var n in new[] { "own", "other", "none", "unknown", "fork", "tracking" }) _s.Clone(n);
        _s.Git(Path.Combine(_s.Work, "own"), "checkout", "-q", "feature/a");
        // named differently locally, but not pushed: it only tracks the target branch
        _s.Git(Path.Combine(_s.Work, "tracking"), "update-ref", "refs/remotes/origin/develop", "HEAD");
        _s.Git(Path.Combine(_s.Work, "tracking"), "checkout", "-q", "-b", "fresh", "--track", "origin/develop");
        _prs.Results["own"] = new([Pr(1, "feature/a"), Pr(2, "feature/b"), Pr(3, "feature/a", "test")]);
        _prs.Results["other"] = new([Pr(4, "feature/a")]);
        _prs.Results["unknown"] = new([], "Sign-in needed");
        _prs.Results["fork"] = new([Pr(5, null)]);
        _prs.Results["tracking"] = new([Pr(6, "develop")]);
        _vm.RefreshCommand.Execute(null); await Idle(); await _vm.CheckPullRequestsAsync();
        Assert.Equal(["PR #1 → develop", "1 other PR", "", "PR ?", "1 other PR", "1 other PR"],
            new[] { "own", "other", "none", "unknown", "fork", "tracking" }.Select(n => Row(n).PrLabel));
        Assert.Equal("1 on a branch with a PR to develop · 1 not checked", _vm.PrText);
        Shot("prs-light"); _vm.Theme = "Dark"; Dispatcher.UIThread.RunJobs(); Shot("prs-dark"); _vm.Theme = "Light";

        Uri? opened = null;
        _vm.OpenUri = u => { opened = u; return Task.CompletedTask; };
        _w.UpdateLayout();
        Click(Find<TextBlock>(t => t.Text == "PR #1 → develop" && t.IsEffectivelyVisible).First());
        Assert.Equal("https://example.invalid/1", opened?.AbsoluteUri);
        Assert.Empty(_launcher.Opened);

        // follows the branch without asking the server again
        var calls = _prs.Calls;
        await _vm.CheckoutAsync(new BranchViewModel(Row("other"), new Branch("feature/a", "feature/a", false, false)));
        Assert.True(Row("other").HasOwnPr);
        Assert.Equal(calls, _prs.Calls);

        _vm.PullRequestTargets = "test"; await Task.Delay(200);
        Assert.Equal("PR #3 → test", Row("own").PrLabel);
        _vm.PullRequestTargets = "develop, test"; await Task.Delay(200);
        Assert.Equal("PR #1 → develop PR #3 → test", Row("own").PrLabel);
        _vm.PullRequestTargets = ""; await Task.Delay(200);
        Assert.Equal(("", ""), (Row("own").PrLabel, _vm.PrText));
    });

    [Fact]
    public Task New_branch_needs_a_selection_and_touches_only_it() => Ui(async () =>
    {
        foreach (var n in new[] { "a", "b", "c" }) _s.Clone(n);
        _vm.RefreshCommand.Execute(null); await Idle();
        var button = _w.FindControl<Button>("NewBranchButton")!;
        Assert.False(button.IsEffectivelyEnabled);
        Click(button); Assert.Empty(_w.OwnedWindows);

        Row("a").IsSelected = Row("b").IsSelected = true;
        Dispatcher.UIThread.RunJobs();
        Click(button);
        var dialog = _w.OwnedWindows.Single();
        var box = dialog.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "BranchNameBox");
        async Task Submit(string name)
        {
            box.Text = name;
            var create = dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "CreateBranchButton");
            create.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(800);
        }
        await Submit("bad name");
        if (Environment.GetEnvironmentVariable("GITDRASIL_SHOTS") is { Length: > 0 })
#pragma warning disable CS0618
            dialog.CaptureRenderedFrame()?.Save(Path.Combine(Environment.GetEnvironmentVariable("GITDRASIL_SHOTS")!, "dialog.png"));
#pragma warning restore CS0618
        Assert.Single(_w.OwnedWindows); // stays open, showing why
        await Submit("feature/new"); await Idle();
        Assert.Empty(_w.OwnedWindows);
        Assert.Equal(["feature/new", "feature/new", "master"], new[] { "a", "b", "c" }.Select(n => _s.Head(Path.Combine(_s.Work, n))));
        Assert.Equal("New branch: 2 succeeded", _vm.StatusText);
    });

    private T Part<T>(string name) where T : Control => _w.OwnedWindows.Single().GetVisualDescendants().OfType<T>().Single(c => c.Name == name);

    private void Press(Button b)
    {
        b.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Opens the preferences with the button, and goes to a section.</summary>
    private async Task<Window> Preferences(string section = "")
    {
        await Task.Delay(700);
        Click(Find<Button>(b => b.Content as string == "Preferences").Single());
        await Until(() => _w.OwnedWindows.Count == 1, "preferences");
        if (section != "") Part<TabControl>("Sections").SelectedItem = Part<TabControl>("Sections").Items.OfType<TabItem>().Single(t => t.Header as string == section);
        Dispatcher.UIThread.RunJobs();
        _w.OwnedWindows.Single().UpdateLayout();
        return _w.OwnedWindows.Single();
    }

    private void DialogShot(string name)
    {
        if (Environment.GetEnvironmentVariable("GITDRASIL_SHOTS") is not { Length: > 0 } dir) return;
        _w.OwnedWindows.Single().UpdateLayout();
#pragma warning disable CS0618
        _w.OwnedWindows.Single().CaptureRenderedFrame()?.Save(Path.Combine(dir, name + ".png"));
#pragma warning restore CS0618
    }

    /// <summary>Opens the project drop-down and clicks an entry.</summary>
    private async Task Choose(string entry, string shot = "")
    {
        await Task.Delay(700);
        Click(_w.FindControl<Button>("ProjectButton")!);
        TextBlock? Entry() => _w.GetVisualDescendants().OfType<MenuItem>().SelectMany(m => m.GetVisualDescendants().OfType<TextBlock>()).FirstOrDefault(t => t.Text == entry);
        await Until(() => Entry() != null, "drop-down with " + entry);
        await Task.Delay(300); // it fades in
        if (shot != "") Shot(shot);
        Click(Entry()!);
    }

    [Fact]
    public Task Projects_are_created_switched_edited_and_deleted() => Ui(async () =>
    {
        _s.Clone("api", sub: "apps"); _s.Clone("web", sub: "apps"); _s.Clone("old", sub: "apps"); var deploy = _s.Clone("deploy", sub: "tools");
        var apps = Path.Combine(_s.Work, "apps");
        await _vm.OpenFolderAsync(apps);
        Assert.Equal(["api", "old", "web"], Shown(_vm.Others));
        Assert.Equal(("apps", $"not saved · {apps}"), (_vm.OpenName, _vm.OpenDetail));

        // Saving the open folder as a project, with one more folder (a repository) and one repository left out.
        _vm.PickFolders = (_, _) => Task.FromResult<IReadOnlyList<string>>([deploy, apps]);
        await Choose("Save as project…");
        Assert.Equal("apps", Part<TextBox>("ProjectNameBox").Text);
        CheckBox[] Boxes() => [.. Part<StackPanel>("ProjectFolders").GetVisualDescendants().OfType<CheckBox>()];
        await Until(() => Boxes().Length == 3, "repositories listed separately");
        Press(Part<Button>("AddFolderButton"));
        await Until(() => Part<StackPanel>("ProjectFolders").Children.OfType<TextBlock>().Any(t => t.Text == "This folder is a repository"), "deploy added");
        Assert.Equal(3, Boxes().Length); // apps was there already
        Boxes().Single(b => (string)b.Tag! == Path.Combine(apps, "old")).IsChecked = false;
        Part<TextBox>("ProjectNameBox").Text = ""; Dispatcher.UIThread.RunJobs();
        Press(Part<Button>("SaveProjectButton"));
        Assert.Equal("Enter a name", Part<TextBlock>("ProjectError").Text);
        Part<TextBox>("ProjectNameBox").Text = "Work_1";
        Dispatcher.UIThread.RunJobs();
        DialogShot("project-dialog");
        Press(Part<Button>("SaveProjectButton")); await Idle();
        Assert.Equal(["api", "deploy", "web"], Shown(_vm.Others));
        Assert.Equal(("Work_1", "2 folders", ""), (_vm.OpenName, _vm.OpenDetail, _vm.Folder));

        // New repositories appear by themselves.
        _s.Clone("fresh", sub: "apps");
        _vm.RefreshCommand.Execute(null); await Idle();
        Assert.Equal(["api", "deploy", "fresh", "web"], Shown(_vm.Others));

        // Just one repository, not saved; the project stays in the list and is a click away. Selection does not carry over.
        Row("web").IsSelected = true;
        _vm.PickFolders = (_, _) => Task.FromResult<IReadOnlyList<string>>([deploy]);
        await Choose("Open folder…"); await Idle();
        Assert.Equal(["deploy"], Shown(_vm.Others));
        Assert.Equal(("deploy", 1), (_vm.OpenName, _vm.Settings.Projects.Count));
        _w.Close(); await Open(); // reopened as it was
        Assert.Equal(["deploy"], Shown(_vm.Others));
        await Choose("Work_1", "project-menu"); await Idle();
        Assert.Equal(["api", "deploy", "fresh", "web"], Shown(_vm.Others));
        Assert.DoesNotContain(_vm.All, r => r.IsSelected);
        Shot("project-open");
        _w.Close(); await Open();
        Assert.Equal("Work_1", _vm.OpenName);

        // A second one needs another name.
        await Choose("New project…");
        Part<TextBox>("ProjectNameBox").Text = "work_1"; Dispatcher.UIThread.RunJobs();
        Press(Part<Button>("SaveProjectButton"));
        Assert.Equal("There is already a project named work_1", Part<TextBlock>("ProjectError").Text);
        Part<TextBox>("ProjectNameBox").Text = "B"; Dispatcher.UIThread.RunJobs();
        Press(Part<Button>("SaveProjectButton"));
        Assert.Equal("Add a folder", Part<TextBlock>("ProjectError").Text);
        _w.OwnedWindows.Single().Close(); await Idle();
        Assert.Equal("Work_1", _vm.OpenName);

        // Editing: what was left out is unticked, and a removed folder takes its repositories along.
        await Choose("Edit Work_1…");
        await Until(() => Boxes().Length == 4, "repositories again");
        Assert.Equal(["old"], Boxes().Where(b => b.IsChecked == false).Select(b => Path.GetFileName((string)b.Tag!)));
        Press(Part<StackPanel>("ProjectFolders").GetVisualDescendants().OfType<Button>().Single(b => b.Tag as string == apps));
        Press(Part<Button>("SaveProjectButton")); await Idle();
        Assert.Equal(["deploy"], Shown(_vm.Others));
        Assert.Empty(_vm.Project!.LeftOut);

        // Deleting asks, and touches nothing on disk. The unsaved folder is what is left.
        await Choose("Edit Work_1…");
        var dialog = _w.OwnedWindows.Single();
        Press(Part<Button>("DeleteProjectButton"));
        Press(dialog.OwnedWindows.Single().GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Delete"));
        await Until(() => _vm.Project == null, "deleted"); await Idle();
        Assert.Empty(new SettingsStore(_s.SettingsFile).Load().Projects);
        Assert.True(Directory.Exists(deploy) && Directory.Exists(apps));
        Assert.Equal("deploy", _vm.OpenName);
    });

    [Fact]
    public Task A_message_that_breaks_the_projects_rule_is_asked_about() => Ui(async () =>
    {
        var d = _s.Clone("app");
        foreach (var (k, v) in new[] { ("user.name", "t"), ("user.email", "t@example.invalid"), ("commit.gpgsign", "false") }) _s.Git(d, "config", k, v);
        _s.Git(d, "checkout", "-q", "-b", "feature/ABC-12");
        Sandbox.Write(d, "a.txt", "a"); _s.Git(d, "add", ".");
        await _vm.OpenFolderAsync(_s.Work); await Idle();
        var t = Row("app").Tree;
        Row("app").IsExpanded = true;
        await Until(() => t.Staged.Count == 1 && !t.IsWorking, "opened");
        t.Message = "x"; Assert.False(t.HasRuleHint); t.Message = ""; // a folder has no rule

        // The rule is set in the project, with an example.
        await Choose("Save as project…");
        TextBox RuleBox() => Part<TextBox>("CommitRuleBox");
        string? RuleNote() => Part<TextBlock>("CommitRuleNote").Text;
        Assert.StartsWith("A regular expression", RuleNote());
        RuleBox().Text = "({branch}"; Dispatcher.UIThread.RunJobs();
        Press(Part<Button>("SaveProjectButton"));
        Assert.StartsWith("This pattern does not work", Part<TextBlock>("ProjectError").Text);
        RuleBox().Text = "{branch}: .+"; Dispatcher.UIThread.RunJobs();
        Assert.Equal("On feature/ABC-12, messages start with: ABC-12: .+", RuleNote());
        DialogShot("rule-dialog");
        Press(Part<Button>("SaveProjectButton")); await Idle();
        Assert.Equal("{branch}: .+", new SettingsStore(_s.SettingsFile).Load().Projects.Single().CommitRule);

        // The hint, and the button that fills in the start.
        await Until(() => t.HasRuleHint && Find<Button>(b => b.Name == "FillRuleButton").Any(), "hint");
        Assert.Equal("Messages in this project start with: ABC-12: .+", t.RuleHint);
        t.Message = "Add a"; _w.UpdateLayout();
        Assert.Equal("This does not follow the project's rule: ABC-12: .+", Find<TextBlock>(x => x.Name == "RuleHint").Single().Text);
        Shot("rule-hint");

        // Committing asks, in a dialog. Cancel commits nothing and keeps the message.
        var before = _s.Git(d, "rev-parse", "HEAD");
        Click(Find<Button>(b => b.Name == "CommitButton").Single());
        await Until(() => _w.OwnedWindows.Count == 1, "asked");
        DialogShot("rule-ask");
        Button Answer(string text) => _w.OwnedWindows.Single().GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == text);
        Press(Answer("Cancel")); await Idle();
        Assert.Equal((before, "Add a"), (_s.Git(d, "rev-parse", "HEAD"), t.Message));
        await Task.Delay(700);
        Click(Find<Button>(b => b.Name == "CommitButton").Single());
        await Until(() => _w.OwnedWindows.Count == 1, "asked again");
        Press(Answer("Commit anyway"));
        await Until(() => t.Message == "", "committed"); await Idle();
        Assert.Equal("Add a", _s.Git(d, "log", "-1", "--format=%s"));

        // A message that follows it is not asked about.
        Sandbox.Write(d, "b.txt", "b"); _s.Git(d, "add", ".");
        _vm.RefreshCommand.Execute(null); await Idle();
        t.Message = "Add b"; _w.UpdateLayout();
        await Task.Delay(700);
        Click(Find<Button>(b => b.Name == "FillRuleButton").Single());
        Assert.Equal("ABC-12: Add b", t.Message);
        Assert.False(t.HasRuleHint);
        await Until(() => Find<TextBox>(b => b.Name == "CommitMessage").Single() is { IsFocused: true, CaretIndex: 13 }, "ready to type on");
        Click(Find<Button>(b => b.Name == "CommitButton").Single());
        await Until(() => t.Message == "", "committed without asking"); await Idle();
        Assert.Equal("ABC-12: Add b", _s.Git(d, "log", "-1", "--format=%s"));

        // The rule follows the branch, and leaves merges alone.
        _s.Git(d, "checkout", "-q", "master"); _s.Commit(d, "c.txt", "c");
        _s.Git(d, "merge", "-q", "--no-commit", "feature/ABC-12");
        _vm.RefreshCommand.Execute(null); await Idle();
        await Until(() => t.IsMerging, "merging");
        t.Message = "Bring it in"; Assert.False(t.HasRuleHint);
        _s.Git(d, "merge", "--abort");
        _vm.RefreshCommand.Execute(null); await Idle();
        await Until(() => t.HasRuleHint, "checked again");
        Assert.EndsWith("master: .+", t.RuleHint);
    });

    [Fact]
    public Task A_project_says_which_folder_is_missing_and_takes_in_clones() => Ui(async () =>
    {
        var one = _s.Clone("one", sub: "x");
        var (x, gone) = (Path.Combine(_s.Work, "x"), Path.Combine(_s.Work, "gone"));
        var p = new Project { Name = "P", Folders = [x, one, gone] };
        _vm.Settings.Projects.Add(p);
        await _vm.OpenProjectAsync(p); await Idle();
        Assert.Equal(["one"], Shown(_vm.Others));
        Assert.Equal($"1 repository. Folder not found: {gone}", _vm.StatusText);

        var server = Path.GetFullPath(Path.Combine(_s.Work, "..", "server-one"));
        IReadOnlyList<string> places = [];
        var asked = new List<string>();
        _vm.Confirm = (title, _, _) => { asked.Add(title); return Task.FromResult(true); };
        async Task Clone(string folder, string name)
        {
            _vm.AskClone = f => { places = f; return Task.FromResult<CloneRequest?>(new(server, folder, name)); };
            await _vm.CloneCommand.ExecuteAsync(null); await Idle();
        }
        await Clone(x, "two");
        Assert.Equal([x, gone], places); // beside the repository "one", not inside it
        Assert.Equal(["one", "two"], Shown(_vm.Others));
        Assert.Empty(asked);

        p.LeftOut.Add(Path.Combine(x, "three")); // left out earlier: cloning it again takes it back in
        await Clone(x, "three");
        Assert.Equal(["one", "three", "two"], Shown(_vm.Others));
        Assert.Empty(p.LeftOut);

        await Clone(Path.Combine(_s.Work, "elsewhere"), "four");
        Assert.Equal(["Add four to P?"], asked);
        Assert.Equal(["four", "one", "three", "two"], Shown(_vm.Others));
        Assert.Equal(Path.Combine(_s.Work, "elsewhere", "four"), new SettingsStore(_s.SettingsFile).Load().Projects.Single().Folders[^1]);

        await _vm.OpenFolderAsync(gone); await Idle();
        Assert.Equal($"Folder not found: {gone}", _vm.EmptyText);
    });

    [Fact]
    public Task Clone_asks_where_to_and_lists_the_repository() => Ui(async () =>
    {
        _s.Clone("one");
        _vm.RefreshCommand.Execute(null); await Idle();
        var server = Path.GetFullPath(Path.Combine(_s.Work, "..", "server-one"));
        var asked = new List<string>();
        _vm.Confirm = (title, _, _) => { asked.Add(title); return Task.FromResult(true); };

        void Ok() { Part<Button>("CloneOkButton").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)); Dispatcher.UIThread.RunJobs(); }
        async Task Start() { await Task.Delay(700); Click(_w.FindControl<Button>("CloneButton")!); }

        await Start();
        Assert.Equal(_s.Work, Part<TextBox>("CloneFolderBox").Text); // the open folder, until another is chosen
        Part<TextBox>("CloneUrlBox").Text = "https://github.com/o/one.git";
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("one", Part<TextBox>("CloneNameBox").Text);
        Ok();
        Assert.Contains("not empty", Part<TextBlock>("CloneError").Text); // stays open, showing why
        DialogShot("clone-error");
        Part<TextBox>("CloneNameBox").Text = "two";
        Dispatcher.UIThread.RunJobs();
        Part<TextBox>("CloneUrlBox").Text = server; // a typed name is kept
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("two", Part<TextBox>("CloneNameBox").Text);
        Assert.Equal("", Part<TextBlock>("CloneError").Text ?? "");
        DialogShot("clone");
        _vm.NameFilter = "nothing has this name"; // must not hide the new repository
        Ok(); await Idle();
        await Until(() => _vm.StatusText == "two: Cloned", "cloned: " + _vm.StatusText);
        Assert.Equal(["one", "two"], Shown(_vm.Others));
        Assert.Equal((RowState.Success, "Cloned"), (Row("two").State, Row("two").Message));
        Assert.Empty(asked);
        Shot("clone-done");

        // Somewhere the open folder does not list: offers to open that folder.
        var elsewhere = Path.GetFullPath(Path.Combine(_s.Work, "..", "elsewhere"));
        await Start();
        Part<TextBox>("CloneUrlBox").Text = server;
        Part<TextBox>("CloneFolderBox").Text = elsewhere;
        Dispatcher.UIThread.RunJobs();
        Ok();
        await Until(() => _vm.StatusText == "server-one: Cloned", "cloned elsewhere");
        Assert.Equal([$"Open {elsewhere}?"], asked);
        Assert.Equal(elsewhere, _vm.Folder);
        Assert.Equal(["server-one"], Shown(_vm.Others));

        // A failure is shown in full.
        var shown = new List<string>();
        _vm.ShowMessage = (title, text) => { shown.Add(title + "\n" + text); return Task.CompletedTask; };
        await Start();
        Part<TextBox>("CloneUrlBox").Text = server + "-missing";
        Dispatcher.UIThread.RunJobs();
        Ok();
        await Until(() => shown.Count == 1, "failure shown");
        Assert.StartsWith("server-one-missing was not cloned\nfatal:", shown[0]);
        Assert.StartsWith("Clone server-one-missing: fatal:", _vm.StatusText);
        Assert.True(_vm.CloneCommand.CanExecute(null));
    });

    [Fact]
    public Task Double_click_can_open_the_folder() => Ui(async () =>
    {
        _s.Clone("repo");
        _vm.RefreshCommand.Execute(null); await Idle();
        Assert.Equal(["Git Bash", "Other", "Folder"], _vm.OpenTargets);
        _vm.Console = "Folder";
        Click(Text("repo", Row("repo")), 2);
        Row("repo").OpenConsoleCommand.Execute(null); // context menu still offers a console
        Assert.Equal(["Folder", "Git Bash"], _launcher.Apps);
        Assert.Equal("Folder", new SettingsStore(_s.SettingsFile).Load().Console);
    });

    [Fact]
    public Task Expanding_shows_where_the_remote_lives() => Ui(async () =>
    {
        foreach (var (n, url) in new[] { ("gh", "https://github.com/o/gh.git"), ("az", "https://dev.azure.com/org/P/_git/az"),
                     ("gl", "https://gitlab.example.com/g/gl"), ("bb", "https://bitbucket.org/t/bb.git"), ("ot", "https://git.example.com/ot") })
            _s.Git(_s.Clone(n), "remote", "set-url", "origin", url);
        _s.Git(_s.Clone("local"), "remote", "remove", "origin");
        _vm.RefreshCommand.Execute(null); await Idle();
        foreach (var r in _vm.All) r.IsExpanded = true;
        await Task.Delay(600); _w.UpdateLayout();
        string Kind(string n) => Find<TextBlock>(t => t.Name == "RemoteKind" && t.DataContext == Row(n)).Single().Text!;
        Assert.Equal(["Azure DevOps", "Bitbucket", "GitHub", "GitLab", "Other (git.example.com)", "Local only"],
            new[] { "az", "bb", "gh", "gl", "ot", "local" }.Select(Kind));
        Assert.Equal((true, false), (Row("gl").IsGitLab, Row("gl").IsOtherRemote));
        Assert.True(Row("ot").IsOtherRemote);
        Assert.Equal("org / P / az", Row("az").Remote.Detail);
        Assert.Equal("Account: git decides", Row("az").AccountText);
        Assert.Equal("", Row("local").AccountText);
        Shot("remotes-light"); _vm.Theme = "Dark"; Dispatcher.UIThread.RunJobs(); Shot("remotes-dark");
    });

    [Fact]
    public Task Account_per_connection_is_saved_and_used() => Ui(async () =>
    {
        _s.Git(_s.Clone("gh"), "remote", "set-url", "origin", "https://github.com/o/gh.git");
        _s.Git(_s.Clone("az"), "remote", "set-url", "origin", "https://dev.azure.com/org/P/_git/az");
        _s.Git(_s.Clone("az2"), "remote", "set-url", "origin", "https://org@dev.azure.com/org/Q/_git/az2");
        _vm.RefreshCommand.Execute(null); await Idle();
        Assert.Equal(["Azure DevOps · org", "GitHub"], _vm.Connections.Select(c => c.Title));

        var azure = _vm.Connections[0];
        Assert.Equal([ConnectionViewModel.GitDecides, "alice@example.com", "bob@example.com", ConnectionViewModel.OtherAccount], azure.Choices);
        Assert.Equal(ConnectionViewModel.GitDecides, azure.Selected);
        azure.User = "has space";
        Assert.Equal("No spaces or control characters", azure.Error);
        Assert.Empty(new SettingsStore(_s.SettingsFile).Load().Accounts);

        var calls = _prs.Calls;
        azure.User = " me@work.example ";
        Assert.Equal("", azure.Error);
        Assert.Equal("me@work.example", new SettingsStore(_s.SettingsFile).Load().Accounts["azure:org"]);
        Assert.Equal(("Signs in as me@work.example", "Signs in as me@work.example", "Account: git decides"),
            (Row("az").AccountText, Row("az2").AccountText, Row("gh").AccountText));
        await Task.Delay(300);
        Assert.True(_prs.Calls > calls); // pull requests are checked again with the new account

        // git really gets it: the setting is visible to commands run in the repository
        var seen = await new GitRunner { ConfigOverrides = _vm.Git.ConfigOverrides }.RunAsync(Row("az").Path, ["config", "credential.azrepos:org/org.username"]);
        Assert.Equal("me@work.example", seen.StdOut.Trim());

        // kept after a restart, and still listed when no repository uses it any more
        _w.Close();
        foreach (var n in new[] { "az", "az2" }) Directory.Move(Row(n).Path, Path.Combine(Path.GetDirectoryName(_s.Work)!, "moved-" + n));
        await Open(); await Idle();
        Assert.Equal(["Azure DevOps · org", "GitHub"], _vm.Connections.Select(c => c.Title));
        Assert.Equal("me@work.example", _vm.Connections[0].User);
        Assert.Equal(["gh"], _vm.All.Select(r => r.Name));
        _vm.Connections[0].User = "";
        Assert.Empty(new SettingsStore(_s.SettingsFile).Load().Accounts);
    });

    [Fact]
    public Task Accounts_are_picked_from_a_list() => Ui(async () =>
    {
        _s.Git(_s.Clone("az"), "remote", "set-url", "origin", "https://dev.azure.com/org/P/_git/az");
        _s.Git(_s.Clone("bb"), "remote", "set-url", "origin", "https://bitbucket.org/t/bb.git");
        _vm.RefreshCommand.Execute(null); await Idle(); await Task.Delay(200);
        Assert.Equal(["Azure DevOps · org", "Bitbucket"], _vm.Connections.Select(c => c.Title));

        var content = await Preferences("Accounts");
        var lists = content.GetVisualDescendants().OfType<ComboBox>().Where(c => c.Name == "AccountChoice").ToList();
        Assert.Equal(2, lists.Count);
        Assert.Equal(ConnectionViewModel.GitDecides, lists[0].SelectedItem);

        // a listed account
        lists[0].SelectedItem = "alice@example.com"; Dispatcher.UIThread.RunJobs();
        Assert.Equal("alice@example.com", new SettingsStore(_s.SettingsFile).Load().Accounts["azure:org"]);
        Assert.Equal("Signs in as alice@example.com", Row("az").AccountText);

        // another one, typed
        var bitbucket = _vm.Connections[1];
        lists[1].SelectedItem = ConnectionViewModel.OtherAccount; Dispatcher.UIThread.RunJobs(); content.UpdateLayout();
        var box = content.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "AccountBox" && t.DataContext == bitbucket);
        Assert.True(box.IsEffectivelyVisible);
        Assert.False(new SettingsStore(_s.SettingsFile).Load().Accounts.ContainsKey("https://bitbucket.org")); // nothing yet
        box.Text = "has space"; box.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        Assert.Equal("No spaces or control characters", bitbucket.Error);
        Assert.True(bitbucket.IsTyping);
        box.Text = "team-bot"; box.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        Dispatcher.UIThread.RunJobs(); _w.UpdateLayout();
        Assert.Equal(("", false, "team-bot"), (bitbucket.Error, bitbucket.IsTyping, lists[1].SelectedItem));
        Assert.Contains("team-bot", bitbucket.Choices);
        Assert.Equal("team-bot", new SettingsStore(_s.SettingsFile).Load().Accounts["https://bitbucket.org"]);
        DialogShot("prefs-accounts");

        // Escape leaves the choice as it was
        lists[1].SelectedItem = ConnectionViewModel.OtherAccount; Dispatcher.UIThread.RunJobs();
        box.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("team-bot", lists[1].SelectedItem);

        // back to git decides
        lists[0].SelectedItem = ConnectionViewModel.GitDecides; Dispatcher.UIThread.RunJobs();
        Assert.False(new SettingsStore(_s.SettingsFile).Load().Accounts.ContainsKey("azure:org"));
        Assert.Equal("Account: git decides", Row("az").AccountText);
    });

    [Fact]
    public Task Git_location_can_be_changed_and_detected_again() => Ui(async () =>
    {
        _s.Clone("repo");
        _vm.RefreshCommand.Execute(null); await Idle();
        Assert.StartsWith("Detected: ", _vm.GitInfo);
        _vm.GitPath = _s.Work; await Idle();
        Assert.True(_vm.IsGitMissing);
        Assert.Equal("There is no git in this location.", _vm.StatusText);
        Assert.Equal(RowState.Failed, Row("repo").State);
        _vm.GitPath = Path.GetDirectoryName(GitLocator.Detect())!; await Idle();
        Assert.StartsWith("Using: ", _vm.GitInfo);
        Assert.Equal("master", Row("repo").BranchName);
        _vm.GitPath = ""; await Idle();
        Assert.StartsWith("Detected: ", _vm.GitInfo);
    });

    [Fact]
    public Task Preferences_show_the_new_options() => Ui(async () =>
    {
        await Preferences("Git");
        var box = Part<TextBox>("PrTargetsBox");
        box.Text = "release";
        Assert.Equal("develop", _vm.PullRequestTargets); // not while typing
        box.Focus();
        box.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        Assert.Equal("release", _vm.PullRequestTargets);

        // Emptying a box with its ✕ applies at once.
        _vm.GitPath = _s.Work; await Idle(); Dispatcher.UIThread.RunJobs();
        Assert.Equal(_s.Work, Part<TextBox>("GitPathBox").Text);
        Press(Part<TextBox>("GitPathBox").GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("clearText")));
        Assert.Equal("", _vm.GitPath);
        await Idle();
        DialogShot("prefs-git");

        // Closing keeps what was typed last, and the window opens again where it was.
        box.Text = "main"; box.Focus(); Dispatcher.UIThread.RunJobs();
        _w.OwnedWindows.Single().Close(); Dispatcher.UIThread.RunJobs();
        Assert.Equal("main", new SettingsStore(_s.SettingsFile).Load().PullRequestTargets);
        await Preferences();
        Assert.Equal("Git", (Part<TabControl>("Sections").SelectedItem as TabItem)?.Header);

        // Asking for it again does not open a second one, and the theme follows.
        await Preferences();
        Assert.Single(_w.OwnedWindows);
        _vm.Theme = "Dark"; Dispatcher.UIThread.RunJobs();
        Assert.Equal(Avalonia.Styling.ThemeVariant.Dark, _w.OwnedWindows.Single().ActualThemeVariant);

        foreach (var section in new[] { "General", "Editor and tools", "Updates" }) { await Preferences(section); DialogShot("prefs-" + section.Split(' ')[0]); }

        // About: the version, and the page on GitHub.
        Uri? opened = null;
        _vm.OpenUri = u => { opened = u; return Task.CompletedTask; };
        await Preferences("About");
        Assert.StartsWith("Version ", Part<TextBlock>("VersionText").Text);
        Press(Part<HyperlinkButton>("GitHubLink"));
        Assert.Equal("https://github.com/" + Updater.Repository, opened?.AbsoluteUri);
        DialogShot("prefs-about");
    });

    [Fact]
    public Task Changing_the_folder_levels_refreshes_the_list() => Ui(async () =>
    {
        _s.Clone("deep", sub: Path.Combine("a", "b"));
        _vm.RefreshCommand.Execute(null); await Idle();
        Assert.Empty(_vm.All);
        await Preferences("General");
        Part<NumericUpDown>("ScanDepthBox").Value = 3;
        await Until(() => _vm.All.Any(r => r.Name == "deep"), "found one level deeper"); await Idle();
        Assert.Equal(3, new SettingsStore(_s.SettingsFile).Load().ScanDepth);
    });

    [Fact]
    public Task Projects_are_edited_in_the_preferences_without_opening_them() => Ui(async () =>
    {
        var (a, b) = (_s.Clone("a", sub: "one"), _s.Clone("b", sub: "two"));
        _w.Close();
        new SettingsStore(_s.SettingsFile).Save(new Settings
        {
            Theme = "Light", Project = "One",
            Projects = [new() { Name = "One", Folders = [a] }, new() { Name = "Two", Folders = [b], CommitRule = "{branch}: .+" }],
        });
        await Open();
        var prefs = await Preferences("Projects");
        string[] Listed() => [.. _vm.ProjectItems.Select(p => $"{p.Name}|{p.Detail}|{p.IsOpen}")];
        Assert.Equal(["One|1 folder|True", "Two|1 folder · messages start with {branch}: .+|False"], Listed());
        DialogShot("prefs-projects");
        Button Edit(int i) => Part<ItemsControl>("ProjectList").GetVisualDescendants().OfType<Button>().ElementAt(i);
        void ClickEdit(int i)
        {
            prefs.UpdateLayout();
            var at = Edit(i).TranslatePoint(new Point(10, 10), prefs)!.Value;
            prefs.MouseMove(at); prefs.MouseDown(at, MouseButton.Left); prefs.MouseUp(at, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }
        T InDialog<T>(string name) where T : Control => prefs.OwnedWindows.Single().GetVisualDescendants().OfType<T>().Single(c => c.Name == name);

        // The dialog belongs to the preferences, and the main window waits as well.
        await Until(() => prefs.IsActive, "preferences in front");
        ClickEdit(1);
        await Until(() => prefs.OwnedWindows.Count == 1, "dialog");
        Assert.False(_w.IsEnabled);
        InDialog<TextBox>("ProjectNameBox").Text = "Second"; Dispatcher.UIThread.RunJobs();
        Press(InDialog<Button>("SaveProjectButton")); await Idle();
        Assert.True(_w.IsEnabled);
        Assert.Equal("One", _vm.OpenName); // still open
        Assert.Equal(["One|1 folder|True", "Second|1 folder · messages start with {branch}: .+|False"], Listed());
        Assert.Equal(["One", "Second"], new SettingsStore(_s.SettingsFile).Load().Projects.Select(p => p.Name).Order());

        // The open one shows its changes at once.
        prefs.UpdateLayout(); prefs.Activate(); await Until(() => prefs.IsActive, "in front again");
        ClickEdit(0);
        await Until(() => prefs.OwnedWindows.Count == 1, "dialog");
        InDialog<TextBox>("ProjectNameBox").Text = "First"; Dispatcher.UIThread.RunJobs();
        Press(InDialog<Button>("SaveProjectButton")); await Idle();
        Assert.Equal(("First", "First"), (_vm.OpenName, new SettingsStore(_s.SettingsFile).Load().Project));
        Assert.Equal(["a"], _vm.All.Select(r => r.Name));
    });

    /// <summary>Optional read-only look at a real folder: GITDRASIL_LOOK=path. Only lists statuses and branches.</summary>
    [Fact]
    public Task Look_at_real_folder() => Ui(async () =>
    {
        if (Environment.GetEnvironmentVariable("GITDRASIL_LOOK") is not { Length: > 0 } folder) return;
        if (Environment.GetEnvironmentVariable("GITDRASIL_LOOK_PRS") == "1") { UseRealPrs = true; new SettingsStore(_s.SettingsFile).Save(new Settings { Folder = folder, Theme = "Light", PullRequestTargets = Environment.GetEnvironmentVariable("GITDRASIL_LOOK_TARGETS") ?? "develop" }); _w.Close(); await Open(); }
        await _vm.OpenFolderAsync(folder); await Idle();
        for (var i = 0; i < 600 && _vm.PrText.StartsWith("Checking"); i++) await Task.Delay(100);
        if (UseRealPrs) File.WriteAllLines(Path.Combine(Environment.GetEnvironmentVariable("GITDRASIL_SHOTS")!, "prs.txt"),
            _vm.All.Select(r => $"{r.Name} | {r.BranchName} | {r.PrLabel} | {(r.IsPrUnknown ? r.PrTip : "")}").Append(_vm.PrText));
        Shot("real-light");
        _vm.All[1].IsExpanded = true; _vm.All[2].IsSelected = true;
        await Task.Delay(1000); _vm.Theme = "Dark"; Dispatcher.UIThread.RunJobs(); Shot("real-dark");
        Assert.NotEmpty(_vm.All);
    });

    [Fact]
    public Task Changes_are_staged_diffed_committed_and_pushed() => Ui(async () =>
    {
        var d = _s.Clone("app");
        foreach (var (k, v) in new[] { ("user.name", "t"), ("user.email", "t@example.invalid"), ("commit.gpgsign", "false") }) _s.Git(d, "config", k, v);
        Sandbox.Write(d, "file.txt", "1\nchanged\n");
        Directory.CreateDirectory(Path.Combine(d, "docs"));
        Sandbox.Write(Path.Combine(d, "docs"), "notes.md", "hello\n");
        _vm.RefreshCommand.Execute(null); await Idle();
        var r = Row("app");
        Click(Text("▶", r));
        await Until(() => r.Tree.Unstaged.Count == 2 && r.LocalBranches.Count > 0, "changes listed");
        Assert.Equal(("Staged (0)", "Changes (2)"), (r.Tree.StagedTitle, r.Tree.UnstagedTitle));
        Assert.NotEmpty(Find<TextBlock>(t => t.Text == "feature/a")); // local branches start open
        Assert.Empty(Find<TextBlock>(t => t.Text == "origin/feature/remote-only"));
        Assert.Equal("", r.Tree.DiffTitle); // nothing chosen, nothing shown

        Click(Text("notes.md"));
        await Until(() => r.Tree.Diff.Any(l => l.IsAdded && l.Text == "hello"), "diff of the new file");
        Assert.Equal("Not staged · docs/notes.md", r.Tree.DiffTitle);
        Click(Text("file.txt"));
        await Until(() => r.Tree.Diff.Any(l => l.IsAdded && l.Text == "changed"), "diff of the changed file");
        Shot("changes-light");

        await Task.Delay(700); // otherwise the click above and this double-click count as one double-click
        Click(Text("file.txt"), 2); await Idle();
        await Until(() => r.Tree.Staged.Count == 1, "file staged");
        Assert.Equal("file.txt", r.Tree.Staged[0].Name);
        await Until(() => r.Tree.DiffTitle == "Staged · file.txt", "diff follows the file");
        Assert.True(r.Tree.Staged.Single().IsSelected);
        Assert.False(r.Tree.Unstaged.Single().IsSelected); // the selection did not pass to another file
        Click(Text("notes.md"));
        await Until(() => r.Tree.DiffTitle == "Not staged · docs/notes.md", "back to the new file");
        Assert.False(r.Tree.Staged.Single().IsSelected); // one list at a time
        Click(Text("file.txt"));
        await Until(() => r.Tree.DiffTitle == "Staged · file.txt", "staged file again");
        Assert.False(Find<Button>(b => b.Name == "CommitButton").Single().IsEffectivelyEnabled); // no message yet

        r.Tree.Message = "Change the file";
        Shot("commit-light");
        _vm.Theme = "Dark"; Dispatcher.UIThread.RunJobs(); Shot("commit-dark"); _vm.Theme = "Light";
        Click(Find<Button>(b => b.Name == "CommitPushButton").Single());
        await Idle();
        Assert.Equal(RowState.Success, r.State);
        Assert.Equal("Change the file", _s.Git(d, "log", "-1", "--format=%s", "origin/master"));
        Assert.Equal("", r.Tree.Message);
        await Until(() => r.Tree.Staged.Count == 0 && r.Tree.Unstaged.Count == 1, "lists after the commit");

        var notes = r.Tree.Unstaged.Single();
        r.Tree.OpenInEditorCommand.Execute(notes);
        r.Tree.RevealCommand.Execute(notes);
        Assert.Equal(Path.Combine(d, "docs", "notes.md"), _launcher.Edited.Single().File);
        Assert.Equal(Path.Combine(d, "docs", "notes.md"), _launcher.Revealed.Single());

        r.Tree.DiscardCommand.Execute(notes);
        await Until(() => _w.OwnedWindows.Count == 1, "confirmation");
        var dialog = _w.OwnedWindows.Single();
        Assert.Contains(dialog.GetVisualDescendants().OfType<Button>(), b => (string?)b.Content == "Discard");
        dialog.Close(true);
        await Until(() => r.Tree.Unstaged.Count == 0, "discarded");
        Assert.False(File.Exists(Path.Combine(d, "docs", "notes.md")));
    });

    [Fact]
    public Task Chunks_are_staged_unstaged_and_reverted_from_the_diff() => Ui(async () =>
    {
        var d = _s.Clone("app");
        string Text(string five, string thirty) => string.Concat(Enumerable.Range(1, 40).Select(i => (i == 5 ? five : i == 30 ? thirty : $"line {i}") + "\n"));
        _s.Git(d, "config", "core.autocrlf", "false");
        _s.Commit(d, "n.txt", Text("5", "30"));
        Sandbox.Write(d, "n.txt", Text("five", "thirty"));
        _vm.RefreshCommand.Execute(null); await Idle();
        var r = Row("app");
        r.IsExpanded = true;
        await Until(() => r.Tree.Unstaged.Count == 1, "changes listed");
        List<Button> Buttons(string text) => Find<Button>(b => b.Classes.Contains("chunk") && (string?)b.Content == text).ToList();

        r.Tree.Select(r.Tree.Unstaged[0]);
        await Until(() => Buttons("Stage chunk").Count == 2, "both chunks shown");
        Assert.Equal(2, Buttons("Revert chunk…").Count);
        Assert.Empty(Buttons("Unstage chunk"));
        Shot("chunks-light");
        _vm.Theme = "Dark"; Dispatcher.UIThread.RunJobs(); Shot("chunks-dark"); _vm.Theme = "Light"; Dispatcher.UIThread.RunJobs();

        await Task.Delay(700); // or the click joins the previous test's last one as a double-click
        Click(Buttons("Stage chunk")[0]);
        await Until(() => r.Tree.Staged.Count == 1 && Buttons("Stage chunk").Count == 1, "one chunk staged");
        Assert.Contains("+five", _s.Git(d, "diff", "--cached"));
        Assert.DoesNotContain("+thirty", _s.Git(d, "diff", "--cached"));

        // Reverting asks first.
        Buttons("Revert chunk…").Single().Command!.Execute(Buttons("Revert chunk…").Single().CommandParameter);
        await Until(() => _w.OwnedWindows.Count == 1, "asks before reverting");
        _w.OwnedWindows.Single().Close(false);
        await Until(() => _w.OwnedWindows.Count == 0, "closed");
        Assert.Equal(Text("five", "thirty"), File.ReadAllText(Path.Combine(d, "n.txt")));
        Buttons("Revert chunk…").Single().Command!.Execute(Buttons("Revert chunk…").Single().CommandParameter);
        await Until(() => _w.OwnedWindows.Count == 1, "asks again");
        _w.OwnedWindows.Single().Close(true);
        await Until(() => r.Tree.Unstaged.Count == 0, "reverted");
        Assert.Equal(Text("five", "30"), File.ReadAllText(Path.Combine(d, "n.txt")));

        r.Tree.Select(r.Tree.Staged[0]);
        await Until(() => Buttons("Unstage chunk").Count == 1, "staged chunk shown");
        Assert.Empty(Buttons("Stage chunk"));
        var unstage = Buttons("Unstage chunk").Single();
        unstage.Command!.Execute(unstage.CommandParameter);
        await Until(() => r.Tree.Staged.Count == 0 && r.Tree.Unstaged.Count == 1, "unstaged");
        Assert.Equal("", r.Tree.Error);
    });

    [Fact]
    public Task Lines_of_the_diff_are_selected_and_copied_without_markers() => Ui(async () =>
    {
        var d = _s.Clone("app");
        _s.Git(d, "config", "core.autocrlf", "false");
        string Text(string five) => string.Concat(Enumerable.Range(1, 400).Select(i => (i == 5 ? five : i > 200 && five != "\told" ? $"changed {i}" : $"line {i}") + "\n"));
        _s.Commit(d, "n.txt", Text("\told"));
        Sandbox.Write(d, "n.txt", Text("\tnew"));
        _vm.RefreshCommand.Execute(null); await Idle();
        var r = Row("app");
        r.IsExpanded = true;
        await Until(() => r.Tree.Unstaged.Count == 1, "changes listed");
        r.Tree.Select(r.Tree.Unstaged[0]);
        await Until(() => r.Tree.Diff.Count > 400, "diff shown");
        var list = Find<ListBox>(l => l.Name == "DiffList").Single();
        await Until(() => list.ContainerFromIndex(8) != null, "lines drawn");
        string? copied = null;
        _vm.CopyText = t => { copied = t; return Task.CompletedTask; };
        string Joined(params string[] lines) => string.Join(Environment.NewLine, lines);
        Point At(int row) { var c = list.ContainerFromIndex(row)!; return c.TranslatePoint(new Point(120, c.Bounds.Height / 2), _w)!.Value; }
        void Drag(Point from, Point to)
        {
            _w.MouseDown(from, MouseButton.Left);
            _w.MouseMove(new Point(from.X, (from.Y + to.Y) / 2), RawInputModifiers.LeftMouseButton);
            _w.MouseMove(to, RawInputModifiers.LeftMouseButton);
            _w.MouseUp(to, MouseButton.Left);
            Dispatcher.UIThread.RunJobs(); _w.UpdateLayout();
        }
        async Task<string?> Copy() { copied = null; _w.KeyPressQwerty(PhysicalKey.C, RawInputModifiers.Control); await Idle(); return copied; }

        // Rows: 0 the chunk header, 1-3 lines 2 to 4, 4 the old line 5, 5 the new one, 6 line 6.
        await Task.Delay(700); // or the press joins the previous test's last click as a double-click
        Drag(At(3), At(6));
        Assert.Equal([3, 4, 5, 6], list.Selection.SelectedIndexes);
        Assert.Equal(Joined("line 4", "\told", "\tnew", "line 6"), await Copy()); // tabs kept, no markers or numbers
        Assert.Equal("Copied 4 lines", _vm.StatusText);
        Shot("copy-light");
        _vm.Theme = "Dark"; Dispatcher.UIThread.RunJobs(); Shot("copy-dark"); _vm.Theme = "Light"; Dispatcher.UIThread.RunJobs();

        // A refresh that finds nothing new keeps the selection.
        await _vm.RefreshStatusesAsync(); await Idle();
        Assert.Equal([3, 4, 5, 6], list.Selection.SelectedIndexes);

        // Upwards, over the header, which is not code.
        await Task.Delay(700);
        Drag(At(2), At(0));
        Assert.Equal(Joined("line 2", "line 3"), await Copy());

        // Shift adds up to a line, Ctrl adds or removes one.
        await Task.Delay(700);
        void Press(int row, RawInputModifiers mods) { _w.MouseDown(At(row), MouseButton.Left, mods); _w.MouseUp(At(row), MouseButton.Left, mods); Dispatcher.UIThread.RunJobs(); }
        Press(3, RawInputModifiers.None);
        Press(6, RawInputModifiers.Shift);
        Press(4, RawInputModifiers.Control);
        Assert.Equal(Joined("line 4", "\tnew", "line 6"), await Copy());

        // The right button keeps the selection and offers Copy.
        _w.MouseDown(At(5), MouseButton.Right); _w.MouseUp(At(5), MouseButton.Right); Dispatcher.UIThread.RunJobs();
        Assert.True(list.ContextMenu!.IsOpen);
        copied = null;
        list.ContextMenu.Items.OfType<MenuItem>().Single().RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        Assert.Equal(Joined("line 4", "\tnew", "line 6"), copied);
        list.ContextMenu.Close();

        // Dragging past the bottom scrolls on.
        await Task.Delay(700);
        var from = At(6);
        var below = list.TranslatePoint(new Point(120, list.Bounds.Height + 20), _w)!.Value;
        _w.MouseDown(from, MouseButton.Left);
        for (var i = 0; i < 40; i++) { _w.MouseMove(new Point(below.X + i % 2, below.Y), RawInputModifiers.LeftMouseButton); Dispatcher.UIThread.RunJobs(); _w.UpdateLayout(); }
        _w.MouseUp(below, MouseButton.Left);
        Assert.True(list.Selection.SelectedIndexes.Count > 40, $"{list.Selection.SelectedIndexes.Count} selected");
        Assert.Equal(6, list.Selection.SelectedIndexes[0]);

        list.Focus();
        _w.KeyPressQwerty(PhysicalKey.A, RawInputModifiers.Control); Dispatcher.UIThread.RunJobs();
        Assert.Equal(r.Tree.Diff.Count(l => l.IsCode), (await Copy())!.Split(Environment.NewLine).Length);
    });

    [Fact]
    public Task Amend_changes_the_last_commit_and_warns_when_it_is_pushed() => Ui(async () =>
    {
        var d = _s.Clone("app");
        foreach (var (k, v) in new[] { ("user.name", "t"), ("user.email", "t@example.invalid"), ("commit.gpgsign", "false") }) _s.Git(d, "config", k, v);
        _s.Commit(d, "a.txt", "a"); // not pushed yet
        _vm.RefreshCommand.Execute(null); await Idle();
        var r = Row("app");
        r.IsExpanded = true;
        await Until(() => r.LocalBranches.Count > 0, "row open");
        var box = Find<CheckBox>(c => c.Name == "AmendBox").Single();
        var commit = Find<Button>(b => b.Name == "CommitButton").Single();
        var commitPush = Find<Button>(b => b.Name == "CommitPushButton").Single();

        // Switching it on and off again leaves an empty box as it was.
        box.IsChecked = true;
        await Until(() => r.Tree.Message == "local", "last message filled in");
        box.IsChecked = false;
        await Until(() => r.Tree.Message == "", "message cleared");

        box.IsChecked = true;
        await Until(() => r.Tree.Message == "local", "last message filled in");
        Assert.Equal("Amend", commit.Content);
        Assert.True(commit.IsEffectivelyEnabled); // nothing staged: only the message changes
        Assert.Equal("", r.Tree.AmendWarning);
        r.Tree.Message = "Add a";
        Click(commit);
        await Until(() => _s.Git(d, "log", "-1", "--format=%s") == "Add a", "amended");
        Assert.Equal("1", _s.Git(d, "log", "-1", "--format=%s", "HEAD~1")); // replaced, not added
        await Until(() => box.IsChecked == false && r.Tree.Message == "" && (string?)commit.Content == "Commit", "box reset");

        // A pushed commit: a warning, no "Commit & push", and a question first.
        _s.Git(d, "push", "-q");
        box.IsChecked = true;
        await Until(() => r.Tree.AmendWarning.StartsWith("Already pushed to origin/master"), "warning");
        Assert.True(Find<TextBlock>(t => t.Name == "AmendWarning").Single().IsEffectivelyVisible);
        Assert.False(commitPush.IsEffectivelyEnabled);
        Shot("amend-pushed");
        r.Tree.Message = "Add a, better";
        Click(commit);
        await Until(() => _w.OwnedWindows.Count == 1, "asks first");
        _w.OwnedWindows.Single().Close(false);
        await Until(() => _w.OwnedWindows.Count == 0, "closed");
        Assert.Equal("Add a", _s.Git(d, "log", "-1", "--format=%s"));
        r.Tree.CommitCommand.Execute(null); // a second click this soon would count as a double-click
        await Until(() => _w.OwnedWindows.Count == 1, "asks again");
        _w.OwnedWindows.Single().Close(true);
        await Until(() => _s.Git(d, "log", "-1", "--format=%s") == "Add a, better", "amended after asking");
        Assert.Equal("Add a", _s.Git(d, "log", "-1", "--format=%s", "origin/master")); // the remote keeps the old one
    });

    [Fact]
    public Task Moving_a_file_keeps_its_diff_while_a_refresh_runs() => Ui(async () =>
    {
        var d = _s.Clone("app");
        Sandbox.Write(d, "file.txt", "changed\n");
        Sandbox.Write(d, "new.txt", "new\n");
        _vm.RefreshCommand.Execute(null); await Idle();
        var r = Row("app");
        r.IsExpanded = true;
        await Until(() => r.Tree.Unstaged.Count == 2, "changes listed");
        for (var i = 0; i < 8; i++)
        {
            var from = i % 2 == 0 ? r.Tree.Unstaged : r.Tree.Staged;
            var file = from.Single(f => f.Name == "file.txt");
            r.Tree.Select(file);
            // The window refreshes everything when it is activated, which can overlap a move at any point.
            var delay = i * 20;
            await Task.WhenAll(r.Tree.ToggleAsync(file), Refresh());
            async Task Refresh() { await Task.Delay(delay); await _vm.RefreshStatusesAsync(); }
            var expected = (i % 2 == 0 ? "Staged · " : "Not staged · ") + "file.txt";
            await Until(() => r.Tree.DiffTitle == expected, $"diff follows the file, move {i + 1}: '{r.Tree.DiffTitle}'");
        }
    });

    /// <summary>Fills in the open question dialog and presses its button.</summary>
    private async Task Answer(string text, string? second = null)
    {
        await Until(() => _w.OwnedWindows.Count == 1, "question dialog");
        var dialog = _w.OwnedWindows.Single();
        var boxes = dialog.GetVisualDescendants().OfType<TextBox>().ToList();
        boxes.Single(b => b.Name == "AskBox").Text = text;
        if (second != null) boxes.Single(b => b.Name == "AskSecondBox").Text = second;
        dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "AskButton")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
    }

    [Fact]
    public Task Stashes_and_tags_sit_under_the_branches() => Ui(async () =>
    {
        var d = _s.Clone("app");
        _s.Git(d, "config", "user.name", "t"); _s.Git(d, "config", "user.email", "t@example.invalid");
        _s.Git(d, "config", "tag.gpgsign", "false");
        Sandbox.Write(d, "file.txt", "changed\n");
        _vm.RefreshCommand.Execute(null); await Idle();
        var r = Row("app");
        r.IsExpanded = true;
        await Until(() => r.Tree.Unstaged.Count == 1, "changes listed");
        await Task.Delay(700); // or the click joins the previous test's last one as a double-click

        Click(Find<Button>(b => b.Name == "StashButton" && b.DataContext == r.Tree).Single());
        await Answer("half done");
        await Until(() => r.Tree.Stashes.Count == 1 && r.Tree.Unstaged.Count == 0, "stashed");
        Click(Text("half done"));
        await Until(() => r.Tree.DiffTitle == "Stash · half done", "stash diff");
        Assert.Contains(r.Tree.Diff, l => l.IsHunk && l.Text == "file.txt");
        Assert.Contains(r.Tree.Diff, l => l.IsAdded && l.Text == "changed");
        Shot("stash");

        r.Tree.PopStashCommand.Execute(r.Tree.Stashes[0]);
        await Until(() => r.Tree.Stashes.Count == 0 && r.Tree.Unstaged.Count == 1, "popped");
        Assert.Equal("", r.Tree.DiffTitle); // the stash is gone, and its diff with it
        Assert.Equal("changed\n", File.ReadAllText(Path.Combine(d, "file.txt")).ReplaceLineEndings("\n"));

        Click(Find<Button>(b => b.Name == "TagButton" && b.DataContext == r.Tree).Single());
        await Answer("bad name");
        await Until(() => _w.OwnedWindows.Single().GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.StartsWith("Tag names cannot") == true),
            "name refused, dialog still open");
        await Answer("v1.0", "First release");
        await Until(() => r.Tree.Tags.Count == 1 && _w.OwnedWindows.Count == 0, "tagged");
        Click(Find<Button>(b => b.Name == "TagsToggle" && b.DataContext == r.Tree).Single()); // tags start closed
        Click(Text("v1.0"));
        await Until(() => r.Tree.DiffTitle == "Tag · v1.0", "tag diff");
        Assert.Equal("Tag: First release", r.Tree.Diff[0].Text);
        Shot("tag");

        // A file takes the diff pane back.
        Click(Text("file.txt"));
        await Until(() => r.Tree.DiffTitle == "Not staged · file.txt", "file diff");
        Assert.False(r.Tree.Tags[0].IsSelected);

        r.Tree.DeleteTagCommand.Execute(r.Tree.Tags[0]);
        await Until(() => _w.OwnedWindows.Count == 1, "confirmation");
        _w.OwnedWindows.Single().Close(true);
        await Until(() => r.Tree.Tags.Count == 0, "tag deleted");
    });

    [Fact]
    public Task Branch_menu_checks_out_and_merges() => Ui(async () =>
    {
        var d = _s.Clone("app");
        _s.Git(d, "config", "user.name", "t"); _s.Git(d, "config", "user.email", "t@example.invalid");
        _s.Git(d, "checkout", "-q", "feature/a"); _s.Commit(d, "a.txt", "a"); _s.Git(d, "checkout", "-q", "master");
        _vm.RefreshCommand.Execute(null); await Idle();
        var r = Row("app");
        r.IsExpanded = true;
        await Until(() => r.LocalBranches.Count == 2, "branches listed");

        Border Branch(string name) => Find<Border>(b => b.DataContext is BranchViewModel v && v.Name == name).First();
        List<MenuItem> OpenMenu(string name)
        {
            var b = Branch(name);
            var p = b.TranslatePoint(new Point(8, b.Bounds.Height / 2), _w)!.Value;
            _w.MouseDown(p, MouseButton.Right); _w.MouseUp(p, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();
            Assert.True(b.ContextMenu!.IsOpen);
            return b.ContextMenu.Items.OfType<MenuItem>().Where(m => m.IsVisible).ToList();
        }

        var menu = OpenMenu("master"); // the current branch: nothing to do (and a folder remote has no web page)
        Assert.Equal(["Check out", "Merge into master…"], menu.Select(m => m.Header));
        Assert.All(menu, m => Assert.False(m.IsEffectivelyEnabled));
        Branch("master").ContextMenu!.Close();

        menu = OpenMenu("feature/a");
        Shot("branch-menu");
        Assert.All(menu, m => Assert.True(m.IsEffectivelyEnabled));
        menu[1].Command!.Execute(menu[1].CommandParameter);
        Branch("feature/a").ContextMenu!.Close(); // as clicking the item does; an open menu swallows the next click
        await Until(() => _w.OwnedWindows.Count == 1, "asks before merging");
        _w.OwnedWindows.Single().Close(true);
        await Until(() => r.Message == "Merged feature/a into master", "merged");
        Assert.True(File.Exists(Path.Combine(d, "a.txt")));

        Click(Find<Button>(b => b.Name == "RemoteToggle" && b.DataContext == r).Single()); // remote branches start closed
        await Until(() => Find<Border>(b => b.DataContext is BranchViewModel { Name: "origin/feature/remote-only" }).Any(), "remote branches shown");
        menu = OpenMenu("origin/feature/remote-only");
        menu[0].Command!.Execute(menu[0].CommandParameter);
        Branch("origin/feature/remote-only").ContextMenu!.Close();
        await Until(() => r.BranchName == "feature/remote-only", "checked out");

        // On a hosting service, the menu opens the branch's page where it is pushed.
        Uri? opened = null;
        _vm.OpenUri = u => { opened = u; return Task.CompletedTask; };
        _s.Git(d, "remote", "set-url", "origin", "https://github.com/someone/app.git");
        _s.Git(d, "branch", "local-only");
        await r.LoadRemoteAsync(); await r.LoadBranchesAsync();
        await Until(() => Find<Border>(b => b.DataContext is BranchViewModel { Name: "local-only" }).Any(), "branch listed");
        menu = OpenMenu("feature/a");
        Assert.Equal("Open in GitHub", menu[^1].Header);
        menu[^1].Command!.Execute(menu[^1].CommandParameter);
        await Until(() => opened != null, "page opened");
        Assert.Equal("https://github.com/someone/app/tree/feature/a", opened!.AbsoluteUri);
        Branch("feature/a").ContextMenu!.Close();

        // The repository's own menu opens the current branch's page too.
        var row = Find<Border>(b => b.DataContext == r && b.Classes.Contains("row")).First();
        var rp = row.TranslatePoint(new Point(200, row.Bounds.Height / 2), _w)!.Value;
        _w.MouseDown(rp, MouseButton.Right); _w.MouseUp(rp, MouseButton.Right);
        Dispatcher.UIThread.RunJobs();
        var rowMenu = row.ContextMenu!.Items.OfType<MenuItem>().Where(m => m.IsVisible).ToList();
        Assert.Equal(["Open console", "Open folder", "Open in GitHub"], rowMenu.Select(m => m.Header));
        Shot("repo-menu-browser");
        opened = null;
        rowMenu[^1].Command!.Execute(rowMenu[^1].CommandParameter);
        await Until(() => opened != null, "repository page opened");
        Assert.Equal("https://github.com/someone/app/tree/feature/remote-only", opened!.AbsoluteUri);
        row.ContextMenu.Close();

        opened = null;
        menu = OpenMenu("local-only");
        menu[^1].Command!.Execute(menu[^1].CommandParameter);
        await Until(() => r.Message == "local-only is not on a remote yet: push it first", "not pushed");
        Assert.Null(opened);
    });

    [Fact]
    public Task History_tab_opens_commits_and_files_and_labels_branches() => Ui(async () =>
    {
        var d = _s.Clone("app");
        _s.Git(d, "config", "user.name", "t"); _s.Git(d, "config", "user.email", "t@example.invalid");
        _s.Git(d, "checkout", "-q", "feature/a"); _s.Commit(d, "a.txt", "a"); _s.Git(d, "commit", "-q", "--amend", "-m", "On the feature");
        _s.Git(d, "checkout", "-q", "master"); _s.Commit(d, "m.txt", "m"); _s.Git(d, "commit", "-q", "--amend", "-m", "On master");
        Sandbox.Write(d, "file.txt", "changed\n");
        _vm.RefreshCommand.Execute(null); await Idle();
        var r = Row("app");
        r.IsExpanded = true;
        var t = r.Tree;
        await Until(() => t.Unstaged.Count == 1, "changes listed");
        Assert.Equal("Changes (1)", t.ChangesTabTitle);
        await Task.Delay(700); // or the first click joins the previous test's last one as a double-click

        Border Commit(string subject) => Find<Border>(b => b.DataContext is CommitViewModel c && c.Subject == subject && b.Classes.Contains("branch")).First();
        Click(Find<Button>(b => b.Name == "HistoryTab" && b.DataContext == t).Single());
        await Until(() => t.Commits.Count == 2, "history of this branch");
        Assert.Equal(["On master", "1"], t.Commits.Select(c => c.Subject));
        Assert.Equal(["This branch · master", "All branches"], t.Scopes.Select(s => s.Label)); // on master: no separate main entry
        Assert.False(Find<TextBox>(b => b.Name == "CommitMessage").Any()); // the commit box is for Changes only

        Click(Commit("On master"));
        await Until(() => t.DiffTitle.EndsWith("· On master") && t.Commits[0].Files.Count == 1, "commit opened");
        Assert.True(t.Commits[0].IsExpanded && t.Commits[0].IsChosen);
        Assert.Contains(t.Diff, l => l.IsHunk && l.Text == "m.txt");
        Click(Find<Border>(b => b.DataContext is CommitFileViewModel { Name: "m.txt" }).First());
        await Until(() => t.DiffTitle.EndsWith("· m.txt"), "file of the commit");
        Assert.True(t.Commits[0].Files[0].IsChosen);
        Assert.False(t.Commits[0].IsChosen);
        Shot("history");

        t.Scope = t.Scopes.Single(s => s.Scope == HistoryScope.AllBranches);
        await Until(() => t.Commits.Count == 3, "all branches");
        var feature = t.Commits.Single(c => c.Subject == "On the feature");
        Assert.True(feature.HasLabel && feature.IsTip);
        Assert.Equal("feature/a", feature.Label);
        Assert.Equal("master", t.Commits.Single(c => c.Subject == "1").Label);
        Assert.True(t.Commits.Single(c => c.Subject == "On master").IsExpanded); // still open after the reload
        await Until(() => t.Commits.Single(c => c.Subject == "On master").Files is [{ IsChosen: true }]
                          && Find<TextBlock>(x => x.Text == "m.txt").Any(), "its files shown and the file still chosen");
        Shot("history-all");
        _vm.Theme = "Dark"; Dispatcher.UIThread.RunJobs(); Shot("history-dark"); _vm.Theme = "Light";

        // Changes takes the diff pane back; History shows its file again.
        Click(Find<Button>(b => b.Name == "ChangesTab" && b.DataContext == t).Single());
        await Until(() => t.DiffTitle == "", "changes tab, nothing chosen");
        Assert.True(Find<TextBox>(b => b.Name == "CommitMessage").Any());
        Click(Find<Button>(b => b.Name == "HistoryTab" && b.DataContext == t).Single());
        await Until(() => t.DiffTitle.EndsWith("· m.txt"), "history diff back");
    });

    private readonly List<(string File, IReadOnlyList<string> Args)> _installed = [];

    /// <summary>An installed 0.1.2 that finds 0.1.5 on a fake GitHub.</summary>
    private UpdatesViewModel InstalledCopy(MainViewModel vm, InstallKind kind)
    {
        var http = new FakeHttp();
        http.SetReleases(http.AddRelease("0.1.5"), http.AddRelease("0.1.2"));
        return new UpdatesViewModel(vm, new Updater(new HttpClient(http), Path.Combine(_s.Work, "..", "updates")), "0.1.2",
            Path.Combine(_s.Work, "..", "app"), kind) { StartInstaller = (f, a) => _installed.Add((f, a)) };
    }

    [Fact]
    public Task Update_is_downloaded_then_installed_when_asked() => Ui(async () =>
    {
        MakeUpdates = vm => InstalledCopy(vm, InstallKind.Installer);
        _w.Close(); await Open();
        Assert.False(_w.FindControl<Border>("UpdateBar")!.IsVisible);
        await _vm.Updates.CheckAsync();
        _w.UpdateLayout();
        Assert.True(_w.FindControl<Border>("UpdateBar")!.IsEffectivelyVisible);
        Assert.Equal("Gitdrasil 0.1.5 is downloaded and ready to install.", _vm.Updates.BarText);
        Shot("update-bar");
        Assert.Empty(_installed);

        Click(_w.FindControl<Button>("InstallUpdateButton")!);
        var (file, args) = Assert.Single(_installed);
        Assert.EndsWith("Gitdrasil-0.1.5-win-x64-setup.exe", file);
        Assert.Equal("installer 0.1.5", File.ReadAllText(file));
        Assert.Contains("/RELAUNCH=1", args);
        Assert.False(_w.IsVisible); // closed, so the installer can replace the files
        _w.Close(); await Open(); // the test's own window for the clean-up
    });

    [Fact]
    public Task Automatic_updates_install_when_the_app_closes() => Ui(async () =>
    {
        MakeUpdates = vm => InstalledCopy(vm, InstallKind.Installer);
        _w.Close(); await Open();
        _vm.Updates.Mode = UpdatesViewModel.Automatic;
        await Until(() => _vm.Updates.HasUpdate && !_vm.Updates.IsChecking, "update found");
        Assert.Equal("Gitdrasil 0.1.5 is downloaded and installs when you close the app.", _vm.Updates.BarText);
        Assert.Empty(_installed);
        _w.Close();
        var (_, args) = Assert.Single(_installed);
        Assert.DoesNotContain("/RELAUNCH=1", args);
        Assert.Equal(UpdateMode.Automatic, new SettingsStore(_s.SettingsFile).Load().Updates);
        await Open();
    });

    [Fact]
    public Task Portable_copies_and_updates_off_only_tell() => Ui(async () =>
    {
        MakeUpdates = vm => InstalledCopy(vm, InstallKind.Portable);
        _w.Close(); await Open();
        await _vm.Updates.CheckAsync();
        Assert.Equal(("Gitdrasil 0.1.5 is available.", false), (_vm.Updates.BarText, _vm.Updates.CanInstall));

        MakeUpdates = vm => InstalledCopy(vm, InstallKind.Installer);
        _w.Close(); await Open();
        _vm.Updates.Mode = UpdatesViewModel.Off;
        await _vm.Updates.CheckAsync();
        Assert.False(_vm.Updates.HasUpdate); // off: no automatic checks
        await _vm.Updates.CheckAsync(manual: true);
        Assert.Equal(("Gitdrasil 0.1.5 is available.", false), (_vm.Updates.BarText, _vm.Updates.CanInstall)); // told, not downloaded
        _w.Close();
        Assert.Empty(_installed);
        await Open();
    });

    [Fact]
    public Task Development_builds_never_update() => Ui(async () =>
    {
        Assert.Equal(InstallKind.Development, _vm.Updates.Kind);
        Assert.False(_vm.Updates.CheckNowCommand.CanExecute(null));
        await _vm.Updates.CheckAsync(manual: true);
        Assert.False(_vm.Updates.HasUpdate);
    });

    /// <summary>A repository where feature/a and master changed the same line.</summary>
    private async Task<(string Dir, RepoViewModel Row)> ConflictingRepo()
    {
        var d = _s.Clone("app");
        foreach (var (k, v) in new[] { ("user.name", "t"), ("user.email", "t@example.invalid"), ("commit.gpgsign", "false"), ("core.autocrlf", "false") })
            _s.Git(d, "config", k, v);
        _s.Git(d, "checkout", "-q", "feature/a"); _s.Commit(d, "file.txt", "one\ntheirs\nthree\n");
        _s.Git(d, "checkout", "-q", "master"); _s.Commit(d, "file.txt", "one\nmine\nthree\n");
        _vm.RefreshCommand.Execute(null); await Idle();
        var r = Row("app");
        await r.LoadBranchesAsync();
        return (d, r);
    }

    [Fact]
    public Task A_conflicting_merge_is_resolved_and_finished_in_the_app() => Ui(async () =>
    {
        var (d, r) = await ConflictingRepo();
        _vm.Confirm = (_, _, _) => Task.FromResult(true);
        r.Tree.ShowHistory = true;
        var merge = _vm.MergeAsync(r.LocalBranches.Single(b => b.Name == "feature/a"));
        await Until(() => _w.OwnedWindows.Count == 1, "asks what to do with the conflicts");
        var buttons = _w.OwnedWindows.Single().GetVisualDescendants().OfType<Button>().Select(b => b.Content).ToList();
        Assert.Equal(["Undo the merge", "Resolve"], buttons);
        _w.OwnedWindows.Single().Close(true);
        await merge;

        // The row opens on the conflict, with the bar above it.
        var t = r.Tree;
        await Until(() => r.IsExpanded && t.ShowChanges && t.Diff.Count > 5, "conflict shown");
        Assert.Equal("Conflict · file.txt", t.DiffTitle);
        Assert.Equal(("Merge in progress: Merge branch 'feature/a'", "1 file with conflicts to resolve."), (t.PendingTitle, t.PendingNote));
        Button Named(string name) => Find<Button>(b => b.Name == name).Single();
        Assert.False(Named("FinishMergeButton").IsEffectivelyEnabled);
        Assert.False(Find<CheckBox>(c => c.Name == "AmendBox").Single().IsEffectivelyEnabled);
        t.Message = "x";
        Assert.False(t.CommitCommand.CanExecute(null));
        t.Message = "";
        Shot("conflict");
        _vm.Theme = "Dark"; Dispatcher.UIThread.RunJobs(); _w.UpdateLayout();
        Shot("conflict-dark");

        var menu = Find<Grid>(g => g.DataContext is FileChangeViewModel && g.ContextMenu != null).Single().ContextMenu!;
        menu.Open(); Dispatcher.UIThread.RunJobs();
        Assert.Equal(["Open in merge tool", "Mark as resolved", "Open in editor", "Open file location", "Copy path", "Remove (delete the file)…"],
            menu.Items.OfType<MenuItem>().Where(m => m.IsVisible).Select(m => m.Header));
        menu.Close();

        Click(Named("MergeToolButton"));
        await Until(() => _launcher.Merged.Count == 1, "merge tool opened");
        var (files, tool) = _launcher.Merged[0];
        Assert.Equal(("/tools/meld", "one\nmine\nthree\n", "one\ntheirs\nthree\n"), (tool, File.ReadAllText(files.Mine), File.ReadAllText(files.Theirs)));
        Directory.Delete(Path.GetDirectoryName(files.Mine)!, true);

        // Markers are still in the file: it asks, and "no" changes nothing.
        var asked = new List<string>();
        _vm.Confirm = (title, _, _) => { asked.Add(title); return Task.FromResult(false); };
        Click(Named("ResolvedButton"));
        await Until(() => asked.Count == 1, "asks about the markers");
        await t.StageAllCommand.ExecuteAsync(null);
        Assert.Equal(["file.txt still has conflict markers", "file.txt still has conflict markers"], asked);
        Assert.Equal(1, t.ConflictCount);

        // Resolved with our own version: nothing is staged, and the merge can still be finished.
        Sandbox.Write(d, "file.txt", "one\nmine\nthree\n");
        await Task.Delay(700); // not a double-click
        Click(Named("ResolvedButton"));
        await Until(() => t.ConflictCount == 0 && t.FinishMergeCommand.CanExecute(null), "resolved");
        Assert.Equal(2, asked.Count);
        Assert.False(t.IsConflictShown);
        Assert.Empty(t.Staged);
        Shot("conflict-resolved");
        Click(Named("FinishMergeButton"));
        await Until(() => !t.HasPending && !_vm.IsBusy, "merge finished");
        Assert.Equal("Merge branch 'feature/a'", _s.Git(d, "log", "-1", "--format=%B"));
        Assert.True(t.CanAmend);
    });

    [Fact]
    public Task A_conflicting_merge_is_undone_when_asked_or_aborted_later() => Ui(async () =>
    {
        var (d, r) = await ConflictingRepo();
        _vm.Confirm = (_, _, _) => Task.FromResult(true);
        var resolve = false;
        _vm.AskResolve = (_, _) => Task.FromResult(resolve);
        var other = r.LocalBranches.Single(b => b.Name == "feature/a");
        await _vm.MergeAsync(other);
        Assert.Equal("Merging feature/a conflicts in file.txt; the merge was undone", r.Message);
        Assert.Equal("", _s.Git(d, "status", "--porcelain"));
        Assert.False(r.IsExpanded);

        resolve = true;
        await _vm.MergeAsync(other);
        await Until(() => r.Tree.IsMerging, "merging");
        await Until(() => r.Tree.AbortMergeCommand.CanExecute(null), "ready");
        await r.Tree.AbortMergeCommand.ExecuteAsync(null);
        await Until(() => !r.Tree.HasPending, "aborted");
        Assert.Equal("", _s.Git(d, "status", "--porcelain"));
        Assert.Equal("one\nmine\nthree\n", File.ReadAllText(Path.Combine(d, "file.txt")));
    });

    [Fact]
    public Task The_merge_tool_is_detected_or_set_in_the_preferences() => Ui(async () =>
    {
        Assert.Equal("Detected Meld: /tools/meld", _vm.MergeToolInfo);
        var odd = Path.Combine(_s.Work, "notepad.exe");
        _vm.MergeTool = odd;
        Assert.True(_vm.IsMergeToolWrong);
        Assert.StartsWith("There is no merge tool", _vm.MergeToolInfo);
        File.WriteAllText(odd, ""); _vm.MergeTool = ""; _vm.MergeTool = odd;
        Assert.StartsWith("Gitdrasil does not know how to start notepad.exe", _vm.MergeToolInfo);
        var good = Path.Combine(_s.Work, "kdiff3.exe");
        File.WriteAllText(good, ""); _vm.MergeTool = $"\"{good}\"";
        Assert.Equal((false, $"Using KDiff3: {good}"), (_vm.IsMergeToolWrong, _vm.MergeToolInfo));
        Assert.Equal(good, new SettingsStore(_s.SettingsFile).Load().MergeTool);
        _launcher.MergeTool = null; _vm.MergeTool = "";
        Assert.False(_vm.IsMergeToolWrong); // none installed is not a mistake
        Assert.StartsWith("No merge tool was found", _vm.MergeToolInfo);
        await Task.CompletedTask;
    });

    [Fact]
    public Task Panels_are_resized_by_dragging_their_bottom_edge() => Ui(async () =>
    {
        _s.Clone("app"); _s.Clone("other");
        _vm.RefreshCommand.Execute(null); await Idle();
        Row("app").IsExpanded = true;
        await Until(() => Row("app").LocalBranches.Count == 2, "opened");
        await Task.Delay(700); // not a double-click with the previous test's last click

        Border Grip(string repo) => Find<Border>(b => b.Name == "PanelGrip" && b.DataContext == Row(repo)).Single();
        Grid Panels(string repo) => Find<Grid>(g => g.Name == "RepoPanels" && g.DataContext == Row(repo)).Single();
        Point Middle(Control c) => c.TranslatePoint(new Point(c.Bounds.Width / 2, c.Bounds.Height / 2), _w)!.Value;
        double Saved() => new SettingsStore(_s.SettingsFile).Load().PanelHeight;
        void Drag(double y)
        {
            _w.UpdateLayout();
            var from = Middle(Grip("app"));
            _w.MouseMove(from); _w.MouseDown(from, MouseButton.Left);
            _w.MouseMove(from.WithY(from.Y + y / 2)); _w.MouseMove(from.WithY(from.Y + y));
            Assert.Equal(500, Saved()); // written once, when let go
            _w.MouseUp(from.WithY(from.Y + y), MouseButton.Left);
            Dispatcher.UIThread.RunJobs(); _w.UpdateLayout();
        }

        Assert.Equal(500, Panels("app").Bounds.Height);
        Grip("app").BringIntoView(); _w.UpdateLayout();
        Drag(-100);
        Assert.Equal((400, 400), (Panels("app").Bounds.Height, Saved()));
        Shot("panels-short");
        _w.MouseMove(Middle(Grip("app")) + new Point(0, -60)); // no longer held: moving does nothing
        Assert.Equal(400, _vm.PanelHeight);

        // The other repository has the same height, and it is still there after a restart.
        Row("other").IsExpanded = true;
        await Until(() => Find<Grid>(g => g.Name == "RepoPanels" && g.DataContext == Row("other")).Any(), "second opened");
        Assert.Equal(400, Panels("other").Bounds.Height);
        _w.Close(); await Open();
        Assert.Equal(400, _vm.PanelHeight);

        Row("app").IsExpanded = true;
        await Until(() => Row("app").LocalBranches.Count == 2, "opened again");
        await Task.Delay(700);
        Grip("app").BringIntoView(); _w.UpdateLayout();
        Click(Grip("app"), times: 2);
        Assert.Equal((500, 500), (Panels("app").Bounds.Height, Saved()));

        // Past the bottom of the window: every move grows the panels further, and the grip stays in view.
        Grip("app").BringIntoView(); _w.UpdateLayout();
        await Task.Delay(700);
        var at = Middle(Grip("app"));
        _w.MouseMove(at); _w.MouseDown(at, MouseButton.Left);
        for (var i = 0; i < 12; i++) _w.MouseMove(new Point(at.X, 795 + i % 2));
        _w.MouseUp(new Point(at.X, 795), MouseButton.Left);
        Dispatcher.UIThread.RunJobs(); _w.UpdateLayout();
        Assert.True(_vm.PanelHeight > 700, $"{_vm.PanelHeight}");
        Assert.InRange(Middle(Grip("app")).Y, 100, 800);
        Shot("panels-long");

        _vm.PanelHeight = 10;
        Assert.Equal(320, _vm.PanelHeight); // everything stays usable
        _vm.PanelHeight = 1e9;
        Assert.Equal(4000, _vm.PanelHeight);
    });
}

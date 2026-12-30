using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Gitdrasil.Core;

namespace Gitdrasil.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private DateTime _lastRefresh = DateTime.UtcNow;
    private Window? _pickOwner; // the dialog that a folder picker belongs to

    public MainWindow() : this(MainViewModel.Create()) { }

    public MainWindow(MainViewModel vm)
    {
        _vm = vm;
        DataContext = vm;
        vm.IsDark = () => ActualThemeVariant == ThemeVariant.Dark;
        vm.Confirm = (title, text, action) => ConfirmAsync(title, text, action);
        vm.AskResolve = (title, text) => ConfirmAsync(title, text, "Resolve", "Undo the merge");
        vm.AskBranchName = AskBranchNameAsync;
        vm.Ask = AskAsync;
        vm.AskClone = AskCloneAsync;
        vm.AskProject = q => new ProjectDialog(q, async dialog =>
            {
                _pickOwner = dialog;
                try { return await vm.PickFolders("Folder with repositories, or one repository", true); } finally { _pickOwner = null; }
            },
            (owner, title, text, action) => ConfirmAsync(title, text, action, owner: owner)) { RequestedThemeVariant = ActualThemeVariant }.ShowDialog<ProjectAnswer?>(this);
        vm.PickFolders = async (title, several) => [.. (await (_pickOwner ?? this).StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = several }))
            .Select(f => f.TryGetLocalPath()).OfType<string>()];
        vm.ShowMessage = (title, text) => ConfirmAsync(title, text, "Close", null);
        vm.ScrollTo = r =>
        {
            UpdateLayout();
            this.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Classes.Contains("row") && b.DataContext == r)?.BringIntoView();
        };
        vm.OpenUri = async u => await Launcher.LaunchUriAsync(u);
        vm.CopyText = async t => { if (Clipboard is { } c) await c.SetTextAsync(t); };
        vm.ThemeChanged += ApplyTheme;
        InitializeComponent();
        Title = "Gitdrasil " + AppVersion;
        ApplyTheme(vm.Theme);
        ActualThemeVariantChanged += (_, _) => vm.Repaint();
        Opened += (_, _) =>
        {
            vm.RefreshCommand.Execute(null);
            vm.Updates.RequestExit = Close;
            vm.Updates.Start(TimeSpan.FromSeconds(20));
        };
        // With automatic updates, a downloaded update installs as the app closes.
        Closed += (_, _) => vm.Updates.OnExit();
        // Pick up whatever was done in a console or an IDE meanwhile.
        Activated += async (_, _) =>
        {
            if (DateTime.UtcNow - _lastRefresh < TimeSpan.FromSeconds(3)) return;
            _lastRefresh = DateTime.UtcNow;
            await vm.RefreshStatusesAsync();
        };
        KeyDown += (_, e) => { if (e.Key == Key.F5 && vm.RefreshCommand.CanExecute(null)) vm.RefreshCommand.Execute(null); };
    }

    /// <summary>The version the build was given, e.g. 0.1.12-beta.</summary>
    public static string AppVersion { get; } =
        (typeof(MainWindow).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .FirstOrDefault() as System.Reflection.AssemblyInformationalVersionAttribute)?.InformationalVersion.Split('+')[0] ?? "";

    private void ApplyTheme(string theme) => RequestedThemeVariant = theme switch
    {
        "Light" => ThemeVariant.Light,
        "Dark" => ThemeVariant.Dark,
        _ => ThemeVariant.Default,
    };

    /// <summary>The drop-down with the projects, and what can be done with the open one.</summary>
    private void OnProjects(object? sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        // Names go in a TextBlock: in a plain header, _ marks a keyboard shortcut.
        MenuItem Item(string text, string detail, System.Windows.Input.ICommand command, object? parameter = null) => new()
        {
            Command = command, CommandParameter = parameter,
            Header = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 10,
                Children = { new TextBlock { Text = text }, new TextBlock { Text = detail, Classes = { "muted" } } },
            },
        };
        MenuItem Choice(MenuItem item, bool chosen) { item.ToggleType = MenuItemToggleType.Radio; item.IsChecked = chosen; return item; }

        foreach (var p in _vm.Projects)
            menu.Items.Add(Choice(Item(p.Name, $"{p.Folders.Count} folder{(p.Folders.Count == 1 ? "" : "s")}", _vm.OpenProjectCommand, p), p == _vm.Project));
        if (_vm.Folder.Trim() is { Length: > 0 } folder)
            menu.Items.Add(Choice(Item(MainViewModel.FolderName(folder), "not saved", new AsyncRelayCommand(() => _vm.OpenFolderAsync(folder))), _vm.Project == null));
        if (menu.Items.Count > 0) menu.Items.Add(new Separator());
        if (_vm.Project is { } open) menu.Items.Add(Item($"Edit {open.Name}…", "", _vm.EditProjectCommand));
        else if (_vm.OpenFolders.Count > 0) menu.Items.Add(Item("Save as project…", "", _vm.SaveAsProjectCommand));
        menu.Items.Add(Item("New project…", "", _vm.NewProjectCommand));
        menu.Items.Add(Item("Open folder…", "", _vm.ChooseFolderCommand));
        menu.ShowAt((Control)sender!);
    }

    private async void OnBrowseGit(object? sender, RoutedEventArgs e)
    {
        var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Folder where git is installed" });
        if (picked.FirstOrDefault()?.TryGetLocalPath() is { } path) _vm.GitPath = path;
    }

    private void OnDetectGit(object? sender, RoutedEventArgs e) => _vm.GitPath = "";

    private async void OnBrowseEditor(object? sender, RoutedEventArgs e)
    {
        var picked = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Editor program" });
        if (picked.FirstOrDefault()?.TryGetLocalPath() is { } path) _vm.Editor = path;
    }

    private void OnDetectEditor(object? sender, RoutedEventArgs e) => _vm.Editor = "";

    private async void OnBrowseMergeTool(object? sender, RoutedEventArgs e)
    {
        var picked = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Merge tool program" });
        if (picked.FirstOrDefault()?.TryGetLocalPath() is { } path) _vm.MergeTool = path;
    }

    private void OnDetectMergeTool(object? sender, RoutedEventArgs e) => _vm.MergeTool = "";

    /// <summary>Double-click moves a file between the staged and unstaged lists.</summary>
    private async void OnFileDoubleTapped(object? sender, TappedEventArgs e)
    {
        e.Handled = true;
        if (sender is Control { DataContext: FileChangeViewModel f }) await f.Owner.ToggleAsync(f);
    }

    /// <summary>Row of the diff where the left button went down, for selecting lines by dragging. -1 when not on a row.</summary>
    private int _dragFrom = -1;

    private void OnDiffLoaded(object? sender, RoutedEventArgs e)
    {
        if (sender is not ListBox list) return;
        if (list.ContextMenu is { } menu) menu.Tag = list; // for OnCopyLines
        list.RemoveHandler(PointerPressedEvent, OnDiffPointerPressed); // Loaded comes again when the panel is reopened
        list.AddHandler(PointerPressedEvent, OnDiffPointerPressed, RoutingStrategies.Tunnel); // before the row handles it
    }

    private void OnDiffPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _dragFrom = -1;
        if (sender is not ListBox list || e.Source is not Visual v || !e.GetCurrentPoint(list).Properties.IsLeftButtonPressed
            || (e.KeyModifiers & ~KeyModifiers.Alt) != 0 || v.FindAncestorOfType<Button>(true) != null) return;
        if (v.FindAncestorOfType<ListBoxItem>(true) is { } item) _dragFrom = list.IndexFromContainer(item);
    }

    /// <summary>Dragging over the diff selects the lines passed, and scrolls at the top and bottom edges.</summary>
    private void OnDiffPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragFrom < 0 || sender is not ListBox list || _dragFrom >= list.ItemCount) return;
        if (!e.GetCurrentPoint(list).Properties.IsLeftButtonPressed) { _dragFrom = -1; return; }
        var y = e.GetPosition(list).Y;
        var rows = list.GetRealizedContainers().Select(c => (Index: list.IndexFromContainer(c), Top: c.TranslatePoint(default, list)?.Y ?? 0, c.Bounds.Height))
            .Where(r => r.Index >= 0 && r.Top + r.Height > 0 && r.Top < list.Bounds.Height).OrderBy(r => r.Index).ToList();
        if (rows.Count == 0) return;
        var to = y < 0 ? Math.Max(rows[0].Index - 1, 0)
            : y > list.Bounds.Height ? Math.Min(rows[^1].Index + 1, list.ItemCount - 1)
            : rows.LastOrDefault(r => r.Top <= y, rows[0]).Index;
        var (first, last) = (Math.Min(_dragFrom, to), Math.Max(_dragFrom, to));
        var chosen = list.Selection.SelectedIndexes;
        if (chosen.Count == last - first + 1 && chosen[0] == first && chosen[^1] == last) return;
        list.Selection.BeginBatchUpdate();
        list.Selection.Clear();
        list.Selection.SelectRange(first, last);
        list.Selection.EndBatchUpdate();
        list.ScrollIntoView(to);
    }

    private async void OnDiffKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not ListBox list || Application.Current?.PlatformSettings?.HotkeyConfiguration.Copy.Any(g => g.Matches(e)) != true) return;
        e.Handled = true;
        await CopyLinesAsync(list);
    }

    private async void OnCopyLines(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Parent: ContextMenu { Tag: ListBox list } }) await CopyLinesAsync(list);
    }

    private static Task CopyLinesAsync(ListBox list) => list.DataContext is WorkingTreeViewModel t
        ? t.CopyLinesAsync(list.Selection.SelectedIndexes.Order().Where(i => i < t.Diff.Count).Select(i => t.Diff[i])) : Task.CompletedTask;

    /// <summary>While the grip below the panels is dragged: how far below the panels' bottom edge it was taken.</summary>
    private double? _gripOffset;

    private static Control? PanelsAbove(object? grip) => (grip as Control)?.Parent is Panel p ? p.Children.FirstOrDefault(c => c.Name == "RepoPanels") : null;

    private void OnGripPressed(object? sender, PointerPressedEventArgs e)
    {
        if (PanelsAbove(sender) is not { } panels || !e.GetCurrentPoint(panels).Properties.IsLeftButtonPressed) return;
        _gripOffset = e.GetPosition(panels).Y - panels.Bounds.Height;
        e.Pointer.Capture((Control)sender!);
        e.Handled = true;
    }

    private void OnGripMoved(object? sender, PointerEventArgs e)
    {
        if (_gripOffset is not { } offset || PanelsAbove(sender) is not { } panels) return;
        // Measured from the top of the panels, so it stays right when the list scrolls along.
        var height = e.GetPosition(panels).Y - offset;
        if (Math.Abs(height - _vm.PanelHeight) < 1) return;
        _vm.PanelHeight = height;
        UpdateLayout();
        ((Control)sender!).BringIntoView(); // dragging past the bottom of the window goes on growing
    }

    private void OnGripReleased(object? sender, PointerReleasedEventArgs e) => EndGrip();
    private void OnGripCaptureLost(object? sender, PointerCaptureLostEventArgs e) => EndGrip();

    private void EndGrip()
    {
        if (_gripOffset == null) return;
        _gripOffset = null;
        _vm.SavePanelHeight();
    }

    private void OnGripDoubleTapped(object? sender, TappedEventArgs e)
    {
        e.Handled = true;
        _vm.PanelHeight = Gitdrasil.Core.Settings.DefaultPanelHeight;
        _vm.SavePanelHeight();
    }

    /// <summary>Ctrl+Enter commits from the message box.</summary>
    private void OnCommitKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || !e.KeyModifiers.HasFlag(KeyModifiers.Control) || sender is not Control { DataContext: WorkingTreeViewModel t }) return;
        e.Handled = true;
        if (t.CommitCommand.CanExecute(null)) t.CommitCommand.Execute(null);
    }

    /// <summary>After the start of the message is filled in, typing goes on behind it.</summary>
    private void OnFillRule(object? sender, RoutedEventArgs e)
    {
        var box = (sender as Visual)?.GetVisualAncestors().OfType<Grid>().SelectMany(g => g.Children.OfType<TextBox>()).FirstOrDefault(b => b.Name == "CommitMessage");
        box?.Focus();
        Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (box != null) box.CaretIndex = box.Text?.Length ?? 0; }); // once the text is there
    }

    /// <summary>These preferences apply on Enter or when leaving the box, not on every key.</summary>
    private void OnPreferenceKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox box) return;
        if (box.Name == "GitPathBox") _vm.GitPath = box.Text ?? "";
        else if (box.Name == "EditorBox") _vm.Editor = box.Text ?? "";
        else if (box.Name == "MergeToolBox") _vm.MergeTool = box.Text ?? "";
        else _vm.PullRequestTargets = box.Text ?? "";
    }

    private void OnAccountKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not TextBox { DataContext: ConnectionViewModel c } box) return;
        if (e.Key == Key.Enter) { c.Typed = box.Text ?? ""; c.ApplyTyped(); e.Handled = true; }
        else if (e.Key == Key.Escape) { c.CancelTyping(); e.Handled = true; }
    }

    private void OnAccountLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox { DataContext: ConnectionViewModel { IsTyping: true } c } && c.Typed.Trim() != "") c.ApplyTyped();
    }

    /// <summary>The checkbox, chevron, star and branch label handle their own clicks.</summary>
    private static bool OnControl(RoutedEventArgs e, object? row) =>
        (e.Source as Visual)?.GetSelfAndVisualAncestors().TakeWhile(v => v != row).Any(v => v is Button) ?? false;

    private void OnRowDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: RepoViewModel r } && !OnControl(e, sender)) _vm.OpenDefault(r);
    }

    private void OnRowPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control { DataContext: RepoViewModel r } || OnControl(e, sender)) return;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) _vm.SelectRange(r);
        else if (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta)) _vm.ToggleSelection(r);
    }

    private async void OnCommitTapped(object? sender, TappedEventArgs e)
    {
        e.Handled = true;
        if (sender is Control { DataContext: CommitViewModel c }) await c.Owner.ToggleCommitAsync(c);
    }

    private async void OnCommitFileTapped(object? sender, TappedEventArgs e)
    {
        e.Handled = true;
        if (sender is Control { DataContext: CommitFileViewModel f }) await f.Commit.Owner.ShowCommitFileAsync(f);
    }

    private async void OnBranchDoubleTapped(object? sender, TappedEventArgs e)
    {
        e.Handled = true;
        if (sender is Control { DataContext: BranchViewModel b }) await _vm.CheckoutAsync(b);
    }

    private async Task<string?> AskBranchNameAsync(IReadOnlyList<string> repos, Func<string, Task<string?>> validate)
    {
        var box = new TextBox { Name = "BranchNameBox", PlaceholderText = "feature/…" };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, [!TextBlock.ForegroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Danger") };
        var create = new Button { Name = "CreateBranchButton", Content = "Create", IsDefault = true, Classes = { "accent" } };
        var no = new Button { Content = "Cancel", IsCancel = true };
        var dialog = new Window
        {
            Title = "Gitdrasil", Width = 460, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, RequestedThemeVariant = ActualThemeVariant,
            Content = new StackPanel
            {
                Margin = new Thickness(20), Spacing = 12,
                Children =
                {
                    new TextBlock { Text = repos.Count == 1 ? "New branch" : $"New branch in {repos.Count} repositories", FontSize = 16, FontWeight = FontWeight.SemiBold },
                    box, error,
                    new TextBlock { Text = "Created from the current commit and checked out. Uncommitted changes move along.", TextWrapping = TextWrapping.Wrap },
                    new ScrollViewer { MaxHeight = 200, Content = new TextBlock { Text = string.Join("\n", repos), TextTrimming = TextTrimming.CharacterEllipsis } },
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { no, create } },
                },
            },
        };
        dialog.Opened += (_, _) => box.Focus();
        create.Click += async (_, _) =>
        {
            var name = (box.Text ?? "").Trim();
            error.Text = await validate(name);
            if (string.IsNullOrEmpty(error.Text)) dialog.Close(name);
        };
        no.Click += (_, _) => dialog.Close(null);
        return await dialog.ShowDialog<string?>(this);
    }

    private async Task<CloneRequest?> AskCloneAsync(IReadOnlyList<string> places)
    {
        var url = new TextBox { Name = "CloneUrlBox", PlaceholderText = "https://… or git@…" };
        var folder = new TextBox { Name = "CloneFolderBox", Text = places.FirstOrDefault() ?? "", PlaceholderText = "Folder to clone into" };
        var name = new TextBox { Name = "CloneNameBox", PlaceholderText = "Taken from the address" };
        var browse = new Button { Name = "CloneBrowseButton", Content = "Browse…", Margin = new Thickness(8, 0, 0, 0) };
        var where = new TextBlock { Name = "CloneTarget", TextWrapping = TextWrapping.Wrap, FontSize = 12, Classes = { "muted" } };
        var error = new TextBlock { Name = "CloneError", TextWrapping = TextWrapping.Wrap, [!TextBlock.ForegroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Danger") };
        var clone = new Button { Name = "CloneOkButton", Content = "Clone", IsDefault = true, Classes = { "accent" } };
        var no = new Button { Content = "Cancel", IsCancel = true };
        var choose = new Button { Name = "ClonePlacesButton", Content = "▼", Margin = new Thickness(8, 0, 0, 0), IsVisible = places.Count > 1 };
        ToolTip.SetTip(choose, "The project's folders");
        choose.Click += (_, _) =>
        {
            var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
            foreach (var p in places) menu.Items.Add(new MenuItem { Header = new TextBlock { Text = p }, Command = new RelayCommand(() => folder.Text = p) });
            menu.ShowAt(choose);
        };
        DockPanel.SetDock(browse, Dock.Right);
        DockPanel.SetDock(choose, Dock.Right);
        var dialog = new Window
        {
            Title = "Gitdrasil", Width = 560, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, RequestedThemeVariant = ActualThemeVariant,
            Content = new StackPanel
            {
                Margin = new Thickness(20), Spacing = 6,
                Children =
                {
                    new TextBlock { Text = "Clone a repository", FontSize = 16, FontWeight = FontWeight.SemiBold },
                    new TextBlock { Text = "Address", Margin = new Thickness(0, 6, 0, 0) }, url,
                    new TextBlock { Text = "Into folder", Margin = new Thickness(0, 6, 0, 0) }, new DockPanel { Children = { browse, choose, folder } },
                    new TextBlock { Text = "Name", Margin = new Thickness(0, 6, 0, 0) }, name,
                    where, error,
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { no, clone } },
                },
            },
        };
        // The name follows the address until another one is typed.
        var suggested = "";
        CloneRequest Request() => new(CloneRequest.CleanUrl(url.Text ?? ""), (folder.Text ?? "").Trim(), (name.Text ?? "").Trim());
        void Update()
        {
            error.Text = "";
            var r = Request();
            where.Text = r.Folder != "" && r.Name != "" ? "Clones into " + System.IO.Path.Combine(r.Folder, r.Name) : "";
        }
        url.TextChanged += (_, _) =>
        {
            var next = CloneRequest.NameFromUrl(url.Text ?? "");
            if ((name.Text ?? "") == suggested) name.Text = next;
            suggested = next;
            Update();
        };
        folder.TextChanged += (_, _) => Update();
        name.TextChanged += (_, _) => Update();
        browse.Click += async (_, _) =>
        {
            var from = System.IO.Path.IsPathFullyQualified(folder.Text ?? "") ? await dialog.StorageProvider.TryGetFolderFromPathAsync(folder.Text!) : null;
            var picked = await dialog.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Folder to clone into", SuggestedStartLocation = from });
            if (picked.FirstOrDefault()?.TryGetLocalPath() is { } path) folder.Text = path;
        };
        dialog.Opened += (_, _) => url.Focus();
        clone.Click += (_, _) =>
        {
            var r = Request();
            error.Text = r.Problem();
            if (string.IsNullOrEmpty(error.Text)) dialog.Close(r);
        };
        no.Click += (_, _) => dialog.Close(null);
        return await dialog.ShowDialog<CloneRequest?>(this);
    }

    private async Task<Answer?> AskAsync(Question q)
    {
        var box = new TextBox { Name = "AskBox", PlaceholderText = q.Placeholder };
        var second = new TextBox { Name = "AskSecondBox", PlaceholderText = q.SecondPlaceholder, IsVisible = q.SecondPlaceholder != null,
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 64 };
        var option = new CheckBox { Name = "AskOption", Content = q.Option, IsChecked = q.OptionValue, IsVisible = q.Option != null };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, [!TextBlock.ForegroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Danger") };
        var yes = new Button { Name = "AskButton", Content = q.Action, IsDefault = true, Classes = { "accent" } };
        var no = new Button { Content = "Cancel", IsCancel = true };
        var dialog = new Window
        {
            Title = "Gitdrasil", Width = 440, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, RequestedThemeVariant = ActualThemeVariant,
            Content = new StackPanel
            {
                Margin = new Thickness(20), Spacing = 12,
                Children =
                {
                    new TextBlock { Text = q.Title, FontSize = 16, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = q.Text, TextWrapping = TextWrapping.Wrap },
                    box, second, option, error,
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { no, yes } },
                },
            },
        };
        dialog.Opened += (_, _) => box.Focus();
        yes.Click += async (_, _) =>
        {
            var text = (box.Text ?? "").Trim();
            error.Text = q.Validate == null ? null : await q.Validate(text);
            if (string.IsNullOrEmpty(error.Text)) dialog.Close(new Answer(text, second.Text ?? "", option.IsChecked == true));
        };
        no.Click += (_, _) => dialog.Close(null);
        return await dialog.ShowDialog<Answer?>(this);
    }

    /// <summary>A click on a stash or tag shows its changes.</summary>
    private async void OnRefTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: RefViewModel r }) await r.Owner.ShowAsync(r);
    }

    private async Task<bool> ConfirmAsync(string title, string text, string action, string? cancel = "Cancel", Window? owner = null)
    {
        var yes = new Button { Content = action, IsDefault = true, Classes = { "accent" } };
        var no = new Button { Content = cancel, IsCancel = true, IsVisible = cancel != null };
        var dialog = new Window
        {
            Title = "Gitdrasil", Width = 440, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, RequestedThemeVariant = ActualThemeVariant,
            Content = new StackPanel
            {
                Margin = new Thickness(20), Spacing = 12,
                Children =
                {
                    new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { no, yes } },
                },
            },
        };
        yes.Click += (_, _) => dialog.Close(true);
        no.Click += (_, _) => dialog.Close(false);
        return await dialog.ShowDialog<bool>(owner ?? this);
    }
}

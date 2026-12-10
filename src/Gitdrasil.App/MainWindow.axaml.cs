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

namespace Gitdrasil.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private DateTime _lastRefresh = DateTime.UtcNow;

    public MainWindow() : this(MainViewModel.Create()) { }

    public MainWindow(MainViewModel vm)
    {
        _vm = vm;
        DataContext = vm;
        vm.IsDark = () => ActualThemeVariant == ThemeVariant.Dark;
        vm.Confirm = ConfirmAsync;
        vm.AskBranchName = AskBranchNameAsync;
        vm.Ask = AskAsync;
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

    private async void OnBrowse(object? sender, RoutedEventArgs e)
    {
        var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Folder with your repositories" });
        if (picked.FirstOrDefault()?.TryGetLocalPath() is { } path) await _vm.OpenFolderAsync(path);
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

    /// <summary>Double-click moves a file between the staged and unstaged lists.</summary>
    private async void OnFileDoubleTapped(object? sender, TappedEventArgs e)
    {
        e.Handled = true;
        if (sender is Control { DataContext: FileChangeViewModel f }) await f.Owner.ToggleAsync(f);
    }

    /// <summary>Ctrl+Enter commits from the message box.</summary>
    private void OnCommitKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || !e.KeyModifiers.HasFlag(KeyModifiers.Control) || sender is not Control { DataContext: WorkingTreeViewModel t }) return;
        e.Handled = true;
        if (t.CommitCommand.CanExecute(null)) t.CommitCommand.Execute(null);
    }

    /// <summary>These preferences apply on Enter or when leaving the box, not on every key.</summary>
    private void OnPreferenceKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox box) return;
        if (box.Name == "GitPathBox") _vm.GitPath = box.Text ?? "";
        else if (box.Name == "EditorBox") _vm.Editor = box.Text ?? "";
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

    private void OnFolderKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _vm.RefreshCommand.CanExecute(null)) _vm.RefreshCommand.Execute(null);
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

    private async Task<bool> ConfirmAsync(string title, string text, string action)
    {
        var yes = new Button { Content = action, IsDefault = true, Classes = { "accent" } };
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
                    new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { no, yes } },
                },
            },
        };
        yes.Click += (_, _) => dialog.Close(true);
        no.Click += (_, _) => dialog.Close(false);
        return await dialog.ShowDialog<bool>(this);
    }
}

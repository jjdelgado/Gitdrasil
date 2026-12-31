using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Gitdrasil.Core;

namespace Gitdrasil.App;

/// <summary>The preferences, in sections. It stays open next to the main window, and every change applies straight away.</summary>
public partial class PreferencesWindow : Window
{
    private readonly MainViewModel _vm;

    public PreferencesWindow() : this(MainViewModel.Create()) { }

    public PreferencesWindow(MainViewModel vm)
    {
        _vm = vm;
        DataContext = vm;
        InitializeComponent();
        VersionText.Text = MainWindow.AppVersion is { Length: > 0 } v ? "Version " + v : "";
        GitHubLink.Content = Updater.WebPage.Replace("https://", "");
        // These boxes apply on Enter or when leaving them, not on every key. Emptying one with its ✕ applies too.
        AddHandler(KeyDownEvent, (_, e) => { if (e.Key == Key.Enter) Apply(e.Source); });
        AddHandler(Button.ClickEvent, (_, e) =>
        {
            if (e.Source is Button b && b.Classes.Contains("clearText") && b.FindAncestorOfType<TextBox>() is { } box) Apply(box);
        });
        Closing += (_, _) =>
        {
            // Closing does not leave the box first.
            if (FocusManager?.GetFocusedElement() is not TextBox box) return;
            if (box is { Name: "AccountBox" }) OnAccountLostFocus(box, new RoutedEventArgs()); else Apply(box);
        };
    }

    private void Apply(object? source)
    {
        var box = source as TextBox;
        var text = box?.Text ?? "";
        switch (box?.Name)
        {
            case "GitPathBox": _vm.GitPath = text; break;
            case "EditorBox": _vm.Editor = text; break;
            case "MergeToolBox": _vm.MergeTool = text; break;
            case "PrTargetsBox": _vm.PullRequestTargets = text; break;
        }
    }

    private async void OnBrowseGit(object? sender, RoutedEventArgs e)
    {
        var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Folder where git is installed" });
        if (picked.FirstOrDefault()?.TryGetLocalPath() is { } path) _vm.GitPath = path;
    }

    private async void OnBrowseEditor(object? sender, RoutedEventArgs e)
    {
        if (await PickProgramAsync("Editor program") is { } path) _vm.Editor = path;
    }

    private async void OnBrowseMergeTool(object? sender, RoutedEventArgs e)
    {
        if (await PickProgramAsync("Merge tool program") is { } path) _vm.MergeTool = path;
    }

    private async Task<string?> PickProgramAsync(string title) =>
        (await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = title })).FirstOrDefault()?.TryGetLocalPath();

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

    private async void OnGitHub(object? sender, RoutedEventArgs e) => await _vm.OpenUri(new Uri(Updater.WebPage));
}

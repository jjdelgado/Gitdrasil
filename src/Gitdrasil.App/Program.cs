using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.VisualTree;
using Avalonia.Markup.Xaml;
using Gitdrasil.Core;

namespace Gitdrasil.App;

public static class Program
{
    [STAThread]
    public static void Main(string[] args) => BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().LogToTrace();
}

public class App : Application
{
    private static bool _clearing;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        if (_clearing) return;
        _clearing = true;
        // The ✕ that App.axaml puts in every text box: empties it and leaves the caret there.
        Button.ClickEvent.AddClassHandler<Button>((b, _) =>
        {
            if (!b.Classes.Contains("clearText") || b.FindAncestorOfType<TextBox>() is not { } box) return;
            box.Clear();
            box.Focus();
        });
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new MainWindow(MainViewModel.Create());
        base.OnFrameworkInitializationCompleted();
    }
}

using System.Reflection;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Gitdrasil.Core;

namespace Gitdrasil.App;

/// <summary>Checks for new releases and, on Windows installs, downloads and installs them.</summary>
public partial class UpdatesViewModel : ObservableObject
{
    public static readonly TimeSpan CheckEvery = TimeSpan.FromHours(6);
    public const string Off = "Off", DownloadOnly = "Download only, install when I say", Automatic = "Install when Gitdrasil closes";

    private readonly MainViewModel _main;
    private readonly Updater _updater;
    private readonly string _appFolder;
    private Release? _release;
    private string? _installer;
    private bool _started;
    private CancellationTokenSource? _loop;

    public UpdatesViewModel(MainViewModel main, Updater updater, string? version, string appFolder, InstallKind? kind = null)
    {
        (_main, _updater, _appFolder) = (main, updater, appFolder);
        Current = AppVersion.Parse(version);
        Kind = kind ?? Updater.DetectInstall(appFolder, Current);
        Status = Kind switch
        {
            InstallKind.Development => "Development build: updates are off.",
            InstallKind.Portable => "Portable copy: you are told about new versions, and download them yourself.",
            InstallKind.Linux => "You are told about new versions; install them with your package manager or the tarball.",
            _ => "",
        };
    }

    public static UpdatesViewModel CreateDefault(MainViewModel main) => new(main,
        new Updater(Updater.CreateHttpClient(), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Gitdrasil", "updates")),
        typeof(UpdatesViewModel).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
        AppContext.BaseDirectory);

    public AppVersion? Current { get; }
    public InstallKind Kind { get; }
    public bool CanUpdate => Kind != InstallKind.Development;

    /// <summary>Starts the installer. Tests replace it.</summary>
    public Action<string, IReadOnlyList<string>> StartInstaller { get; set; } = Updater.StartInstaller;
    /// <summary>Set by the window: closes the app.</summary>
    public Action RequestExit { get; set; } = () => { };

    public string[] Modes { get; } = [Off, DownloadOnly, Automatic];

    public string Mode
    {
        get => _main.Settings.Updates switch { UpdateMode.Off => Off, UpdateMode.Automatic => Automatic, _ => DownloadOnly };
        set
        {
            var mode = value switch { Off => UpdateMode.Off, Automatic => UpdateMode.Automatic, _ => UpdateMode.Download };
            if (value is null || mode == _main.Settings.Updates) return;
            _main.Settings.Updates = mode;
            _main.SaveSettings();
            OnPropertyChanged();
            if (mode == UpdateMode.Off) HasUpdate = false;
            else _ = CheckAsync();
        }
    }

    public bool IncludePrereleases
    {
        get => _main.Settings.UpdateToPrereleases;
        set
        {
            if (value == _main.Settings.UpdateToPrereleases) return;
            _main.Settings.UpdateToPrereleases = value;
            _main.SaveSettings();
            OnPropertyChanged();
            _ = CheckAsync(manual: true);
        }
    }

    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _hasUpdate;
    [ObservableProperty] private bool _canInstall;
    [ObservableProperty] private string _barText = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckNowCommand))]
    private bool _isChecking;

    /// <summary>Checks soon after start-up, then every few hours, unless updates are off.</summary>
    public void Start(TimeSpan firstDelay)
    {
        if (!CanUpdate || _loop != null) return;
        _loop = new CancellationTokenSource();
        var ct = _loop.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(firstDelay, ct);
                while (!ct.IsCancellationRequested)
                {
                    await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => CheckAsync());
                    await Task.Delay(CheckEvery, ct);
                }
            }
            catch (OperationCanceledException) { }
        }, ct);
    }

    public void Stop() => _loop?.Cancel();

    private bool CanCheck => CanUpdate && !IsChecking;

    [RelayCommand(CanExecute = nameof(CanCheck))]
    private Task CheckNowAsync() => CheckAsync(manual: true);

    /// <summary>A manual check also works when updates are off, but then only tells.</summary>
    public async Task CheckAsync(bool manual = false)
    {
        if (!CanUpdate || IsChecking || Current is null || (_main.Settings.Updates == UpdateMode.Off && !manual)) return;
        IsChecking = true;
        Status = "Checking for updates…";
        try
        {
            var release = await _updater.FindAsync(Current, IncludePrereleases);
            if (release == null)
            {
                (_release, _installer, HasUpdate, CanInstall) = (null, null, false, false);
                _updater.CleanUp(null);
                Status = $"Up to date ({Current}). Checked at {DateTime.Now:HH:mm}.";
                return;
            }
            _release = release;
            var download = Kind == InstallKind.Installer && _main.Settings.Updates != UpdateMode.Off && release.Installer != null;
            // Downloaded files sit in a folder named after their version.
            var have = _installer != null && Path.GetFileName(Path.GetDirectoryName(_installer)) == release.Version.ToString();
            if (!have)
            {
                _installer = null;
                CanInstall = false;
                if (download)
                {
                    Status = $"Downloading Gitdrasil {release.Version}…";
                    _installer = await _updater.DownloadAsync(release);
                    _updater.CleanUp(release.Version);
                }
            }
            CanInstall = _installer != null;
            BarText = !CanInstall ? $"Gitdrasil {release.Version} is available."
                : _main.Settings.Updates == UpdateMode.Automatic ? $"Gitdrasil {release.Version} is downloaded and installs when you close the app."
                : $"Gitdrasil {release.Version} is downloaded and ready to install.";
            Status = BarText;
            HasUpdate = true;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or IOException
                                      or InvalidOperationException or UnauthorizedAccessException or KeyNotFoundException)
        {
            Status = "Could not check for updates: " + e.Message;
        }
        finally { IsChecking = false; }
    }

    /// <summary>Installs now and opens the new version when done.</summary>
    [RelayCommand]
    private void InstallNow()
    {
        if (_installer == null) return;
        if (_main.IsBusy) { BarText = "Wait for the running operation to finish, then install."; return; }
        if (Launch(relaunch: true)) RequestExit();
    }

    [RelayCommand]
    private Task OpenReleasePageAsync() => _release == null ? Task.CompletedTask : _main.OpenUri(new Uri(_release.PageUrl));

    [RelayCommand]
    private void Later() => HasUpdate = false;

    /// <summary>Called when the window closes: with automatic updates, a downloaded update is installed now.</summary>
    public void OnExit()
    {
        Stop();
        if (_main.Settings.Updates == UpdateMode.Automatic && _installer != null) Launch(relaunch: false);
    }

    private bool Launch(bool relaunch)
    {
        if (_started || _installer == null) return _started;
        try
        {
            StartInstaller(_installer, Updater.InstallerArguments(_appFolder, relaunch));
            _started = true;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            BarText = Status = "Could not start the installer: " + e.Message;
        }
        return _started;
    }
}

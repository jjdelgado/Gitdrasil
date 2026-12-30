using System.Text.Json;

namespace Gitdrasil.Core;

public sealed class Settings
{
    /// <summary>The folder opened without a project, if any.</summary>
    public string Folder { get; set; } = "";
    public List<Project> Projects { get; set; } = [];
    /// <summary>Name of the open project. Empty when <see cref="Folder"/> is open.</summary>
    public string Project { get; set; } = "";
    public int ScanDepth { get; set; } = 2;
    public string Theme { get; set; } = "System";
    public string Console { get; set; } = "";
    public string MainBranches { get; set; } = "master, main";
    /// <summary>Pull request target branches, comma separated. Empty turns the check off.</summary>
    public string PullRequestTargets { get; set; } = "develop";

    /// <summary>Git executable or folder. Empty means detect.</summary>
    public string GitPath { get; set; } = "";

    /// <summary>Editor executable. Empty means VS Code when found, otherwise the system default.</summary>
    public string Editor { get; set; } = "";

    /// <summary>Merge tool executable. Empty means the first known one found.</summary>
    public string MergeTool { get; set; } = "";

    /// <summary>Account to sign in with, by connection key ("azure:org", "https://host"). Missing means git decides.</summary>
    public Dictionary<string, string> Accounts { get; set; } = [];

    /// <summary>Off, Download (tell, install when asked) or Automatic (install when the app closes).</summary>
    [System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<UpdateMode>))]
    public UpdateMode Updates { get; set; } = UpdateMode.Download;

    /// <summary>Also offer betas and release candidates.</summary>
    public bool UpdateToPrereleases { get; set; }

    public int Parallel { get; set; } = 6;

    /// <summary>Height of an open repository's lists, diff and commit box; the same for all of them.</summary>
    public double PanelHeight { get; set; } = DefaultPanelHeight;
    public const double DefaultPanelHeight = 500;

    public List<string> Favourites { get; set; } = [];

    public IReadOnlyList<string> MainNames() => Names(MainBranches);
    public IReadOnlyList<string> PullRequestTargetNames() => [.. Names(PullRequestTargets).Distinct()];

    private static string[] Names(string list) =>
        list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

public sealed class SettingsStore(string file)
{
    /// <summary>GITDRASIL_SETTINGS overrides the location.</summary>
    public static string DefaultFile =>
        Environment.GetEnvironmentVariable("GITDRASIL_SETTINGS") is { Length: > 0 } f ? f
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Gitdrasil", "settings.json");

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public Settings Load()
    {
        if (!File.Exists(file)) return new Settings();
        try { return JsonSerializer.Deserialize<Settings>(File.ReadAllText(file)) ?? new Settings(); }
        catch (JsonException)
        {
            File.Copy(file, file + ".bad", true); // keep the favourites recoverable
            return new Settings();
        }
    }

    public void Save(Settings s)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(s, Json));
        File.Move(file + ".tmp", file, true);
    }
}

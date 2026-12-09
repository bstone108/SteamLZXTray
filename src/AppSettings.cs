using System.Text.Json.Serialization;

namespace SteamLZXTray;

internal enum ScheduleMode { Daily, Interval, ManualOnly }

/// <summary>User settings (settings.json). Property names are the file format; don't rename them.</summary>
internal sealed class AppSettings
{
    public int CpuThresholdPercent { get; set; } = 50;
    /// <summary>Max disk throughput (MB/s) on the drive being compressed from OTHER processes (own I/O excluded).</summary>
    public int DriveThresholdMBps { get; set; } = 50;
    public ScheduleMode ScheduleMode { get; set; } = ScheduleMode.Daily;
    public string DailyTime { get; set; } = "03:00";
    public int IntervalHours { get; set; } = 6;
    public bool WatchSteamUpdates { get; set; } = true;
    /// <summary>
    /// Compress workshop items. Off by default, and there is no checkbox: set it in settings.json.
    /// While it is off, a workshop change queues nothing and workshop folders are not walked.
    /// </summary>
    public bool CompressWorkshop { get; set; }
    public int MinFileSizeKB { get; set; } = 4;
    public bool TreatFullscreenAsGame { get; set; } = true;
    /// <summary>Install newer GitHub releases automatically (on by default).</summary>
    public bool AutoInstallUpdates { get; set; } = true;
    /// <summary>Canonical Start Menu shortcut (on by default).</summary>
    public bool StartMenuShortcut { get; set; } = true;
    /// <summary>
    /// Start with Windows (HKCU Run). Null means the file has no key (every build through v2026.11.28.03):
    /// do not add or remove the Run entry; keep whatever is already there. Explicit true or false is honored.
    /// Omitted when null so existing files stay unchanged until the user toggles the checkbox or a fresh install writes it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? StartWithWindows { get; set; }
    public List<string> CustomFolders { get; set; } = new();
    /// <summary>Drive letters never touched. Empty by default; add drives manually in Settings.</summary>
    public List<string> ExcludedDrives { get; set; } = new();
    /// <summary>
    /// Stable keys of games and custom folders that must not be compressed (Steam: libraryPath|appid;
    /// custom folder: the folder path). Missing or null in older files means none.
    /// </summary>
    public List<string> ExcludedGames { get; set; } = new();

    public static AppSettings Load(Action<string>? log)
    {
        var s = AtomicJson.Load(AppPaths.Settings, () => new AppSettings(), log);
        // An explicit null in the file would otherwise surface as a NullReferenceException later.
        s.DailyTime ??= "03:00";
        s.CustomFolders ??= new();
        s.ExcludedDrives ??= new();
        s.ExcludedGames = NormalizeKeys(s.ExcludedGames);
        return s;
    }

    public void Save() => AtomicJson.Save(AppPaths.Settings, this);

    /// <summary>
    /// Genuine first install: no settings.json or state.json (or their .bak files) from a previous run.
    /// That's the only case where Start with Windows defaults to on.
    /// </summary>
    public static bool IsFreshInstall() => IsFreshInstall(AppPaths.Settings, AppPaths.State);

    /// <summary>Same rule, with explicit paths so tests don't touch the real app data folder.</summary>
    internal static bool IsFreshInstall(string settingsPath, string statePath) =>
        !ExistsOrBackup(settingsPath) && !ExistsOrBackup(statePath);

    private static bool ExistsOrBackup(string path) => File.Exists(path) || File.Exists(path + ".bak");

    /// <summary>What to do with the HKCU Run entry given a first-install flag and the saved setting (null = key missing).</summary>
    internal enum AutoStartAction { Enable, Disable, RepairPathOnly }

    /// <summary>
    /// Fresh install → enable. Explicit saved true/false → match it. Missing key on an existing install →
    /// leave the Run entry as-is and only rewrite the path if it's already on.
    /// </summary>
    internal static AutoStartAction DecideAutoStart(bool freshInstall, bool? saved) =>
        freshInstall || saved == true ? AutoStartAction.Enable
        : saved == false ? AutoStartAction.Disable
        : AutoStartAction.RepairPathOnly;

    /// <summary>Configured daily start time; 03:00 if <see cref="DailyTime"/> can't be parsed.</summary>
    public TimeSpan DailyTimeOfDay() => TimeSpan.TryParse(DailyTime, out var tod) ? tod : TimeSpan.FromHours(3);

    public bool IsExcluded(string path)
    {
        if (path.Length < 2 || path[1] != ':') return false;
        string drive = char.ToUpperInvariant(path[0]) + ":";
        return ExcludedDrives.Any(x => x.Trim().TrimEnd('\\').Equals(drive, StringComparison.OrdinalIgnoreCase));
    }

    public bool IsGameExcluded(string key) =>
        !string.IsNullOrEmpty(key) && ExcludedGames.Any(x => x.Equals(key, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// A Steam exclusion key is "libraryPath|appid" (appid is digits). Custom-folder keys are paths and do not match.
    /// </summary>
    internal static bool IsSteamExclusionKey(string key)
    {
        int i = key.LastIndexOf('|');
        if (i <= 0 || i == key.Length - 1) return false;
        for (int n = i + 1; n < key.Length; n++)
            if (!char.IsAsciiDigit(key[n])) return false;
        return true;
    }

    internal static string? SteamKeyLibraryPath(string key)
    {
        if (!IsSteamExclusionKey(key)) return null;
        return key[..key.LastIndexOf('|')];
    }

    internal static List<string> NormalizeKeys(List<string>? keys)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (keys == null) return list;
        foreach (var raw in keys)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string k = raw.Trim();
            if (seen.Add(k)) list.Add(k);
        }
        return list;
    }

    /// <summary>
    /// Saved exclusion keys that should be dropped: an uninstalled Steam game (its library was catalogued and
    /// the ACF is gone) or a custom folder that no longer exists. Steam keys are kept when Steam itself was
    /// not found, or when that library could not be catalogued (for example a drive that is offline).
    /// </summary>
    internal static List<string> KeysToPrune(
        IEnumerable<string> saved,
        IReadOnlySet<string> keepKeys,
        IReadOnlySet<string> cataloguedSteamLibraries,
        bool steamFound)
    {
        var remove = new List<string>();
        foreach (var key in saved)
        {
            if (keepKeys.Contains(key)) continue;
            if (IsSteamExclusionKey(key))
            {
                if (!steamFound) continue;
                string? lib = SteamKeyLibraryPath(key);
                if (lib == null || !cataloguedSteamLibraries.Contains(lib)) continue;
            }
            remove.Add(key);
        }
        return remove;
    }
}

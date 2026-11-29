using System.Text;
using Microsoft.Win32;

namespace SteamLZXTray;

internal enum LibraryKind { Steam, Custom }

/// <summary>A unit of work: one Steam game folder or one top-level subfolder of a custom folder.</summary>
internal sealed class WorkUnit
{
    public string Key = "";          // stable key used for resume + logs
    public string DisplayName = "";
    public string Root = "";         // directory to walk
    public bool Recursive = true;    // false for the loose-files unit of a custom folder
    public LibraryInfo Library = null!;
    public AcfInfo? Acf;
}

internal sealed class LibraryInfo
{
    public LibraryKind Kind;
    public string Path = "";          // library root (Steam) or custom folder
    public string WalkRoot = "";      // steamapps\common or the custom folder itself
    public string SteamAppsDir = "";
    public string VolumeRoot = "";
    public string FileSystem = "";
    public bool Supported;
    public string Status = "";
    public int UnitCount;
    public int CompletedCount;
    /// <summary>Units in this library that are on the exclusions list (not included in UnitCount).</summary>
    public int ExcludedCount;
}

/// <summary>Finds Steam libraries and custom folders, checks their volumes, and builds the ordered work units.</summary>
internal static class LibraryDiscovery
{
    private const uint DRIVE_REMOTE = 4;

    public static string? FindSteamPath()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            if (k?.GetValue("SteamPath") is string p && Directory.Exists(p)) return Path.GetFullPath(p);
        }
        catch { }
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam");
            if (k?.GetValue("InstallPath") is string p && Directory.Exists(p)) return Path.GetFullPath(p);
        }
        catch { }
        return null;
    }

    public static List<LibraryInfo> Discover(AppSettings settings)
    {
        var result = new List<LibraryInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? steam = FindSteamPath();
        if (steam == null) Log.Write("Steam install not found in registry.");
        else
        {
            var paths = new List<string> { steam };
            string vdf = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
            try
            {
                if (File.Exists(vdf))
                {
                    var root = VdfNode.Parse(File.ReadAllText(vdf));
                    var lf = root.Node("libraryfolders") ?? root.Node("LibraryFolders");
                    if (lf != null)
                        foreach (var kv in lf.Ordered)
                        {
                            if (!int.TryParse(kv.Key, out _)) continue;
                            string? p = kv.Value.Value ?? kv.Value.Str("path"); // old format: "1" "D:\\Lib"
                            if (!string.IsNullOrWhiteSpace(p)) paths.Add(p);
                        }
                }
                else Log.Write($"libraryfolders.vdf not found at {vdf}");
            }
            catch (Exception ex) { Log.Write($"Failed to parse {vdf}: {ex.Message}"); }

            foreach (var raw in paths)
            {
                string p;
                try { p = Path.GetFullPath(raw).TrimEnd('\\'); } catch { continue; }
                if (!seen.Add(p)) continue;
                var lib = new LibraryInfo
                {
                    Kind = LibraryKind.Steam,
                    Path = p,
                    SteamAppsDir = Path.Combine(p, "steamapps"),
                    WalkRoot = Path.Combine(p, "steamapps", "common"),
                };
                CheckVolume(lib, settings);
                result.Add(lib);
            }
        }

        foreach (var raw in settings.CustomFolders)
        {
            string p;
            try { p = Path.GetFullPath(raw).TrimEnd('\\'); } catch { continue; }
            if (!seen.Add(p)) continue;
            var lib = new LibraryInfo { Kind = LibraryKind.Custom, Path = p, WalkRoot = p };
            CheckVolume(lib, settings);
            result.Add(lib);
        }
        return result;
    }

    private static void CheckVolume(LibraryInfo lib, AppSettings settings)
    {
        lib.Supported = false;
        if (!Directory.Exists(lib.WalkRoot)) { lib.Status = "Folder not found"; return; }
        if (settings.IsExcluded(lib.WalkRoot)) { lib.Status = "Excluded drive (settings)"; return; }
        string? vol = Native.VolumeRoot(lib.WalkRoot);
        if (vol == null) { lib.Status = "Cannot resolve volume"; return; }
        lib.VolumeRoot = vol;
        if (settings.IsExcluded(vol)) { lib.Status = "Excluded drive (settings)"; return; }
        var fsName = new StringBuilder(64);
        if (!Native.GetVolumeInformationW(vol, null, 0, out _, out _, out uint flags, fsName, fsName.Capacity))
        { lib.Status = "GetVolumeInformation failed"; return; }
        lib.FileSystem = fsName.ToString();
        if ((flags & Native.FILE_READ_ONLY_VOLUME) != 0) { lib.Status = "Read-only volume"; return; }
        if (!lib.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
        { lib.Status = $"Unsupported FS ({lib.FileSystem}) - WOF needs NTFS"; return; }
        if ((flags & Native.FILE_FILE_COMPRESSION) == 0) { lib.Status = "Volume reports no compression support"; return; }
        if (Native.GetDriveTypeW(vol) == DRIVE_REMOTE) { lib.Status = "Network drive (not supported)"; return; }
        lib.Supported = true;
        lib.Status = "OK";
    }

    /// <summary>Build ordered work units for all supported libraries.</summary>
    public static List<WorkUnit> BuildUnits(List<LibraryInfo> libs)
    {
        var units = new List<WorkUnit>();
        foreach (var lib in libs)
        {
            if (!lib.Supported) { lib.UnitCount = 0; continue; }
            var libUnits = new List<WorkUnit>();
            if (lib.Kind == LibraryKind.Steam)
            {
                IEnumerable<string> manifests;
                try { manifests = Directory.EnumerateFiles(lib.SteamAppsDir, "appmanifest_*.acf").ToList(); }
                catch (Exception ex) { Log.Write($"Cannot list manifests in {lib.SteamAppsDir}: {ex.Message}"); manifests = Array.Empty<string>(); }
                var acfs = manifests.Select(AcfInfo.Read).Where(a => a != null).Select(a => a!)
                    .OrderBy(a => long.TryParse(a.AppId, out var n) ? n : long.MaxValue).ThenBy(a => a.AppId, StringComparer.Ordinal);
                foreach (var a in acfs)
                {
                    string dir = Path.Combine(lib.WalkRoot, a.InstallDir);
                    if (!Directory.Exists(dir)) continue;
                    libUnits.Add(new WorkUnit
                    {
                        Key = SteamKey(lib.Path, a.AppId),
                        DisplayName = string.IsNullOrEmpty(a.Name) ? a.InstallDir : a.Name,
                        Root = dir,
                        Library = lib,
                        Acf = a,
                    });
                }
            }
            else
            {
                List<string> subs;
                try { subs = Directory.EnumerateDirectories(lib.WalkRoot).OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList(); }
                catch (Exception ex) { Log.Write($"Cannot list {lib.WalkRoot}: {ex.Message}"); subs = new(); }
                libUnits.Add(new WorkUnit { Key = lib.WalkRoot + @"\.", DisplayName = "(loose files)", Root = lib.WalkRoot, Recursive = false, Library = lib });
                foreach (var s in subs)
                {
                    try
                    {
                        var attrs = File.GetAttributes(s);
                        if ((attrs & FileAttributes.ReparsePoint) != 0) continue; // don't follow junctions/symlinks
                    }
                    catch { continue; }
                    libUnits.Add(new WorkUnit { Key = s, DisplayName = Path.GetFileName(s), Root = s, Library = lib });
                }
            }
            lib.UnitCount = libUnits.Count;
            units.AddRange(libUnits);
        }
        return units;
    }

    public static string SteamKey(string libPath, string appId) => libPath + "|" + appId;

    public static bool IsUnitExcluded(AppSettings settings, WorkUnit u) =>
        settings.IsGameExcluded(u.Key)
        || (u.Library.Kind == LibraryKind.Custom && settings.IsGameExcluded(u.Library.Path));

    /// <summary>
    /// Subtract excluded units from <see cref="LibraryInfo.UnitCount"/> and record how many were excluded.
    /// Call after <see cref="BuildUnits"/>.
    /// </summary>
    public static void ApplyExclusionCounts(List<LibraryInfo> libs, List<WorkUnit> units, AppSettings settings)
    {
        foreach (var lib in libs)
        {
            var mine = units.Where(u => u.Library == lib).ToList();
            int excluded = mine.Count(u => IsUnitExcluded(settings, u));
            lib.ExcludedCount = excluded;
            lib.UnitCount = mine.Count - excluded;
        }
    }

    /// <summary>Steam library paths whose appmanifests were successfully listed (even if the list is empty).</summary>
    public static HashSet<string> CataloguedSteamLibraryPaths(List<LibraryInfo> libs)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var lib in libs.Where(l => l.Kind == LibraryKind.Steam))
        {
            if (!Directory.Exists(lib.SteamAppsDir)) continue;
            try
            {
                Directory.EnumerateFiles(lib.SteamAppsDir, "appmanifest_*.acf").ToList();
                set.Add(lib.Path);
            }
            catch { }
        }
        return set;
    }

    /// <summary>
    /// Keys to keep when pruning exclusions: every Steam game that still has an ACF (any StateFlags) in a
    /// catalogued library, plus custom folders whose path still exists.
    /// </summary>
    public static HashSet<string> ExclusionKeepKeys(List<LibraryInfo> libs, AppSettings settings)
    {
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var lib in libs.Where(l => l.Kind == LibraryKind.Steam && Directory.Exists(l.SteamAppsDir)))
        {
            List<string> manifests;
            try { manifests = Directory.EnumerateFiles(lib.SteamAppsDir, "appmanifest_*.acf").ToList(); }
            catch { continue; }
            foreach (var path in manifests)
            {
                var a = AcfInfo.Read(path);
                if (a != null) keep.Add(SteamKey(lib.Path, a.AppId));
            }
        }
        foreach (var raw in settings.CustomFolders)
        {
            try
            {
                string p = Path.GetFullPath(raw).TrimEnd('\\');
                if (Directory.Exists(p)) keep.Add(p);
            }
            catch { }
        }
        return keep;
    }

    /// <summary>
    /// Currently installed items that can be shown on the Exclusion list tab: Steam games with an ACF present,
    /// StateFlags fully installed, and install folder on disk; plus custom folders that still exist.
    /// Includes games on unsupported or excluded-drive libraries so they can still be excluded (and aren't pruned).
    /// </summary>
    public static List<ExcludableItem> ListInstalledExcludable(List<LibraryInfo> libs, AppSettings settings)
    {
        var items = new List<ExcludableItem>();
        foreach (var lib in libs.Where(l => l.Kind == LibraryKind.Steam && Directory.Exists(l.SteamAppsDir)))
        {
            List<string> manifests;
            try { manifests = Directory.EnumerateFiles(lib.SteamAppsDir, "appmanifest_*.acf").ToList(); }
            catch (Exception ex) { Log.Write($"Cannot list manifests in {lib.SteamAppsDir}: {ex.Message}"); continue; }
            foreach (var path in manifests)
            {
                var a = AcfInfo.Read(path);
                if (a == null || a.StateFlags != SteamGameState.FullyInstalled) continue;
                string dir = Path.Combine(lib.WalkRoot, a.InstallDir);
                if (!Directory.Exists(dir)) continue;
                string name = string.IsNullOrEmpty(a.Name) ? a.InstallDir : a.Name;
                items.Add(new ExcludableItem
                {
                    Key = SteamKey(lib.Path, a.AppId),
                    DisplayName = $"{name} ({a.AppId})",
                    Root = dir,
                    VolumeRoot = lib.VolumeRoot,
                    LibraryPath = lib.Path,
                });
            }
        }
        foreach (var raw in settings.CustomFolders)
        {
            string p;
            try { p = Path.GetFullPath(raw).TrimEnd('\\'); }
            catch { continue; }
            if (!Directory.Exists(p)) continue;
            items.Add(new ExcludableItem
            {
                Key = p,
                DisplayName = "Custom folder: " + p,
                Root = p,
                VolumeRoot = Native.VolumeRoot(p) ?? "",
                LibraryPath = p,
            });
        }
        items.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.DisplayName, b.DisplayName));
        return items;
    }

    /// <summary>Every readable appmanifest in supported Steam libraries, including games not fully installed.</summary>
    public static List<(string Key, AcfInfo Acf)> ReadSupportedSteamAcfs(List<LibraryInfo> libs)
    {
        var list = new List<(string, AcfInfo)>();
        foreach (var lib in libs.Where(l => l.Kind == LibraryKind.Steam && l.Supported && Directory.Exists(l.SteamAppsDir)))
        {
            List<string> manifests;
            try { manifests = Directory.EnumerateFiles(lib.SteamAppsDir, "appmanifest_*.acf").ToList(); }
            catch (Exception ex) { Log.Write($"Cannot list manifests in {lib.SteamAppsDir}: {ex.Message}"); continue; }
            foreach (var path in manifests)
            {
                var a = AcfInfo.Read(path);
                if (a != null) list.Add((SteamKey(lib.Path, a.AppId), a));
            }
        }
        return list;
    }
}

/// <summary>An installed Steam game or existing custom folder that can be excluded.</summary>
internal sealed class ExcludableItem
{
    public string Key = "";
    public string DisplayName = "";
    public string Root = "";
    public string VolumeRoot = "";
    public string LibraryPath = "";
    public bool Excluded;
    /// <summary>Checked and waiting for (or mid) decompression; Exclusion list row is red.</summary>
    public bool Pending;
    /// <summary>Decompress job finished; Exclusion list row is green.</summary>
    public bool Complete;
    public override string ToString() => DisplayName;
}

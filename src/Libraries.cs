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
    /// <summary>Every directory in this walk (install folder, workshop, shared depot). Empty means <see cref="Root"/> only.</summary>
    public List<string> Roots = new();
    /// <summary>Workshop content folders inside <see cref="Roots"/>. Skipped while Steam is still downloading them.</summary>
    public List<string> WorkshopRoots = new();
    /// <summary>Every app that shares this walk, canonical first. Empty for custom folders and sourcemods.</summary>
    public List<AcfInfo> Apps = new();
    /// <summary>library|appid for <see cref="Apps"/>, same order.</summary>
    public List<string> AppKeys = new();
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
                string steamApps = Path.Combine(p, "steamapps");
                string common = Path.Combine(steamApps, "common");
                var lib = new LibraryInfo
                {
                    Kind = LibraryKind.Steam,
                    Path = p,
                    SteamAppsDir = steamApps,
                    // Volume check follows an existing content folder. A soundtrack-only library has music\ but no common\.
                    WalkRoot = Directory.Exists(common) ? common : steamApps,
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

    /// <summary>Folders whose foreground processes should pause compression. Not downloading, temp, or shadercache.</summary>
    public static IEnumerable<string> MonitorRoots(LibraryInfo lib)
    {
        if (lib.Kind != LibraryKind.Steam)
        {
            if (!string.IsNullOrEmpty(lib.WalkRoot)) yield return lib.WalkRoot;
            yield break;
        }
        foreach (var name in new[] { "common", "music", "sourcemods" })
        {
            string p = Path.Combine(lib.SteamAppsDir, name);
            if (Directory.Exists(p)) yield return p;
        }
        string workshop = Path.Combine(lib.SteamAppsDir, "workshop", "content");
        if (Directory.Exists(workshop)) yield return workshop;
    }

    /// <summary>One walk per shared install, plus each sourcemod. Reads manifests and folder names only.</summary>
    public static List<InstallLayout.Walk> WalksFor(LibraryInfo lib)
    {
        var walks = new List<InstallLayout.Walk>();
        if (lib.Kind != LibraryKind.Steam || !Directory.Exists(lib.SteamAppsDir)) return walks;
        var apps = InstallLayout.DiscoverApps(lib.Path, lib.SteamAppsDir, ReadAcfs(lib), Directory.Exists);
        walks.AddRange(InstallLayout.Walks(apps));
        foreach (var dir in InstallLayout.SourceModFolders(lib.SteamAppsDir))
        {
            if (IsReparse(dir)) continue;
            walks.Add(new InstallLayout.Walk
            {
                Key = dir,
                DisplayName = Path.GetFileName(dir),
                PrimaryRoot = dir,
                Roots = new List<string> { dir },
            });
        }
        return walks;
    }

    public static WorkUnit ToUnit(LibraryInfo lib, InstallLayout.Walk w) => new()
    {
        Key = w.Key,
        DisplayName = string.IsNullOrEmpty(w.DisplayName) ? Path.GetFileName(w.PrimaryRoot) : w.DisplayName,
        Root = w.PrimaryRoot,
        Roots = w.Roots.ToList(),
        WorkshopRoots = w.WorkshopRoots.ToList(),
        Apps = w.Apps.ToList(),
        AppKeys = w.AppKeys.ToList(),
        Acf = w.Apps.Count > 0 ? w.Apps[0] : null,
        Library = lib,
    };

    private static List<AcfInfo> ReadAcfs(LibraryInfo lib)
    {
        List<string> manifests;
        try { manifests = Directory.EnumerateFiles(lib.SteamAppsDir, "appmanifest_*.acf").ToList(); }
        catch (Exception ex) { Log.Write($"Cannot list manifests in {lib.SteamAppsDir}: {ex.Message}"); return new(); }
        return manifests.Select(AcfInfo.Read).Where(a => a != null).Select(a => a!).ToList();
    }

    private static bool IsReparse(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch { return true; }
    }

    /// <summary>Build ordered work units for all supported libraries. One unit per shared folder, not per app id.</summary>
    public static List<WorkUnit> BuildUnits(List<LibraryInfo> libs)
    {
        var units = new List<WorkUnit>();
        foreach (var lib in libs)
        {
            if (!lib.Supported) { lib.UnitCount = 0; continue; }
            var libUnits = new List<WorkUnit>();
            if (lib.Kind == LibraryKind.Steam)
            {
                foreach (var w in WalksFor(lib))
                    libUnits.Add(ToUnit(lib, w));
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

    public static bool IsUnitExcluded(AppSettings settings, WorkUnit u)
    {
        if (u.AppKeys.Count > 0) return u.AppKeys.Any(settings.IsGameExcluded);
        return settings.IsGameExcluded(u.Key)
            || (u.Library.Kind == LibraryKind.Custom && settings.IsGameExcluded(u.Library.Path));
    }

    /// <summary>
    /// Subtract excluded units from <see cref="LibraryInfo.UnitCount"/> and record how many were excluded.
    /// Call after <see cref="BuildUnits"/>.
    /// </summary>
    public static void ApplyExclusionCounts(List<LibraryInfo> libs, List<WorkUnit> units, AppSettings settings)
    {
        foreach (var lib in libs)
        {
            var mine = units.Where(u => u.Library == lib).ToList();
            // One walk is one game in the status counts, even when several app ids share the folder.
            var counts = InstallStats.Counts(mine.Select(u => new InstallStats.UnitCount(IsUnitExcluded(settings, u), false)));
            lib.ExcludedCount = counts.Excluded;
            lib.UnitCount = counts.Total;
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
            foreach (var dir in InstallLayout.SourceModFolders(lib.SteamAppsDir))
                if (!IsReparse(dir)) keep.Add(dir);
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

    public static List<InstallLayout.AppInstall> AllApps(IEnumerable<LibraryInfo> libs)
    {
        var apps = new List<InstallLayout.AppInstall>();
        foreach (var lib in libs.Where(l => l.Kind == LibraryKind.Steam && Directory.Exists(l.SteamAppsDir)))
            apps.AddRange(InstallLayout.DiscoverApps(lib.Path, lib.SteamAppsDir, ReadAcfs(lib), Directory.Exists));
        return apps;
    }

    /// <summary>
    /// Currently installed items that can be shown on the Exclusion list tab: Steam games with an ACF present,
    /// a counted install (flags-only fully installed, or a live update that still has its files), and an
    /// install or workshop folder on disk; plus sourcemods and custom folders that still exist.
    /// Includes games on unsupported or excluded-drive libraries so they can still be excluded (and aren't pruned).
    /// </summary>
    public static List<ExcludableItem> ListInstalledExcludable(List<LibraryInfo> libs, AppSettings settings)
    {
        var items = new List<ExcludableItem>();
        foreach (var lib in libs.Where(l => l.Kind == LibraryKind.Steam && Directory.Exists(l.SteamAppsDir)))
        {
            foreach (var app in InstallLayout.DiscoverApps(lib.Path, lib.SteamAppsDir, ReadAcfs(lib), Directory.Exists))
            {
                string name = string.IsNullOrEmpty(app.Acf.Name) ? app.Acf.InstallDir : app.Acf.Name;
                items.Add(new ExcludableItem
                {
                    Key = app.Key,
                    DisplayName = $"{name} ({app.Acf.AppId})",
                    Root = app.InstallRoot ?? app.WorkshopRoot ?? "",
                    VolumeRoot = lib.VolumeRoot,
                    LibraryPath = lib.Path,
                });
            }
            foreach (var dir in InstallLayout.SourceModFolders(lib.SteamAppsDir))
            {
                if (IsReparse(dir)) continue;
                items.Add(new ExcludableItem
                {
                    Key = dir,
                    DisplayName = "Source mod: " + Path.GetFileName(dir),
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

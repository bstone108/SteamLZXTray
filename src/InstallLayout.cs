namespace SteamLZXTray;

/// <summary>
/// Where Steam puts installed files, and which apps are one piece of work because they share a folder.
/// Callers pass the directories that exist. No registry or volume checks.
/// </summary>
internal static class InstallLayout
{
    /// <summary>
    /// steamapps children that are not installed content.
    /// downloading and temp are files Steam is writing right now.
    /// shadercache is a GPU cache Steam's shader precaching rewrites in the background: it is not a depot,
    /// compressing it races that writer, and Steam replaces the files, so the savings would not stick.
    /// depotcache and librarycache are Steam's own manifests and library images, not game files.
    /// </summary>
    public static bool IsLeftAlone(string steamAppsChildName)
    {
        return steamAppsChildName.Equals("downloading", StringComparison.OrdinalIgnoreCase)
            || steamAppsChildName.Equals("temp", StringComparison.OrdinalIgnoreCase)
            || steamAppsChildName.Equals("shadercache", StringComparison.OrdinalIgnoreCase)
            || steamAppsChildName.Equals("depotcache", StringComparison.OrdinalIgnoreCase)
            || steamAppsChildName.Equals("librarycache", StringComparison.OrdinalIgnoreCase);
    }

    internal sealed class AppInstall
    {
        public AcfInfo Acf = null!;
        public string Key = "";
        /// <summary>steamapps\common\&lt;installdir&gt; when that folder exists, otherwise steamapps\music\&lt;installdir&gt;.</summary>
        public string? InstallRoot;
        /// <summary>steamapps\workshop\content\&lt;appid&gt; when that folder exists.</summary>
        public string? WorkshopRoot;
        public List<string> Roots = new();
        /// <summary>Key of the lowest app id in the shared-content group. Savings and the single walk use this.</summary>
        public string GroupKey = "";
    }

    internal sealed class Walk
    {
        public string Key = "";
        public string DisplayName = "";
        public string PrimaryRoot = "";
        public List<AcfInfo> Apps = new();
        public List<string> AppKeys = new();
        /// <summary>Unique directories to walk once (install, workshop, shared depot).</summary>
        public List<string> Roots = new();
        public List<string> WorkshopRoots = new();
    }

    public static string Norm(string path)
    {
        try { path = Path.GetFullPath(path); } catch { /* keep the caller's path */ }
        return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    public static string? ResolveInstallRoot(string steamApps, string installDir, Func<string, bool> directoryExists)
    {
        if (string.IsNullOrEmpty(installDir)) return null;
        string common = Norm(Path.Combine(steamApps, "common", installDir));
        if (directoryExists(common)) return common;
        string music = Norm(Path.Combine(steamApps, "music", installDir));
        if (directoryExists(music)) return music;
        return null;
    }

    public static string WorkshopContent(string steamApps, string appId) =>
        Norm(Path.Combine(steamApps, "workshop", "content", appId));

    /// <summary>Counted apps that have an install folder and/or workshop content. Apps that share a path are one group. A live update stays counted.</summary>
    public static List<AppInstall> DiscoverApps(
        string libraryPath, string steamApps, IEnumerable<AcfInfo> acfs, Func<string, bool> directoryExists)
    {
        var apps = new List<AppInstall>();
        foreach (var a in acfs)
        {
            // Flags-only install, plus a live update that still has its files (Halo is StateFlags 1042).
            // Stale StagingSize / TargetBuildID / Bytes* do not drop the app.
            if (a == null || !SteamGameState.IsCounted(a)) continue;
            if (string.IsNullOrEmpty(a.AppId)) continue;
            string? install = ResolveInstallRoot(steamApps, a.InstallDir, directoryExists);
            string? workshop = null;
            if (!string.IsNullOrEmpty(a.AppId))
            {
                string w = WorkshopContent(steamApps, a.AppId);
                if (directoryExists(w)) workshop = w;
            }
            if (install == null && workshop == null) continue;
            var roots = new List<string>();
            if (install != null) roots.Add(install);
            if (workshop != null) roots.Add(workshop);
            apps.Add(new AppInstall
            {
                Acf = a,
                Key = libraryPath + "|" + a.AppId,
                InstallRoot = install,
                WorkshopRoot = workshop,
                Roots = roots,
            });
        }
        LinkShared(apps);
        return apps;
    }

    /// <summary>Group apps whose content paths intersect (install folder, workshop content, or any other shared depot folder).</summary>
    public static void LinkShared(IList<AppInstall> apps)
    {
        var parent = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in apps)
        {
            a.Roots = a.Roots.Select(Norm).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (a.InstallRoot != null) a.InstallRoot = Norm(a.InstallRoot);
            if (a.WorkshopRoot != null) a.WorkshopRoot = Norm(a.WorkshopRoot);
            parent[a.Key] = a.Key;
        }
        string Find(string k)
        {
            while (!parent[k].Equals(k, StringComparison.OrdinalIgnoreCase))
            {
                parent[k] = parent[parent[k]];
                k = parent[k];
            }
            return k;
        }
        void Union(string a, string b)
        {
            a = Find(a); b = Find(b);
            if (!a.Equals(b, StringComparison.OrdinalIgnoreCase)) parent[b] = a;
        }
        var owner = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in apps)
        {
            foreach (var root in a.Roots)
            {
                if (owner.TryGetValue(root, out var other)) Union(a.Key, other);
                else owner[root] = a.Key;
            }
        }
        foreach (var g in apps.GroupBy(a => Find(a.Key), StringComparer.OrdinalIgnoreCase))
        {
            var canon = g.OrderBy(a => AppNum(a.Acf?.AppId)).ThenBy(a => a.Acf?.AppId ?? "", StringComparer.Ordinal).First();
            foreach (var a in g) a.GroupKey = canon.Key;
        }
    }

    /// <summary>One walk per shared group. Roots are unique. The key is the group's canonical app.</summary>
    public static List<Walk> Walks(IEnumerable<AppInstall> apps)
    {
        var list = new List<Walk>();
        foreach (var g in apps.Where(a => !string.IsNullOrEmpty(a.GroupKey))
                     .GroupBy(a => a.GroupKey, StringComparer.OrdinalIgnoreCase))
        {
            var members = g.OrderBy(a => AppNum(a.Acf?.AppId)).ThenBy(a => a.Acf?.AppId ?? "", StringComparer.Ordinal).ToList();
            var canon = members[0];
            var roots = new List<string>();
            var workshop = new List<string>();
            foreach (var a in members)
            {
                foreach (var r in a.Roots)
                {
                    if (roots.Any(x => x.Equals(r, StringComparison.OrdinalIgnoreCase))) continue;
                    roots.Add(r);
                }
                if (a.WorkshopRoot != null && !workshop.Any(x => x.Equals(a.WorkshopRoot, StringComparison.OrdinalIgnoreCase)))
                    workshop.Add(a.WorkshopRoot);
            }
            string name = canon.Acf == null ? "" : string.IsNullOrEmpty(canon.Acf.Name) ? canon.Acf.InstallDir : canon.Acf.Name;
            list.Add(new Walk
            {
                Key = canon.Key,
                DisplayName = name,
                PrimaryRoot = canon.InstallRoot ?? roots.FirstOrDefault() ?? "",
                Apps = members.Select(m => m.Acf).ToList(),
                AppKeys = members.Select(m => m.Key).ToList(),
                Roots = roots,
                WorkshopRoots = workshop,
            });
        }
        return list;
    }

    public static string CanonicalKey(IReadOnlyList<AppInstall> apps, string key)
    {
        var app = apps.FirstOrDefault(a => a.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        return app == null || string.IsNullOrEmpty(app.GroupKey) ? key : app.GroupKey;
    }

    public static List<string> GroupKeys(IReadOnlyList<AppInstall> apps, string key)
    {
        var app = apps.FirstOrDefault(a => a.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (app == null || string.IsNullOrEmpty(app.GroupKey)) return new List<string> { key };
        return apps.Where(a => a.GroupKey.Equals(app.GroupKey, StringComparison.OrdinalIgnoreCase)).Select(a => a.Key).ToList();
    }

    /// <summary>One canonical key per group, so a shared folder is not queued once per app.</summary>
    public static List<string> CollapseToGroups(IReadOnlyList<AppInstall> apps, IEnumerable<string> keys)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (var k in keys)
        {
            if (string.IsNullOrWhiteSpace(k)) continue;
            string c = CanonicalKey(apps, k);
            if (seen.Add(c)) list.Add(c);
        }
        return list;
    }

    public static List<string> SourceModFolders(string steamApps, Func<string, IEnumerable<string>>? listDirs = null)
    {
        listDirs ??= static d => Directory.Exists(d) ? Directory.EnumerateDirectories(d) : Array.Empty<string>();
        string root = Path.Combine(steamApps, "sourcemods");
        var list = new List<string>();
        try
        {
            foreach (var d in listDirs(root)) list.Add(Norm(d));
        }
        catch { /* unreadable sourcemods folder: nothing to add */ }
        list.Sort(StringComparer.OrdinalIgnoreCase);
        return list;
    }

    public static string? AppIdFromWorkshopFile(string path)
    {
        string name = Path.GetFileNameWithoutExtension(path);
        const string prefix = "appworkshop_";
        if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        string id = name[prefix.Length..];
        if (id.Length == 0) return null;
        for (int i = 0; i < id.Length; i++)
            if (!char.IsAsciiDigit(id[i])) return null;
        return id;
    }

    public static string ReadWorkshopFingerprint(string? manifestPath, string appId)
    {
        if (string.IsNullOrEmpty(manifestPath) || string.IsNullOrEmpty(appId)) return "";
        string? dir = Path.GetDirectoryName(manifestPath);
        if (string.IsNullOrEmpty(dir)) return "";
        try
        {
            string path = Path.Combine(dir, "workshop", "appworkshop_" + appId + ".acf");
            if (!File.Exists(path)) return "";
            return WorkshopFingerprint(File.ReadAllText(path));
        }
        catch { return ""; }
    }

    /// <summary>
    /// Stable token for appworkshop_*.acf. <see cref="SteamGameState.WorkshopBusy"/> while Steam is still downloading it.
    /// Empty when there is no workshop manifest. Does not read the content files.
    /// </summary>
    public static string WorkshopFingerprint(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        VdfNode root;
        try { root = VdfNode.Parse(text); }
        catch { return ""; }
        var app = root.Node("AppWorkshop") ?? root;
        if (NeedsWork(app.Str("NeedsUpdate")) || NeedsWork(app.Str("NeedsDownload")))
            return SteamGameState.WorkshopBusy;
        var sb = new System.Text.StringBuilder();
        sb.Append(app.Str("TimeLastUpdated") ?? "0").Append('|').Append(app.Str("SizeOnDisk") ?? "0");
        var items = app.Node("WorkshopItemsInstalled");
        if (items != null)
        {
            foreach (var kv in items.Ordered.OrderBy(k => k.Key, StringComparer.Ordinal))
                sb.Append('|').Append(kv.Key).Append(':').Append(kv.Value.Str("size") ?? "").Append(':').Append(kv.Value.Str("timeupdated") ?? "");
        }
        return sb.ToString();
    }

    private static bool NeedsWork(string? value) =>
        !string.IsNullOrEmpty(value) && value != "0";

    private static long AppNum(string? appId) => long.TryParse(appId, out var n) ? n : long.MaxValue;

    internal sealed class ExclusionRow
    {
        public string Key = "";
        public bool Excluded, Pending, Complete;
    }

    /// <summary>Tick or untick every app that shares content with <paramref name="key"/>. Returns those keys.</summary>
    public static List<string> ToggleExclusion(IReadOnlyList<AppInstall> apps, IList<ExclusionRow> rows, string key, bool exclude)
    {
        var keys = GroupKeys(apps, key);
        var set = new HashSet<string>(keys, StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            if (!set.Contains(row.Key)) continue;
            if (exclude) { row.Excluded = true; row.Pending = true; row.Complete = false; }
            else { row.Excluded = false; row.Pending = false; row.Complete = false; }
        }
        return keys;
    }

    /// <summary>
    /// If any app in a shared group is excluded, the rest match it (same pending or complete flag).
    /// Pending wins over complete. Returns true when a row changed.
    /// </summary>
    public static bool AlignExclusion(IReadOnlyList<AppInstall> apps, IList<ExclusionRow> rows)
    {
        bool changed = false;
        foreach (var g in apps.GroupBy(a => a.GroupKey, StringComparer.OrdinalIgnoreCase))
        {
            var keys = new HashSet<string>(g.Select(a => a.Key), StringComparer.OrdinalIgnoreCase);
            var groupRows = rows.Where(r => keys.Contains(r.Key)).ToList();
            if (groupRows.Count == 0 || !groupRows.Any(r => r.Excluded)) continue;
            bool pending = groupRows.Any(r => r.Pending);
            bool complete = !pending && groupRows.Any(r => r.Complete);
            bool pend = pending || !complete;
            foreach (var r in groupRows)
            {
                if (!r.Excluded || r.Pending != pend || r.Complete != complete) changed = true;
                r.Excluded = true;
                r.Pending = pend;
                r.Complete = complete;
            }
        }
        return changed;
    }
}

/// <summary>
/// One shared folder counts once: one savings entry, one walk's files and bytes, one game in the done/total counts.
/// Every app id is still listed on the walk so each can be marked complete.
/// </summary>
internal static class InstallStats
{
    public readonly record struct UnitCount(bool Excluded, bool Complete);

    public static void StoreGroupSavings(IDictionary<string, GameSavings> savings, string canonicalKey, IEnumerable<string> appKeys, GameSavings measured)
    {
        var keys = appKeys.Where(k => !string.IsNullOrWhiteSpace(k)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (keys.Count == 0) keys.Add(canonicalKey);
        string canon = keys.FirstOrDefault(k => k.Equals(canonicalKey, StringComparison.OrdinalIgnoreCase)) ?? keys[0];
        savings[canon] = measured;
        foreach (var k in keys)
            if (!k.Equals(canon, StringComparison.OrdinalIgnoreCase))
                savings.Remove(k);
    }

    /// <summary>Add one walk's file counts. Call once per walk, not once per app that shares the folder.</summary>
    public static void AddWalk(ref long filesChecked, ref long filesCompressed, ref long bytesSaved, long checkedAdd, long compressedAdd, long bytesAdd)
    {
        filesChecked += checkedAdd;
        filesCompressed += compressedAdd;
        bytesSaved += bytesAdd;
    }

    /// <summary>Done/total/excluded for the status page and the library list. Each walk is one game, not one app id.</summary>
    public static (int Done, int Total, int Excluded) Counts(IEnumerable<UnitCount> units)
    {
        int done = 0, total = 0, excluded = 0;
        foreach (var u in units)
        {
            if (u.Excluded) { excluded++; continue; }
            total++;
            if (u.Complete) done++;
        }
        return (done, total, excluded);
    }
}

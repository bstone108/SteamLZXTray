namespace SteamLZXTray;

/// <summary>
/// Workshop items are a separate queue from the game. The fingerprint is the set of installed
/// (item id, manifest) pairs in appworkshop_&lt;appid&gt;.acf. Timestamps, sizes, and Steam's startup
/// resave of the file are not a change, and a change never queues the game.
/// Compression is off unless <see cref="AppSettings.CompressWorkshop"/> is set. A walk then covers
/// only steamapps\workshop\content\&lt;appid&gt;\&lt;itemid&gt; for the items whose manifest changed.
/// </summary>
internal static class WorkshopQueue
{
    /// <summary>One app's installed workshop items: item id to manifest id.</summary>
    internal sealed class ItemSet
    {
        public Dictionary<string, string> Items { get; set; } = new(StringComparer.Ordinal);
    }

    internal sealed class AppView
    {
        public string Key = "";
        public bool Busy;
        public Dictionary<string, string> Items = new(StringComparer.Ordinal);
    }

    internal readonly record struct ItemChange(string AppKey, string ItemId, string Manifest);

    internal sealed class Reconciliation
    {
        public Dictionary<string, ItemSet> Baseline = new(StringComparer.OrdinalIgnoreCase);
        public List<ItemChange> Queue = new();
        /// <summary>True the first time a library is seen: the baseline was recorded and nothing was queued.</summary>
        public bool Seeded;
        public bool Changed;
    }

    public static string ItemKey(string appKey, string itemId) => appKey + "|" + itemId;

    public static string ItemFolder(string steamApps, string appId, string itemId) =>
        Path.Combine(steamApps, "workshop", "content", appId, itemId);

    public static string DownloadFolder(string steamApps, string appId) =>
        Path.Combine(steamApps, "workshop", "downloads", appId);

    public static string TempFolder(string steamApps, string appId) =>
        Path.Combine(steamApps, "workshop", "temp", appId);

    /// <summary>NeedsUpdate or NeedsDownload is 1, or the app's workshop download/temp folder holds files.</summary>
    public static bool IsBusy(string? needsUpdate, string? needsDownload, bool downloadFolderHasFiles, bool tempFolderHasFiles) =>
        needsUpdate == "1" || needsDownload == "1" || downloadFolderHasFiles || tempFolderHasFiles;

    /// <summary>True when the directory exists and contains anything. Missing or unreadable is not busy.</summary>
    public static bool FolderHoldsFiles(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return false;
            using var entries = Directory.EnumerateFileSystemEntries(path).GetEnumerator();
            return entries.MoveNext();
        }
        catch { return false; }
    }

    public static bool TrySplitItemKey(string key, out string appKey, out string itemId)
    {
        appKey = "";
        itemId = "";
        int bar = key.LastIndexOf('|');
        if (bar <= 0 || bar == key.Length - 1) return false;
        itemId = key[(bar + 1)..];
        appKey = key[..bar];
        return AllDigits(itemId) && AppSettings.IsSteamExclusionKey(appKey);
    }

    /// <summary>
    /// Item folders that a walk is allowed to enter. The flag off yields nothing, so workshop content is not walked.
    /// </summary>
    public static List<string> FoldersToWalk(bool compressWorkshop, string steamApps, string appId, IEnumerable<string> itemIds)
    {
        var list = new List<string>();
        if (!compressWorkshop) return list;
        foreach (var id in itemIds)
        {
            if (!AllDigits(id)) continue;
            list.Add(ItemFolder(steamApps, appId, id));
        }
        return list;
    }

    /// <summary>
    /// Parse one appworkshop file. Items without a manifest id are ignored. size, timeupdated and timetouched are ignored.
    /// </summary>
    public static AppView Parse(string appKey, string? text, bool downloadFolderHasFiles, bool tempFolderHasFiles)
    {
        var view = new AppView { Key = appKey };
        if (!string.IsNullOrWhiteSpace(text))
        {
            try
            {
                var root = VdfNode.Parse(text);
                var app = root.Node("AppWorkshop") ?? root;
                view.Busy = IsBusy(app.Str("NeedsUpdate"), app.Str("NeedsDownload"), downloadFolderHasFiles, tempFolderHasFiles);
                var installed = app.Node("WorkshopItemsInstalled");
                if (installed != null)
                {
                    foreach (var kv in installed.Ordered)
                    {
                        if (!AllDigits(kv.Key)) continue;
                        string? manifest = kv.Value.Str("manifest");
                        if (string.IsNullOrEmpty(manifest)) continue;
                        view.Items[kv.Key] = manifest;
                    }
                }
            }
            catch { /* unreadable file: no items */ }
        }
        else view.Busy = downloadFolderHasFiles || tempFolderHasFiles;
        return view;
    }

    /// <summary>
    /// No baseline yet: record settled apps and queue nothing. A busy app is left out so an in-progress
    /// download is compared later, when it clears. An empty read (Steam not installed) does not count as a seed.
    /// </summary>
    public static Reconciliation Reconcile(
        IReadOnlyList<AppView> current,
        IReadOnlyDictionary<string, ItemSet>? baseline,
        bool hasBaseline,
        bool compressWorkshop,
        ICollection<string> alreadyPending,
        Func<string, bool> excluded)
    {
        if (!hasBaseline || baseline == null)
        {
            if (current.Count == 0)
                return new Reconciliation();
            return new Reconciliation { Baseline = Seed(current), Seeded = true, Changed = true };
        }

        var next = Copy(baseline);
        var pending = alreadyPending as HashSet<string> ?? alreadyPending.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var queue = new List<ItemChange>();
        bool changed = false;
        foreach (var app in current)
        {
            if (string.IsNullOrEmpty(app.Key) || app.Busy || excluded(app.Key)) continue;
            next.TryGetValue(app.Key, out var prev);
            var kept = new ItemSet();
            if (prev?.Items != null)
            {
                foreach (var (id, manifest) in prev.Items)
                    if (app.Items.ContainsKey(id)) kept.Items[id] = manifest;
                if (prev.Items.Count != kept.Items.Count) changed = true;
            }
            next[app.Key] = kept;
            if (!compressWorkshop) continue;
            foreach (var (id, manifest) in app.Items.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                if (kept.Items.TryGetValue(id, out var old) && old == manifest) continue;
                string key = ItemKey(app.Key, id);
                if (pending.Contains(key)) continue;
                queue.Add(new ItemChange(app.Key, id, manifest));
            }
        }
        return new Reconciliation { Baseline = next, Queue = queue, Changed = changed || queue.Count > 0 };
    }

    public static void RememberItem(Dictionary<string, ItemSet> baseline, string appKey, string itemId, string manifest)
    {
        if (!baseline.TryGetValue(appKey, out var set) || set == null)
        {
            set = new ItemSet();
            baseline[appKey] = set;
        }
        set.Items ??= new Dictionary<string, string>(StringComparer.Ordinal);
        set.Items[itemId] = manifest;
    }

    private static Dictionary<string, ItemSet> Seed(IEnumerable<AppView> apps)
    {
        var baseline = new Dictionary<string, ItemSet>(StringComparer.OrdinalIgnoreCase);
        foreach (var app in apps)
        {
            if (string.IsNullOrEmpty(app.Key) || app.Busy) continue;
            baseline[app.Key] = CopyItems(app.Items);
        }
        return baseline;
    }

    private static Dictionary<string, ItemSet> Copy(IReadOnlyDictionary<string, ItemSet> baseline)
    {
        var copy = new Dictionary<string, ItemSet>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, set) in baseline)
            copy[key] = CopyItems(set?.Items);
        return copy;
    }

    private static ItemSet CopyItems(IEnumerable<KeyValuePair<string, string>>? items)
    {
        var set = new ItemSet();
        if (items == null) return set;
        foreach (var (id, manifest) in items)
            if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(manifest))
                set.Items[id] = manifest;
        return set;
    }

    private static bool AllDigits(string text)
    {
        if (text.Length == 0) return false;
        for (int i = 0; i < text.Length; i++)
            if (!char.IsAsciiDigit(text[i])) return false;
        return true;
    }
}

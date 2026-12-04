namespace SteamLZXTray;

/// <summary>
/// Updates the updater must not try again: a release asset that was missing (404/410) or never matched SHA256SUMS.txt,
/// and a release whose installer reported that it had nothing to install. Kept in updates-skip.json so a broken
/// release is not downloaded (or an installer relaunched) every check. An asset entry carries the GitHub asset id, so a
/// re-uploaded fix is tried again; an installer entry holds until a newer release appears. Entries at or below the
/// running version are dropped.
/// </summary>
internal sealed class UpdateSkipList
{
    public sealed class Entry
    {
        public string Key { get; set; } = "";
        public string Reason { get; set; } = "";
        public DateTime AtUtc { get; set; }
    }

    public List<Entry> Entries { get; set; } = new();

    public static string DefaultPath => Path.Combine(AppPaths.Dir, "updates-skip.json");

    /// <summary>One asset upload of one release.</summary>
    public static string AssetKey(string tag, string assetName, long assetId) => $"{Norm(tag)}|{assetName.ToLowerInvariant()}|{assetId}";

    /// <summary>That release's installer ran and reported nothing to install.</summary>
    public static string NothingToInstallKey(string tag) => $"{Norm(tag)}|installer-nothing-to-install";

    public bool Contains(string key) => Entries.Exists(e => e.Key == key);

    /// <summary>True if this candidate is known to be broken (or its installer known to have nothing to install).</summary>
    public bool Skips(ReleasePick p) =>
        Contains(AssetKey(p.Tag, p.ExeName, p.AssetId)) || (p.IsInstaller && Contains(NothingToInstallKey(p.Tag)));

    /// <summary>Adds the key; false if it was already there.</summary>
    public bool Add(string key, string reason, DateTime? nowUtc = null)
    {
        if (Contains(key)) return false;
        Entries.Add(new Entry { Key = key, Reason = reason, AtUtc = nowUtc ?? DateTime.UtcNow });
        return true;
    }

    /// <summary>Drops entries for releases at or below <paramref name="running"/> (they can never be offered again). Count removed.</summary>
    public int PruneAtOrBelow(Version running) =>
        Entries.RemoveAll(e => Versions.Parse(e.Key.Split('|')[0]) is not Version v || v <= running);

    public static UpdateSkipList Load(string path) => AtomicJson.Load(path, () => new UpdateSkipList());

    public void Save(string path) => AtomicJson.Save(path, this);

    static string Norm(string tag) => Versions.Parse(tag) is Version v ? Versions.Format(v) : tag.Trim().ToLowerInvariant();
}

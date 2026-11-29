namespace SteamLZXTray;

/// <summary>
/// Never write data files (settings.json, state.json, gamelog.json, the skip list) that a NEWER version of the app
/// wrote. The data folder carries one sidecar stamp, <see cref="StampFileName"/>, holding the highest version that has
/// run on it; the files themselves are unchanged. A folder with no stamp (older builds) counts as older/compatible.
/// The running app stamps the folder at startup (installer copies never do), so in an update handoff the new version
/// stamps only after the old one has exited, and the old one never sees a newer stamp while it runs.
/// </summary>
internal static class DataGuard
{
    public const string StampFileName = "data-version.txt";
    private static readonly TimeSpan Recheck = TimeSpan.FromSeconds(2);
    private static readonly object Lock = new();
    private static string? _dir;
    private static Version? _running;
    private static Version? _newer;           // sticky once found
    private static DateTime _lastCheckUtc = DateTime.MinValue;
    private static readonly HashSet<string> Refused = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Raised once, on the thread that found it, when the data turns out to be from a newer version.</summary>
    public static event Action<Version>? NewerDataFound;

    /// <summary>Turn the guard on. A null running version (dev/test build) leaves it off: every write is allowed.</summary>
    public static void Configure(string dataDir, Version? running)
    {
        lock (Lock)
        {
            _dir = dataDir;
            _running = running;
            _newer = null;
            _lastCheckUtc = DateTime.MinValue;
            Refused.Clear();
        }
    }

    /// <summary>The newer version the data came from, or null. Re-reads the stamp (at most every 2 s).</summary>
    public static Version? NewerVersion
    {
        get
        {
            Version? found;
            lock (Lock)
            {
                if (_dir == null || _running == null || _newer != null) return _newer;
                if (DateTime.UtcNow - _lastCheckUtc < Recheck) return null;
                _lastCheckUtc = DateTime.UtcNow;
                var stamp = ReadStamp(_dir);
                if (stamp == null || stamp <= _running) return null;
                _newer = found = stamp;
            }
            Log.Write($"Data folder was last used by version {Versions.Format(found)}, newer than this one ({Versions.Format(_running!)}); nothing will be written to settings, state, game log or skip list.");
            NewerDataFound?.Invoke(found);
            return found;
        }
    }

    /// <summary>Call before writing a data file. False (logged once per file) when the data is from a newer version.</summary>
    public static bool AllowWrite(string path)
    {
        if (NewerVersion is not Version v) return true;
        bool first;
        lock (Lock) first = Refused.Add(Path.GetFileName(path));
        if (first) Log.Write($"Not writing {Path.GetFileName(path)}: it belongs to newer version {Versions.Format(v)}.");
        return false;
    }

    /// <summary>Running app at startup: record this version as the highest that has used the folder (never lowers it).</summary>
    public static void StampCurrent()
    {
        lock (Lock)
        {
            if (_dir == null || _running == null) return;
            var stamp = ReadStamp(_dir);
            if (stamp != null && stamp >= _running) return;
            try
            {
                Directory.CreateDirectory(_dir);
                string path = Path.Combine(_dir, StampFileName), tmp = path + ".tmp";
                File.WriteAllText(tmp, Versions.Format(_running) + Environment.NewLine);
                File.Move(tmp, path, true);
            }
            catch (Exception ex) { Log.Write("Could not write the data version stamp: " + ex.Message); }
        }
    }

    /// <summary>The stamped version, or null when missing or unreadable (counts as older).</summary>
    public static Version? ReadStamp(string dir)
    {
        try
        {
            string path = Path.Combine(dir, StampFileName);
            return File.Exists(path) ? Versions.Parse(File.ReadAllText(path)) : null;
        }
        catch { return null; }
    }
}

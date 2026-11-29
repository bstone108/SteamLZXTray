namespace SteamLZXTray;

/// <summary>
/// Removes old binaries once this version runs, so updates don't fill the drive: update folders for this version or older
/// (downloads, handoff installer copies, copies staged by a manual launch), installer temp/backup exes beside the installed
/// exe, and the native-library folders older builds extracted under %TEMP%\.net\SteamLZXTray (about 8 MB per build).
/// A staged update newer than this version (pending, or waiting for the user) is kept, and nothing in the data folder
/// other than the updates folder is touched (settings, state, game log, skip list, logs).
/// </summary>
internal static class LeftoverCleanup
{
    public sealed record Result(List<string> Removed, long Bytes, int InUse);

    /// <summary>Native libraries of this single-file app are extracted here, one folder per build.</summary>
    public static string ExtractBase => Path.Combine(Path.GetTempPath(), ".net", "SteamLZXTray");

    /// <summary>Clean everything for the running app. Logs one line when something was removed.</summary>
    public static Result RunForApp(string installDir, string updatesDir, Version running)
    {
        var result = Run(installDir, updatesDir, ExtractBase, running, CurrentExtractDir());
        if (result.Removed.Count > 0)
            Log.Write($"Cleanup: removed {result.Removed.Count} leftover old binar{(result.Removed.Count == 1 ? "y" : "ies")} ({Fmt.Bytes(result.Bytes)}): {string.Join(", ", result.Removed.Select(Path.GetFileName))}" +
                      (result.InUse > 0 ? $"; {result.InUse} still in use, retried later." : "."));
        return result;
    }

    /// <summary>The cleanup itself (paths injectable for tests). Items in use are skipped and counted.</summary>
    public static Result Run(string installDir, string updatesDir, string extractBase, Version running, string? keepExtractDir)
    {
        var removed = new List<string>();
        long bytes = 0;
        int inUse = 0;

        void Remove(string path)
        {
            long size = SizeOf(path);
            if (TryDelete(path)) { removed.Add(path); bytes += size; }
            else inUse++;
        }

        // 1. Update folders: this version or older, or not a version at all; loose files in the updates folder.
        if (Directory.Exists(updatesDir))
        {
            foreach (var d in Directory.GetDirectories(updatesDir))
                if (Versions.Parse(Path.GetFileName(d)) is not Version v || v <= running) Remove(d);
            foreach (var f in Directory.GetFiles(updatesDir)) Remove(f);
        }

        // 2. Beside the installed exe: the installer's .new temp copy and any old/backup copies (SteamLZXTray*.exe*).
        if (Directory.Exists(installDir))
            foreach (var f in Directory.GetFiles(installDir, "SteamLZXTray*.exe*"))
                if (!Path.GetFileName(f).Equals("SteamLZXTray.exe", StringComparison.OrdinalIgnoreCase)) Remove(f);

        // 3. Native-library folders extracted by other builds (the running one is kept; one in use can't be renamed).
        if (Directory.Exists(extractBase))
            foreach (var d in Directory.GetDirectories(extractBase))
                if (keepExtractDir == null || !SamePath(d, keepExtractDir)) Remove(d);

        return new Result(removed, bytes, inUse);
    }

    /// <summary>This process's extraction folder (where its native libraries were loaded from), or null.</summary>
    private static string? CurrentExtractDir()
    {
        try
        {
            string prefix = ExtractBase.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            using var me = System.Diagnostics.Process.GetCurrentProcess();
            foreach (System.Diagnostics.ProcessModule m in me.Modules)
            {
                string f = m.FileName ?? "";
                if (!f.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                string rest = f[prefix.Length..];
                int sep = rest.IndexOfAny(new[] { '\\', '/' });
                if (sep > 0) return prefix + rest[..sep];
            }
        }
        catch { }
        return null;
    }

    /// <summary>
    /// Delete a file or folder. A folder is first renamed aside, which fails while any file in it is open or loaded, so a
    /// folder some process still uses is never half-deleted.
    /// </summary>
    private static bool TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) { File.Delete(path); return true; }
            if (!Directory.Exists(path)) return true;
            string aside = path + ".del-" + Guid.NewGuid().ToString("N")[..8];
            Directory.Move(path, aside);
            Directory.Delete(aside, true);
            return true;
        }
        catch { return false; }
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    private static long SizeOf(string path)
    {
        try
        {
            if (File.Exists(path)) return new FileInfo(path).Length;
            return Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);
        }
        catch { return 0; }
    }
}

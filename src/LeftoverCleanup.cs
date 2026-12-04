namespace SteamLZXTray;

/// <summary>
/// Removes old binaries once this version runs, so updates don't fill the drive: update folders for this version or older
/// (downloads, handoff installer copies, copies staged by a manual launch), installer temp/backup exes beside the installed
/// exe, and the native-library folders older builds extracted under %TEMP%\.net\SteamLZXTray (about 8 MB per build).
/// A staged update newer than this version (pending, or waiting for the user) is kept, and nothing in the data folder
/// other than the updates folder is touched (settings, state, game log, skip list, logs). After a flavor switch (or
/// whenever the noframework build runs), leftover self-contained unpack folders under %TEMP%\.net\SteamLZXTray are
/// all removed (noframework needs none). Known leftover runtime files beside the installed exe (DLLs, .deps.json,
/// .runtimeconfig.json, and similar) are removed for either flavor, so a switch in either direction leaves nothing stale.
/// </summary>
internal static class LeftoverCleanup
{
    public sealed record Result(List<string> Removed, long Bytes, int InUse);

    /// <summary>Native libraries of this single-file app are extracted here, one folder per build.</summary>
    public static string ExtractBase => Path.Combine(Path.GetTempPath(), ".net", "SteamLZXTray");

    /// <summary>Clean everything for the running app. Logs one line when something was removed.</summary>
    public static Result RunForApp(string installDir, string updatesDir, Version running, AppFlavor flavor)
    {
        var result = Run(installDir, updatesDir, ExtractBase, running, KeepExtractDir(ExtractBase, BundleId(Environment.ProcessPath), LoadedExtractDir(), flavor));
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

        // 2. Beside the installed exe: the installer's .new temp copy and any old/backup copies (SteamLZXTray*.exe*),
        // plus known leftover runtime files/dirs from a previous flavor (never user data; allowlisted patterns only).
        if (Directory.Exists(installDir))
        {
            foreach (var f in Directory.GetFiles(installDir, "SteamLZXTray*.exe*"))
                if (!Path.GetFileName(f).Equals("SteamLZXTray.exe", StringComparison.OrdinalIgnoreCase)) Remove(f);
            foreach (var f in Directory.GetFiles(installDir))
                if (IsStaleInstallRuntimeFile(f)) Remove(f);
            foreach (var d in Directory.GetDirectories(installDir))
                if (IsStaleInstallRuntimeDir(d)) Remove(d);
        }

        // 3. Native-library folders extracted by other builds (the running one is kept; one in use can't be renamed).
        if (Directory.Exists(extractBase))
            foreach (var d in Directory.GetDirectories(extractBase))
                if (keepExtractDir == null || !SamePath(d, keepExtractDir)) Remove(d);

        return new Result(removed, bytes, inUse);
    }

    /// <summary>
    /// The extraction folder to keep for the running build. The host extracts to &lt;base&gt;\&lt;bundle ID&gt;, so the bundle ID read from
    /// our own exe names it exactly. Failing that, the folder a loaded native library came from. A self-contained build
    /// then falls back to the newest folder. A noframework build needs no unpack folder, so it keeps none (including
    /// leftovers from a previous self-contained install), even if a bundle ID is present in the exe.
    /// </summary>
    public static string? KeepExtractDir(string extractBase, string? bundleId, string? loadedDir, AppFlavor flavor = AppFlavor.SelfContained)
    {
        if (flavor == AppFlavor.Framework) return null;
        if (!string.IsNullOrEmpty(bundleId)) return Path.Combine(extractBase, bundleId);
        if (loadedDir != null) return loadedDir;
        try
        {
            var dir = new DirectoryInfo(extractBase);
            return dir.Exists ? dir.GetDirectories().OrderByDescending(d => d.CreationTimeUtc).FirstOrDefault()?.FullName : null;
        }
        catch { return null; }
    }

    // SHA-256 of ".net core bundle": the single-file host's marker, preceded by the 8-byte offset of the bundle header.
    private static readonly byte[] BundleSignature =
    {
        0x8b, 0x12, 0x02, 0xb9, 0x6a, 0x61, 0x20, 0x38, 0x72, 0x7b, 0x93, 0x02, 0x14, 0xd7, 0xa0, 0x32,
        0x13, 0xf5, 0xb9, 0xe6, 0xef, 0xae, 0x33, 0x18, 0xee, 0x3b, 0x2d, 0xce, 0x24, 0xb3, 0x6a, 0xae,
    };

    /// <summary>
    /// The bundle ID of a single-file exe (the name of its extraction folder), read from the bundle header: major, minor,
    /// file count, then the ID as a length-prefixed string. Null if the file isn't a single-file bundle or can't be read.
    /// </summary>
    public static string? BundleId(string? exePath)
    {
        try
        {
            if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath)) return null;
            using var fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long sigPos = Find(fs, BundleSignature);
            if (sigPos < 8) return null;

            using var r = new BinaryReader(fs);
            fs.Position = sigPos - 8;
            long header = r.ReadInt64();
            if (header <= 0 || header >= fs.Length) return null;
            fs.Position = header;
            r.ReadUInt32(); r.ReadUInt32(); r.ReadInt32();   // major, minor, file count
            string id = r.ReadString();
            return id.Length is > 0 and <= 64 && id.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 ? id : null;
        }
        catch { return null; }
    }

    /// <summary>Position of the first occurrence of <paramref name="pattern"/> in the stream, or -1.</summary>
    private static long Find(Stream s, byte[] pattern)
    {
        var buf = new byte[1 << 20];
        int carry = 0;
        long bufStart = 0;
        s.Position = 0;
        while (true)
        {
            int n = s.Read(buf, carry, buf.Length - carry);
            if (n <= 0) return -1;
            int len = carry + n;
            int i = buf.AsSpan(0, len).IndexOf(pattern);
            if (i >= 0) return bufStart + i;
            carry = Math.Min(pattern.Length - 1, len);
            Array.Copy(buf, len - carry, buf, 0, carry);
            bufStart += len - carry;
        }
    }

    /// <summary>The extraction folder a loaded native library came from, or null (a WinForms build usually loads none).</summary>
    private static string? LoadedExtractDir()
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
    /// Known leftover runtime files beside the installed single-file exe (either flavor). Conservative allowlist only:
    /// DLLs, PDBs, .NET deps/runtimeconfig JSON, and createdump.exe. Never the installed exe, user data, or unknown files.
    /// </summary>
    public static bool IsStaleInstallRuntimeFile(string path)
    {
        string name = Path.GetFileName(path);
        if (string.IsNullOrEmpty(name) || name.Equals("SteamLZXTray.exe", StringComparison.OrdinalIgnoreCase)) return false;
        if (name.Equals("createdump.exe", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.EndsWith(".runtimeconfig.dev.json", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase)) return true;
        string ext = Path.GetExtension(name);
        return ext.Equals(".dll", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".pdb", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Known leftover runtime directories beside the installed exe (top-level names only).</summary>
    public static bool IsStaleInstallRuntimeDir(string path)
    {
        string trimmed = path.TrimEnd('\\', '/');
        int sep = Math.Max(trimmed.LastIndexOf('\\'), trimmed.LastIndexOf('/'));
        string name = sep >= 0 ? trimmed[(sep + 1)..] : trimmed;
        return name.Equals("runtimes", StringComparison.OrdinalIgnoreCase)
            || name.Equals("refs", StringComparison.OrdinalIgnoreCase)
            || name.Equals(".net", StringComparison.OrdinalIgnoreCase);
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

using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SteamLZXTray;

internal enum CompressResult { Compressed, AlreadyCompressed, Unverified, InUse, NotBeneficial, Failed, Retryable, Gone }

internal enum DecompressResult { Removed, NotCompressed, InUse, Failed, Retryable, Gone }

internal readonly struct FileEntry
{
    public readonly string Name;
    public readonly uint Attributes;
    public readonly long Size;
    public readonly long MtimeTicks; // FILETIME (UTC, 100ns since 1601)
    public readonly uint ReparseTag;
    public bool IsDirectory => (Attributes & Native.FILE_ATTRIBUTE_DIRECTORY) != 0;
    public bool IsReparse => (Attributes & Native.FILE_ATTRIBUTE_REPARSE_POINT) != 0;
    public FileEntry(string name, uint attr, long size, long mtime, uint tag)
    { Name = name; Attributes = attr; Size = size; MtimeTicks = mtime; ReparseTag = tag; }
}

internal static class FileOps
{
    /// <summary>Lists a directory (one level) via FindFirstFileExW, sorted OrdinalIgnoreCase. Includes reparse tags.</summary>
    public static List<FileEntry> List(string dir, out int error)
    {
        var list = new List<FileEntry>();
        error = 0;
        IntPtr h = Native.FindFirstFileExW(Native.Long(Path.Combine(dir, "*")), Native.FindExInfoBasic, out var fd,
            Native.FindExSearchNameMatch, IntPtr.Zero, Native.FIND_FIRST_EX_LARGE_FETCH);
        if (h == Native.INVALID_HANDLE_VALUE)
        {
            error = Marshal.GetLastWin32Error();
            if (error == Native.ERROR_FILE_NOT_FOUND || error == Native.ERROR_NO_MORE_FILES) error = 0;
            return list;
        }
        try
        {
            do
            {
                string n = fd.cFileName;
                if (n == "." || n == "..") continue;
                long size = ((long)fd.nFileSizeHigh << 32) | fd.nFileSizeLow;
                long mt = ((long)fd.ftLastWriteTimeHigh << 32) | fd.ftLastWriteTimeLow;
                uint tag = (fd.dwFileAttributes & Native.FILE_ATTRIBUTE_REPARSE_POINT) != 0 ? fd.dwReserved0 : 0;
                list.Add(new FileEntry(n, fd.dwFileAttributes, size, mt, tag));
            } while (Native.FindNextFileW(h, out fd));
        }
        finally { Native.FindClose(h); }
        list.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        return list;
    }

    /// <summary>
    /// Listing fast path only. WOF hides its reparse tag from directory listings on current Windows, so this
    /// is usually false even for compressed files; use <see cref="QueryWof(string, out int)"/> for the truth.
    /// </summary>
    public static bool IsWofCompressed(in FileEntry e) => e.IsReparse && e.ReparseTag == Native.IO_REPARSE_TAG_WOF;

    /// <summary>
    /// Real per-game measurement. For every regular file: GetCompressedFileSize (size on disk); only when it is below
    /// the logical size is the WOF filter asked, and a file counts only if it really reports WOF LZX. The saved figure
    /// is the sum of logical minus size on disk over those files. <paramref name="proceed"/> is polled per file
    /// (pause / abort); returns false if it said stop.
    /// </summary>
    public static bool MeasureDir(string dir, bool recursive, Func<bool> proceed, ref long files, ref long saved)
    {
        var entries = List(dir, out _);
        foreach (var e in entries)
        {
            string full = Path.Combine(dir, e.Name);
            if (e.IsDirectory)
            {
                if (e.IsReparse || !recursive) continue;
                if (!MeasureDir(full, recursive, proceed, ref files, ref saved)) return false;
                continue;
            }
            if (e.Size <= 0 || (e.IsReparse && !IsWofCompressed(e))) continue;
            if (!proceed()) return false;
            long alloc = Native.CompressedSize(full);
            if (alloc < 0 || alloc >= e.Size) continue;
            long s = WofInfo.CountedSavings(e.Size, alloc, QueryWof(full, out _));
            if (s > 0) { files++; saved += s; }
        }
        return true;
    }

    /// <summary>Ask the WOF filter (FSCTL_GET_EXTERNAL_BACKING) whether an open file is compressed, and how.</summary>
    public static WofState QueryWof(SafeFileHandle h, out int err)
    {
        var buf = new byte[512];
        if (Native.DeviceIoControl(h, Native.FSCTL_GET_EXTERNAL_BACKING, IntPtr.Zero, 0, buf, buf.Length, out int ret, IntPtr.Zero))
        {
            err = 0;
            return WofInfo.ParseBacking(buf, ret);
        }
        err = Marshal.GetLastWin32Error();
        if (err is Native.ERROR_OBJECT_NOT_EXTERNALLY_BACKED or Native.ERROR_INVALID_FUNCTION or Native.ERROR_NOT_SUPPORTED)
            return WofState.NotBacked;
        return WofState.Unknown;
    }

    /// <summary>
    /// Same query by path, using an attributes-only handle with full sharing (works while a game has the file open).
    /// <paramref name="err"/> is the open or FSCTL error when the result is Unknown.
    /// </summary>
    public static WofState QueryWof(string path, out int err)
    {
        using var h = Native.CreateFileW(Native.Long(path), Native.FILE_READ_ATTRIBUTES, Native.FILE_SHARE_READ_WRITE_DELETE,
            IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero);
        if (h.IsInvalid) { err = Marshal.GetLastWin32Error(); return WofState.Unknown; }
        return QueryWof(h, out err);
    }

    /// <summary>
    /// Compress one file with WOF LZX (same as compact /c /exe:lzx). Preserves timestamps.
    /// A real WOF query runs first (already compressed -> AlreadyCompressed, no SET). After SET the file must
    /// report WOF LZX before it counts as Compressed, and "saved" is the real allocation before minus after.
    /// </summary>
    public static CompressResult CompressLzx(string path, long size, out long saved, out string detail)
    {
        saved = 0; detail = "";
        string lp = Native.Long(path);
        long before = Native.CompressedSize(path);   // real allocation now (already-compressed files are small)

        // Exclusive open (share none): fails with sharing violation if anything else has it open.
        SafeFileHandle h = Native.CreateFileW(lp, Native.GENERIC_READ | Native.GENERIC_WRITE, Native.FILE_SHARE_NONE,
            IntPtr.Zero, Native.OPEN_EXISTING, Native.FILE_FLAG_SEQUENTIAL_SCAN, IntPtr.Zero);
        int err = h.IsInvalid ? Marshal.GetLastWin32Error() : 0;
        if (h.IsInvalid && err == Native.ERROR_ACCESS_DENIED)
        {
            h.Dispose();
            // Read-only attribute / restrictive ACL: try read + write-attributes only.
            h = Native.CreateFileW(lp, Native.GENERIC_READ | Native.FILE_WRITE_ATTRIBUTES, Native.FILE_SHARE_NONE,
                IntPtr.Zero, Native.OPEN_EXISTING, Native.FILE_FLAG_SEQUENTIAL_SCAN, IntPtr.Zero);
            err = h.IsInvalid ? Marshal.GetLastWin32Error() : 0;
        }
        using (h)
        {
            if (h.IsInvalid)
            {
                detail = $"open failed (Win32 {err})";
                return err switch
                {
                    Native.ERROR_SHARING_VIOLATION or Native.ERROR_LOCK_VIOLATION or Native.ERROR_USER_MAPPED_FILE => CompressResult.InUse,
                    Native.ERROR_FILE_NOT_FOUND or Native.ERROR_PATH_NOT_FOUND => CompressResult.Gone,
                    Native.ERROR_ACCESS_DENIED => CompressResult.Failed,
                    _ => CompressResult.Retryable,
                };
            }

            // Real per-file query before SET. FSCTL_SET_EXTERNAL_BACKING happily succeeds on a file that is
            // already WOF-backed, which used to be counted as a new compression with phantom "saved" bytes.
            var pre = QueryWof(h, out int qerr);
            if (WofInfo.IsBacked(pre))
            {
                detail = pre == WofState.BackedLzx ? "already WOF LZX" : "already WOF-backed (other algorithm/provider)";
                return CompressResult.AlreadyCompressed;
            }

            bool haveTimes = Native.GetFileTime(h, out long ct, out long at, out long wt);

            var input = new Native.WOF_FILE_LZX_INPUT
            {
                WofVersion = Native.WOF_CURRENT_VERSION,
                WofProvider = Native.WOF_PROVIDER_FILE,
                FpVersion = Native.FILE_PROVIDER_CURRENT_VERSION,
                FpAlgorithm = Native.FILE_PROVIDER_COMPRESSION_LZX,
                FpFlags = 0,
            };
            bool ok = Native.DeviceIoControl(h, Native.FSCTL_SET_EXTERNAL_BACKING, ref input,
                Marshal.SizeOf<Native.WOF_FILE_LZX_INPUT>(), IntPtr.Zero, 0, out _, IntPtr.Zero);
            err = ok ? 0 : Marshal.GetLastWin32Error();

            // Restore original timestamps so last-modified times stay the same.
            // After SetFileTime on a handle, NTFS will not auto-update those times on close.
            if (haveTimes) Native.SetFileTime(h, ref ct, ref at, ref wt);

            if (!ok)
            {
                detail = $"FSCTL_SET_EXTERNAL_BACKING failed (Win32 {err})";
                return err switch
                {
                    Native.ERROR_COMPRESSION_NOT_BENEFICIAL => CompressResult.NotBeneficial,
                    Native.ERROR_SHARING_VIOLATION or Native.ERROR_LOCK_VIOLATION or Native.ERROR_USER_MAPPED_FILE => CompressResult.InUse,
                    // Out of space, or WOF unavailable (wof.sys not loaded / unsupported volume): retry later,
                    // never poison the skip list for these.
                    Native.ERROR_DISK_FULL or Native.ERROR_HANDLE_DISK_FULL
                        or Native.ERROR_INVALID_FUNCTION or Native.ERROR_NOT_SUPPORTED => CompressResult.Retryable,
                    _ => CompressResult.Failed,
                };
            }
        }

        // Verify after the exclusive handle is closed: the file must now report WOF LZX.
        var post = QueryWof(path, out int verr);
        if (post != WofState.BackedLzx)
        {
            detail = $"SET reported success but the file does not report WOF LZX ({post}, Win32 {verr})";
            return CompressResult.Unverified;
        }

        // Real compressed allocation, not an assumption from the logical size.
        long after = Native.CompressedSize(path);
        if (before < 0) before = size;
        if (after < 0 || after >= before)
        {
            // No real savings: undo so the file stays a plain file, and remember it.
            RemoveBacking(path);
            detail = "no savings";
            return CompressResult.NotBeneficial;
        }
        saved = WofInfo.SavedBytes(before, after);
        return CompressResult.Compressed;
    }

    /// <summary>Remove WOF backing (best effort, preserves timestamps). The result code is not trusted; callers re-query.</summary>
    private static void RemoveBacking(string path)
    {
        using var h2 = Native.CreateFileW(Native.Long(path), Native.GENERIC_READ | Native.FILE_WRITE_ATTRIBUTES, Native.FILE_SHARE_NONE,
            IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero);
        if (h2.IsInvalid) return;
        bool have = Native.GetFileTime(h2, out long c2, out long a2, out long w2);
        Native.DeviceIoControl(h2, Native.FSCTL_DELETE_EXTERNAL_BACKING, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
        if (have) Native.SetFileTime(h2, ref c2, ref a2, ref w2);
    }

    /// <summary>
    /// Remove WOF backing from a file. A real WOF query decides whether there is anything to do, and a second
    /// query decides whether it worked: FSCTL_DELETE_EXTERNAL_BACKING can return Win32 342 even when it removed
    /// the backing, so its return code is not trusted. Preserves timestamps.
    /// </summary>
    public static DecompressResult DecompressWof(string path, out string detail)
    {
        detail = "";
        var pre = QueryWof(path, out int qerr);
        if (pre == WofState.NotBacked) { detail = "not compressed"; return DecompressResult.NotCompressed; }
        if (pre == WofState.Unknown)
        {
            detail = $"WOF query failed (Win32 {qerr})";
            return qerr switch
            {
                Native.ERROR_SHARING_VIOLATION or Native.ERROR_LOCK_VIOLATION or Native.ERROR_USER_MAPPED_FILE => DecompressResult.InUse,
                Native.ERROR_FILE_NOT_FOUND or Native.ERROR_PATH_NOT_FOUND => DecompressResult.Gone,
                Native.ERROR_ACCESS_DENIED => DecompressResult.Failed,
                _ => DecompressResult.Retryable,
            };
        }

        string lp = Native.Long(path);
        SafeFileHandle h = Native.CreateFileW(lp, Native.GENERIC_READ | Native.GENERIC_WRITE, Native.FILE_SHARE_NONE,
            IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero);
        int err = h.IsInvalid ? Marshal.GetLastWin32Error() : 0;
        if (h.IsInvalid && err == Native.ERROR_ACCESS_DENIED)
        {
            h.Dispose();
            h = Native.CreateFileW(lp, Native.GENERIC_READ | Native.FILE_WRITE_ATTRIBUTES, Native.FILE_SHARE_NONE,
                IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero);
            err = h.IsInvalid ? Marshal.GetLastWin32Error() : 0;
        }
        int delErr = 0;
        using (h)
        {
            if (h.IsInvalid)
            {
                detail = $"open failed (Win32 {err})";
                return err switch
                {
                    Native.ERROR_SHARING_VIOLATION or Native.ERROR_LOCK_VIOLATION or Native.ERROR_USER_MAPPED_FILE => DecompressResult.InUse,
                    Native.ERROR_FILE_NOT_FOUND or Native.ERROR_PATH_NOT_FOUND => DecompressResult.Gone,
                    Native.ERROR_ACCESS_DENIED => DecompressResult.Failed,
                    _ => DecompressResult.Retryable,
                };
            }

            bool haveTimes = Native.GetFileTime(h, out long ct, out long at, out long wt);
            bool ok = Native.DeviceIoControl(h, Native.FSCTL_DELETE_EXTERNAL_BACKING, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
            delErr = ok ? 0 : Marshal.GetLastWin32Error();
            if (haveTimes) Native.SetFileTime(h, ref ct, ref at, ref wt);
        }

        var post = QueryWof(path, out int perr);
        if (post == WofState.NotBacked) return DecompressResult.Removed;
        detail = $"still reports WOF after FSCTL_DELETE_EXTERNAL_BACKING (delete Win32 {delErr}, query {post}/{perr})";
        return delErr switch
        {
            Native.ERROR_SHARING_VIOLATION or Native.ERROR_LOCK_VIOLATION or Native.ERROR_USER_MAPPED_FILE => DecompressResult.InUse,
            _ => DecompressResult.Retryable,
        };
    }
}

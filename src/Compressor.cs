using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SteamLZXTray;

internal enum CompressResult { Compressed, AlreadyCompressed, Unverified, InUse, NotBeneficial, Failed, Retryable, Gone, Skipped }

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

    // ------------------------------------------------------------------ opening and error mapping

    /// <summary>How a failed open (or a locked file) should be treated by the caller.</summary>
    private enum IoFailure { InUse, Gone, Denied, Retry }

    private static IoFailure Classify(int win32) => win32 switch
    {
        Native.ERROR_SHARING_VIOLATION or Native.ERROR_LOCK_VIOLATION or Native.ERROR_USER_MAPPED_FILE => IoFailure.InUse,
        Native.ERROR_FILE_NOT_FOUND or Native.ERROR_PATH_NOT_FOUND => IoFailure.Gone,
        Native.ERROR_ACCESS_DENIED => IoFailure.Denied,
        _ => IoFailure.Retry,
    };

    private static CompressResult ToCompressResult(IoFailure f) => f switch
    {
        IoFailure.InUse => CompressResult.InUse,
        IoFailure.Gone => CompressResult.Gone,
        IoFailure.Denied => CompressResult.Failed,
        _ => CompressResult.Retryable,
    };

    private static DecompressResult ToDecompressResult(IoFailure f) => f switch
    {
        IoFailure.InUse => DecompressResult.InUse,
        IoFailure.Gone => DecompressResult.Gone,
        IoFailure.Denied => DecompressResult.Failed,
        _ => DecompressResult.Retryable,
    };

    /// <summary>
    /// Exclusive open (share none) for read + write; a read-only attribute or restrictive ACL falls back to
    /// read + write-attributes. Fails with a sharing violation if anything else has the file open.
    /// </summary>
    private static SafeFileHandle OpenExclusive(string path, uint flags, out int err)
    {
        string lp = Native.Long(path);
        var h = Native.CreateFileW(lp, Native.GENERIC_READ | Native.GENERIC_WRITE, Native.FILE_SHARE_NONE,
            IntPtr.Zero, Native.OPEN_EXISTING, flags, IntPtr.Zero);
        err = h.IsInvalid ? Marshal.GetLastWin32Error() : 0;
        if (h.IsInvalid && err == Native.ERROR_ACCESS_DENIED)
        {
            h.Dispose();
            h = Native.CreateFileW(lp, Native.GENERIC_READ | Native.FILE_WRITE_ATTRIBUTES, Native.FILE_SHARE_NONE,
                IntPtr.Zero, Native.OPEN_EXISTING, flags, IntPtr.Zero);
            err = h.IsInvalid ? Marshal.GetLastWin32Error() : 0;
        }
        return h;
    }

    /// <summary>
    /// FSCTL_DELETE_EXTERNAL_BACKING on an open handle, restoring the original timestamps afterwards.
    /// Returns the Win32 error (0 on success). The code is not trusted: it can be 342 even when the backing was
    /// removed, so callers confirm with <see cref="QueryWof(string, out int)"/>.
    /// </summary>
    private static int DeleteBacking(SafeFileHandle h)
    {
        bool haveTimes = Native.GetFileTime(h, out long ct, out long at, out long wt);
        bool ok = Native.DeviceIoControl(h, Native.FSCTL_DELETE_EXTERNAL_BACKING, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
        int err = ok ? 0 : Marshal.GetLastWin32Error();
        if (haveTimes) Native.SetFileTime(h, ref ct, ref at, ref wt);
        return err;
    }

    // ------------------------------------------------------------------ compress / decompress

    /// <summary>
    /// Compress one file with WOF LZX (same as compact /c /exe:lzx). Preserves timestamps.
    /// A real WOF query runs first (already compressed -> AlreadyCompressed, no SET). After SET the file must
    /// report WOF LZX before it counts as Compressed, and "saved" is the real allocation before minus after.
    /// </summary>
    public static CompressResult CompressLzx(string path, long size, out long saved, out string detail)
    {
        saved = 0; detail = "";
        long before = Native.CompressedSize(path);   // real allocation now (already-compressed files are small)
        bool clearedSparse = false;

        using (var h = OpenExclusive(path, Native.FILE_FLAG_SEQUENTIAL_SCAN, out int err))
        {
            if (h.IsInvalid)
            {
                detail = $"open failed (Win32 {err})";
                return ToCompressResult(Classify(err));
            }

            // Real per-file query before SET. FSCTL_SET_EXTERNAL_BACKING happily succeeds on a file that is
            // already WOF-backed, which used to be counted as a new compression with phantom "saved" bytes.
            var pre = QueryWof(h, out _);
            if (WofInfo.IsBacked(pre))
            {
                detail = pre == WofState.BackedLzx ? "already WOF LZX" : "already WOF-backed (other algorithm/provider)";
                return CompressResult.AlreadyCompressed;
            }

            // Under this exclusive handle: clear the sparse flag only when the allocated ranges are
            // exactly [0, size). A failed query or any hole (no 4 KiB tolerance) skips the file.
            bool sparse = IsSparseFile(path);
            bool? covers = null;
            if (sparse)
            {
                var ranges = Native.QueryAllocatedRanges(h, size);
                covers = ranges == null ? null : FileWalk.CoversExactly(size, ranges);
                if (FileWalk.ShouldSkipSparse(true, covers))
                {
                    detail = ranges == null
                        ? "FSCTL_QUERY_ALLOCATED_RANGES failed; sparse flag left set"
                        : "sparse file has a hole; sparse flag left set";
                    return CompressResult.Skipped;
                }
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
            err = SetLzxBacking(h, input, sparse, covers == true, ref clearedSparse);
            bool ok = err == 0;

            // Restore original timestamps so last-modified times stay the same.
            // After SetFileTime on a handle, NTFS will not auto-update those times on close.
            if (haveTimes) Native.SetFileTime(h, ref ct, ref at, ref wt);

            if (!ok)
            {
                detail = $"FSCTL_SET_EXTERNAL_BACKING failed (Win32 {err})";
                return err switch
                {
                    Native.ERROR_COMPRESSION_NOT_BENEFICIAL => CompressResult.NotBeneficial,
                    // Out of space, or WOF unavailable (wof.sys not loaded / unsupported volume): retry later,
                    // never poison the skip list for these.
                    Native.ERROR_DISK_FULL or Native.ERROR_HANDLE_DISK_FULL
                        or Native.ERROR_INVALID_FUNCTION or Native.ERROR_NOT_SUPPORTED => CompressResult.Retryable,
                    _ => Classify(err) == IoFailure.InUse ? CompressResult.InUse : CompressResult.Failed,
                };
            }
        }

        // Verify after the exclusive handle is closed: the file must now report WOF LZX.
        var post = QueryWof(path, out int verr);
        if (post != WofState.BackedLzx)
        {
            // SET did not leave LZX in place. When the file is plain again, put the sparse flag back.
            // A failed query (Unknown) is left alone: the backing may still be there.
            if (post == WofState.NotBacked && FileWalk.ShouldRestoreSparse(clearedSparse, false))
                RestoreSparse(path);
            detail = $"SET reported success but the file does not report WOF LZX ({post}, Win32 {verr})";
            return CompressResult.Unverified;
        }

        // Real compressed allocation, not an assumption from the logical size.
        long after = Native.CompressedSize(path);
        if (before < 0) before = size;
        if (after < 0 || after >= before)
        {
            // No real savings: undo so the file stays a plain file, and remember it.
            // If the sparse flag was cleared to make SET succeed, put it back. The file had no holes,
            // so clearing it did not allocate extra space; restoring the flag does not punch holes.
            RemoveBacking(path, restoreSparse: FileWalk.ShouldRestoreSparse(clearedSparse, false));
            detail = "no savings";
            return CompressResult.NotBeneficial;
        }
        saved = WofInfo.SavedBytes(before, after);
        return CompressResult.Compressed;
    }

    private static bool IsSparseFile(string path)
    {
        uint attr = Native.GetFileAttributesW(Native.Long(path));
        return attr != Native.INVALID_FILE_ATTRIBUTES && (attr & Native.FILE_ATTRIBUTE_SPARSE_FILE) != 0;
    }

    /// <summary>
    /// FSCTL_SET_SPARSE. SetSparse 0 clears the flag; 1 sets it without punching holes.
    /// Clearing is safe only when the file has no holes; the caller checks that.
    /// Requires write data or write attributes, which the exclusive open has.
    /// </summary>
    private static bool SetSparse(SafeFileHandle h, bool sparse)
    {
        var buf = new Native.FILE_SET_SPARSE_BUFFER { SetSparse = sparse ? (byte)1 : (byte)0 };
        return Native.DeviceIoControl(h, Native.FSCTL_SET_SPARSE, ref buf, 1, IntPtr.Zero, 0, out _, IntPtr.Zero);
    }

    private static int SetLzxBacking(SafeFileHandle h, Native.WOF_FILE_LZX_INPUT input, bool sparse, bool coversExactly, ref bool clearedSparse)
    {
        bool cleared = false;
        int err = FileWalk.Apply(sparse, coversExactly, clearFirst =>
        {
            if (clearFirst)
            {
                if (!SetSparse(h, false)) return Marshal.GetLastWin32Error();
                cleared = true;
            }
            var local = input;
            bool setOk = Native.DeviceIoControl(h, Native.FSCTL_SET_EXTERNAL_BACKING, ref local,
                Marshal.SizeOf<Native.WOF_FILE_LZX_INPUT>(), IntPtr.Zero, 0, out _, IntPtr.Zero);
            return setOk ? 0 : Marshal.GetLastWin32Error();
        }, () =>
        {
            // SET failed after the clear. Put the flag back on this same handle before it closes.
            if (cleared && SetSparse(h, true)) cleared = false;
        });
        clearedSparse = cleared;
        return err;
    }

    /// <summary>
    /// Undo a SET that saved nothing (best effort, preserves timestamps).
    /// When <paramref name="restoreSparse"/> is set, the sparse attribute is put back after the backing is gone.
    /// </summary>
    private static void RemoveBacking(string path, bool restoreSparse = false)
    {
        using var h = OpenExclusive(path, 0, out _);
        if (h.IsInvalid) return;
        bool haveTimes = Native.GetFileTime(h, out long ct, out long at, out long wt);
        DeleteBacking(h);
        if (restoreSparse) SetSparse(h, true);
        if (haveTimes) Native.SetFileTime(h, ref ct, ref at, ref wt);
    }

    /// <summary>Put FILE_ATTRIBUTE_SPARSE_FILE back. Does not punch holes and does not remove WOF backing.</summary>
    private static void RestoreSparse(string path)
    {
        using var h = OpenExclusive(path, 0, out _);
        if (h.IsInvalid) return;
        bool haveTimes = Native.GetFileTime(h, out long ct, out long at, out long wt);
        SetSparse(h, true);
        if (haveTimes) Native.SetFileTime(h, ref ct, ref at, ref wt);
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
            return ToDecompressResult(Classify(qerr));
        }

        int delErr;
        using (var h = OpenExclusive(path, 0, out int err))
        {
            if (h.IsInvalid)
            {
                detail = $"open failed (Win32 {err})";
                return ToDecompressResult(Classify(err));
            }
            delErr = DeleteBacking(h);
        }

        var post = QueryWof(path, out int perr);
        if (post == WofState.NotBacked) return DecompressResult.Removed;
        detail = $"still reports WOF after FSCTL_DELETE_EXTERNAL_BACKING (delete Win32 {delErr}, query {post}/{perr})";
        return Classify(delErr) == IoFailure.InUse ? DecompressResult.InUse : DecompressResult.Retryable;
    }
}

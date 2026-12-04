namespace SteamLZXTray;

/// <summary>What a walk does with one file.</summary>
internal enum FileWalkKind { Compress, Skip, AlreadyCompressed }

/// <summary>
/// Which files are worth an LZX attempt. Sparse is not a hard skip: Steam leaves
/// FILE_ATTRIBUTE_SPARSE_FILE set on depot files that are fully allocated. Whether the file has
/// holes is decided under the exclusive handle with FSCTL_QUERY_ALLOCATED_RANGES, not from
/// GetCompressedFileSize. A file with any hole is skipped, because clearing the sparse flag
/// allocates the holes (MS-FSA).
/// </summary>
internal static class FileWalk
{
    public const uint Sparse = 0x200;
    public const uint NtfsCompressed = 0x800;
    public const uint Offline = 0x1000;
    public const uint ReparsePoint = 0x400;
    public const uint Encrypted = 0x4000;
    public const uint RecallOnOpen = 0x40000;
    public const uint RecallOnDataAccess = 0x400000;
    public const uint WofTag = 0x80000017;

    /// <summary>Not an ordinary file. A sparse file is decided later, from FSCTL_QUERY_ALLOCATED_RANGES.</summary>
    public const uint HardSkip = NtfsCompressed | Encrypted | Offline | RecallOnOpen | RecallOnDataAccess;

    /// <summary>One allocated extent from FSCTL_QUERY_ALLOCATED_RANGES. Offset and length are in bytes.</summary>
    public readonly record struct ByteRange(long Offset, long Length);

    // Win32 codes that mean "do not clear the sparse flag and try again".
    public const int ErrorNotFound = 2;
    public const int ErrorPathNotFound = 3;
    public const int ErrorAccessDenied = 5;
    public const int ErrorSharingViolation = 32;
    public const int ErrorLockViolation = 33;
    public const int ErrorHandleDiskFull = 39;
    public const int ErrorDiskFull = 112;
    public const int ErrorNotBeneficial = 344;
    public const int ErrorUserMappedFile = 1224;

    /// <summary>Listing and WOF facts in, decision out. Holes in a sparse file are not decided here.</summary>
    public static FileWalkKind Classify(
        uint attributes, long size, long minSize, bool isReparse, uint reparseTag,
        bool skipListed, bool wofBacked)
    {
        if (wofBacked || (isReparse && reparseTag == WofTag)) return FileWalkKind.AlreadyCompressed;
        if (size < minSize || isReparse || (attributes & HardSkip) != 0 || skipListed) return FileWalkKind.Skip;
        return FileWalkKind.Compress;
    }

    /// <summary>
    /// True when a successful FSCTL_QUERY_ALLOCATED_RANGES result covers [0, <paramref name="size"/>)
    /// exactly. Ranges are merged. A gap of any size, including 4 KiB, is a hole. A range that runs
    /// past <paramref name="size"/> still covers the end of the file. There is no cluster tolerance.
    /// A null list means the query failed.
    /// </summary>
    public static bool CoversExactly(long size, IReadOnlyList<ByteRange>? ranges)
    {
        if (ranges == null || size < 0) return false;
        if (size == 0) return true;
        long cursor = 0;
        foreach (var r in ranges.OrderBy(r => r.Offset).ThenBy(r => r.Length))
        {
            if (r.Length <= 0) continue;
            if (r.Offset < 0) return false;
            if (r.Offset > cursor) return false;
            if (r.Length > long.MaxValue - r.Offset) return false;
            long end = r.Offset + r.Length;
            if (end > cursor) cursor = end;
            if (cursor >= size) return true;
        }
        return false;
    }

    /// <summary>
    /// A sparse file is skipped when the allocated-range query failed (<paramref name="coversExactly"/> null)
    /// or reported a hole (false). The sparse flag is not cleared in either case.
    /// </summary>
    public static bool ShouldSkipSparse(bool isSparse, bool? coversExactly) =>
        isSparse && coversExactly != true;

    /// <summary>
    /// WOF's FSCTL_SET_EXTERNAL_BACKING refuses a source that is already sparse. Clearing the flag
    /// is safe only when the allocated ranges cover the file exactly: on current Windows,
    /// SetSparse=false allocates every sparse range (MS-FSCC / MS-FSA) before it clears the attribute.
    /// </summary>
    public static bool ShouldClearSparseAndRetry(int win32, bool isSparse, bool coversExactly)
    {
        if (win32 == 0 || !isSparse || !coversExactly) return false;
        return win32 is not ErrorNotBeneficial
            and not ErrorDiskFull
            and not ErrorHandleDiskFull
            and not ErrorSharingViolation
            and not ErrorLockViolation
            and not ErrorUserMappedFile
            and not ErrorNotFound
            and not ErrorPathNotFound
            and not ErrorAccessDenied;
    }

    /// <summary>
    /// True when a sparse clear must be undone because compression was not kept (SET failed after the
    /// clear, or the backing was removed because it saved nothing).
    /// </summary>
    public static bool ShouldRestoreSparse(bool clearedSparse, bool compressionKept) =>
        clearedSparse && !compressionKept;

    /// <summary>
    /// Try external backing once. If WOF refuses a sparse file whose ranges cover it exactly, the
    /// callback is invoked again with clearFirst true (caller clears the flag, then sets backing).
    /// If that second try fails, <paramref name="restoreSparse"/> runs so the flag is put back.
    /// Returns the Win32 error, 0 on success.
    /// </summary>
    public static int Apply(bool isSparse, bool coversExactly, Func<bool, int> setBacking, Action? restoreSparse = null)
    {
        int err = setBacking(false);
        if (err == 0 || !ShouldClearSparseAndRetry(err, isSparse, coversExactly)) return err;
        err = setBacking(true);
        if (err != 0 && ShouldRestoreSparse(true, false)) restoreSparse?.Invoke();
        return err;
    }
}

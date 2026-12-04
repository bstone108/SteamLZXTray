namespace SteamLZXTray;

/// <summary>What a walk does with one file.</summary>
internal enum FileWalkKind { Compress, Skip, AlreadyCompressed }

/// <summary>
/// Which files are worth an LZX attempt. Sparse is not a hard skip: Steam leaves
/// FILE_ATTRIBUTE_SPARSE_FILE set on depot files that are fully allocated. A file with real holes
/// is still skipped, because clearing that flag allocates the holes (MS-FSA).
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

    /// <summary>Not an ordinary file. Sparse is decided separately, from the allocation.</summary>
    public const uint HardSkip = NtfsCompressed | Encrypted | Offline | RecallOnOpen | RecallOnDataAccess;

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

    /// <summary>
    /// Listing and WOF facts in, decision out. <paramref name="allocation"/> is the size on disk
    /// (GetCompressedFileSize); negative means it could not be read.
    /// </summary>
    public static FileWalkKind Classify(
        uint attributes, long size, long minSize, bool isReparse, uint reparseTag,
        bool skipListed, bool wofBacked, long allocation)
    {
        if (wofBacked || (isReparse && reparseTag == WofTag)) return FileWalkKind.AlreadyCompressed;
        if (size < minSize || isReparse || (attributes & HardSkip) != 0 || skipListed) return FileWalkKind.Skip;
        if ((attributes & Sparse) != 0 && allocation >= 0 && !IsFullyAllocated(size, allocation)) return FileWalkKind.Skip;
        return FileWalkKind.Compress;
    }

    /// <summary>
    /// True when a sparse file has no meaningful hole. GetCompressedFileSize rounds a fully
    /// allocated file up to a cluster, so the allocated size may be a little larger than the
    /// logical size. A shortfall bigger than one 4 KiB cluster is a hole. A short all-hole file
    /// (allocation far below the logical size, even under one cluster) is a hole too.
    /// </summary>
    public static bool IsFullyAllocated(long logicalSize, long allocation)
    {
        if (logicalSize < 0 || allocation < 0) return false;
        if (logicalSize == 0) return true;
        if (allocation >= logicalSize) return true;
        const long cluster = 4096;
        long missing = logicalSize - allocation;
        return missing <= cluster && allocation * 2 >= logicalSize;
    }

    /// <summary>
    /// WOF's FSCTL_SET_EXTERNAL_BACKING refuses a source that is already sparse. Clearing the flag
    /// is safe only when the file has no holes: on current Windows, SetSparse=false allocates every
    /// sparse range (MS-FSCC / MS-FSA) before it clears FILE_ATTRIBUTE_SPARSE_FILE.
    /// </summary>
    public static bool ShouldClearSparseAndRetry(int win32, bool isSparse, bool fullyAllocated)
    {
        if (win32 == 0 || !isSparse || !fullyAllocated) return false;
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
    /// Try external backing once. If WOF refuses a fully allocated sparse file, the callback is
    /// invoked again with clearFirst true (caller clears the flag, then sets backing).
    /// Returns the Win32 error, 0 on success.
    /// </summary>
    public static int Apply(bool isSparse, bool fullyAllocated, Func<bool, int> setBacking)
    {
        int err = setBacking(false);
        if (err == 0 || !ShouldClearSparseAndRetry(err, isSparse, fullyAllocated)) return err;
        return setBacking(true);
    }
}

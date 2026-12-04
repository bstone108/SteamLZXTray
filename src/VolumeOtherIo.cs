namespace SteamLZXTray;

/// <summary>
/// Other-app disk I/O on a volume, for the idle check.
///
/// <see cref="LogicalDisk"/> PDH totals include WOF compact writes that the filter
/// charges to System (PID 4), not to this process. Subtracting only our process
/// counters therefore treats our own compact work as "other" I/O.
///
/// The cap is the measured Read+Write rate of every process except this one,
/// System, and Idle. That is real other-app I/O (a game, a Steam update, a file
/// copy). System is excluded so WOF writes are not counted as other apps.
/// Other-app I/O on a different volume is dropped by the leftover cap (the PDH
/// total on this volume minus our process).
///
/// Exclusion is not based on the executable name, so it is the same for every
/// published asset, both flavors, and a renamed exe.
/// </summary>
internal static class VolumeOtherIo
{
    public const int SystemPid = 4;
    public const int IdlePid = 0;

    public static bool IsExcludedPid(int pid, int ownPid) =>
        pid == ownPid || pid == SystemPid || pid == IdlePid;

    /// <summary>Read + Write transfer counts. Other is omitted: it is not disk traffic and is not in the PDH volume counter.</summary>
    public static ulong DiskTransferCount(ulong read, ulong write) => read + write;

    /// <param name="volumeTotal">PDH \LogicalDisk(X:)\Disk Bytes/sec.</param>
    /// <param name="ownProcessRate">This process's Read+Write bytes/sec.</param>
    /// <param name="otherProcessRate">Sum of Read+Write bytes/sec for all non-excluded processes (not volume-scoped).</param>
    public static double OtherBytesPerSec(double volumeTotal, double ownProcessRate, double otherProcessRate)
    {
        double leftover = Math.Max(0, volumeTotal - Math.Max(0, ownProcessRate));
        return Math.Min(leftover, Math.Max(0, otherProcessRate));
    }
}

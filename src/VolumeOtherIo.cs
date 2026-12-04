namespace SteamLZXTray;

/// <summary>
/// Other-app disk I/O on a volume, for the idle check and the status-page pair.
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
///
/// The status page shows drive total and other-apps with the same EMA window
/// so the two numbers stay comparable (other is never shown higher than total).
/// </summary>
internal static class VolumeOtherIo
{
    public const int SystemPid = 4;
    public const int IdlePid = 0;

    /// <summary>EMA retain factor for drive rates (~2–3 s at a 1 s sample). Same window for total and other-apps.</summary>
    public const double DiskEmaRetain = 0.6;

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

    public static double SmoothDisk(double previous, double now, bool havePrevious) =>
        havePrevious ? previous * DiskEmaRetain + now * (1.0 - DiskEmaRetain) : now;

    /// <summary>
    /// Smooths the status-page pair with the same EMA window.
    /// <paramref name="otherNow"/> should already be the capped <see cref="OtherBytesPerSec"/> value for this sample.
    /// After smoothing, other is never greater than total.
    /// </summary>
    public static (double Other, double Total) SmoothDiskPair(
        double previousOther, double previousTotal, bool havePrevious,
        double otherNow, double volumeTotal)
    {
        double other = SmoothDisk(previousOther, otherNow, havePrevious);
        double total = SmoothDisk(previousTotal, volumeTotal, havePrevious);
        if (other > total) other = total;
        return (other, total);
    }
}

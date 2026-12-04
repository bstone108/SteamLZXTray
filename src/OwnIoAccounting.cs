namespace SteamLZXTray;

/// <summary>
/// Own-disk I/O for the idle check: process counters plus a short-lived credit for work that
/// shows up on the volume under System (WOF compact) rather than in this process.
///
/// Exclusion is by this process's I/O counters and attributed credit, never by executable name,
/// so it is the same for every published asset, both flavors, and a renamed exe.
///
/// Credit is consumed against leftover volume throughput (PDH total minus process counters)
/// over subsequent samples instead of as a one-second spike. A one-second spike left the
/// smoothed "other" I/O high after each file and made WaitForIdle pause between files.
/// Unused credit expires after a few samples so an over-estimate cannot hide a later game's I/O.
/// </summary>
internal sealed class OwnIoAccounting
{
    /// <summary>Unused credit is dropped after this many ~1 s samples.</summary>
    public const int CreditTtlSamples = 6;

    private long _pending; // AddCredit (any thread) → consumed on the sample thread
    private long _credit;  // sample thread only
    private ulong _lastProc;
    private bool _haveProc;
    private int _ttl;

    public void AddCredit(long bytes)
    {
        if (bytes > 0) Interlocked.Add(ref _pending, bytes);
    }

    /// <summary>Read + Write + Other transfer counts. Some FSCTL / WOF traffic is "Other".</summary>
    public static ulong ProcessTransferCount(ulong read, ulong write, ulong other) => read + write + other;

    /// <summary>
    /// Process I/O rate this period. The first call seeds the baseline and returns 0
    /// (call once at start, then once per sample).
    /// </summary>
    public double ProcessRate(ulong procBytes, double secs)
    {
        if (secs < 0.2) secs = 0.2;
        double rate = 0;
        if (_haveProc)
        {
            ulong delta = procBytes >= _lastProc ? procBytes - _lastProc : 0;
            rate = delta / secs;
        }
        _lastProc = procBytes;
        _haveProc = true;
        return rate;
    }

    /// <summary>
    /// Rate of attributed own I/O not already in the process counters, consumed against
    /// the largest leftover (volume total minus process rate) among watched volumes.
    /// </summary>
    public double ConsumeCreditRate(double maxLeftover, double secs)
    {
        if (secs < 0.2) secs = 0.2;
        long incoming = Interlocked.Exchange(ref _pending, 0);
        if (incoming > 0)
        {
            _credit += incoming;
            _ttl = CreditTtlSamples;
        }

        long consume = 0;
        if (_credit > 0 && maxLeftover > 0)
        {
            consume = (long)Math.Min((double)_credit, maxLeftover * secs);
            _credit -= consume;
        }

        if (_ttl > 0)
        {
            _ttl--;
            if (_ttl == 0) _credit = 0;
        }

        return consume / secs;
    }

    public static double OtherRate(double diskTotal, double procRate, double creditRate) =>
        Math.Max(0, diskTotal - procRate - creditRate);
}

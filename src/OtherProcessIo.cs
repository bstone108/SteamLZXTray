namespace SteamLZXTray;

/// <summary>
/// Samples Read+Write I/O for every process we can open, minus this process, System, and Idle.
/// Uses documented GetProcessIoCounters (no admin). Processes we cannot open are omitted
/// (a possible under-count, never an over-count of other-app I/O).
/// </summary>
internal sealed class OtherProcessIo
{
    private readonly Dictionary<int, ulong> _last = new();
    private uint[] _pids = new uint[1024];

    /// <summary>Total other-process disk-like I/O rate (bytes/sec) from the last <see cref="Sample"/>.</summary>
    public double LastRate { get; private set; }

    public double Sample(int ownPid, double secs)
    {
        if (secs < 0.2) secs = 0.2;
        if (!TryEnumPids(out var pids))
        {
            LastRate = 0;
            return 0;
        }

        var seen = new HashSet<int>();
        double sum = 0;
        foreach (var raw in pids)
        {
            int pid = (int)raw;
            if (pid < 0) continue;
            seen.Add(pid);
            if (VolumeOtherIo.IsExcludedPid(pid, ownPid)) continue;
            if (!TryRead(raw, out ulong bytes)) continue;
            if (_last.TryGetValue(pid, out ulong prev) && bytes >= prev)
                sum += (bytes - prev) / secs;
            _last[pid] = bytes;
        }

        foreach (var id in _last.Keys.Except(seen).ToList())
            _last.Remove(id);

        LastRate = sum;
        return sum;
    }

    private bool TryEnumPids(out uint[] pids)
    {
        pids = Array.Empty<uint>();
        for (int guard = 0; guard < 4; guard++)
        {
            if (!Native.EnumProcesses(_pids, _pids.Length * sizeof(uint), out int needed) || needed <= 0)
                return false;
            int count = needed / sizeof(uint);
            if (count < _pids.Length)
            {
                pids = new uint[count];
                Array.Copy(_pids, pids, count);
                return true;
            }
            _pids = new uint[_pids.Length * 2];
        }
        return false;
    }

    private static bool TryRead(uint pid, out ulong bytes)
    {
        bytes = 0;
        IntPtr h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return false;
        try
        {
            if (!Native.GetProcessIoCounters(h, out var io)) return false;
            bytes = VolumeOtherIo.DiskTransferCount(io.ReadTransferCount, io.WriteTransferCount);
            return true;
        }
        finally { Native.CloseHandle(h); }
    }
}

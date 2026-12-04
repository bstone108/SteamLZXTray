using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace SteamLZXTray;

/// <summary>
/// Samples system CPU, per-volume disk throughput (PDH, English counter names) and the
/// foreground window once per second on its own thread.
/// </summary>
internal sealed class IdleMonitor : IDisposable
{
    private readonly Thread _thread;
    private volatile bool _stop;
    private readonly object _lock = new();

    private IntPtr _query;
    private readonly Dictionary<string, IntPtr> _diskCounters = new(StringComparer.OrdinalIgnoreCase);     // Disk Bytes/sec
    private readonly Dictionary<string, double> _diskBytesPerSec = new(StringComparer.OrdinalIgnoreCase);  // total, raw
    private readonly HashSet<string> _wantedDrives = new(StringComparer.OrdinalIgnoreCase);

    private long _lastIdle, _lastKernel, _lastUser;
    private readonly OwnIoAccounting _ownIo = new();
    private DateTime _lastSample = DateTime.UtcNow;

    private volatile string[] _gameRoots = Array.Empty<string>();
    private readonly int _ownPid = Environment.ProcessId;

    private double _cpuPercent;
    private TimeSpan _lastOwnCpu = Process.GetCurrentProcess().TotalProcessorTime;
    private readonly Dictionary<string, double> _diskSmoothed = new(StringComparer.OrdinalIgnoreCase);
    // One field for "is a game in front" and "why", so readers never see one without the other.
    private volatile string _gameReason = "";

    /// <summary>System CPU minus this process's CPU, smoothed (EMA ~4 s).</summary>
    public double OtherCpuSmoothed { get; private set; }
    /// <summary>Why a game counts as in the foreground; empty when none is.</summary>
    public string GameReason => _gameReason;
    public bool TreatFullscreenAsGame { get; set; } = true;
    /// <summary>Session locked, on the logon/UAC secure desktop, or a screensaver running: the PC is not in use.</summary>
    public bool LockedOrScreensaver { get; private set; }

    public IdleMonitor()
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = "IdleMonitor" };
        _thread.Start();
    }

    /// <summary>
    /// Credit bytes of our own work (typically after a compact or decompress). WOF writes often
    /// appear on the volume under System, not in this process's counters, so they would otherwise
    /// stay in the smoothed "other" I/O and make WaitForIdle pause after every file.
    /// </summary>
    public void AddAttributedIo(long bytes)
    {
        _ownIo.AddCredit(bytes);
        lock (_lock)
        {
            foreach (var k in _diskSmoothed.Keys.ToList())
                _diskSmoothed[k] = 0;
        }
    }

    public void SetGameRoots(IEnumerable<string> roots)
    {
        _gameRoots = roots.Select(r => r.TrimEnd('\\') + "\\").Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public void WatchDrive(string volumeRoot)
    {
        string? d = DriveOf(volumeRoot);
        if (d == null) return;
        lock (_lock) _wantedDrives.Add(d);
    }

    public static string? DriveOf(string path) =>
        path.Length >= 2 && path[1] == ':' ? char.ToUpperInvariant(path[0]) + ":" : null;

    /// <summary>Total drive throughput (all processes), for the status readout only. -1 if unknown.</summary>
    public double TotalDiskBytesPerSec(string volumeRoot)
    {
        string? d = DriveOf(volumeRoot);
        if (d == null) return -1;
        lock (_lock) return _diskBytesPerSec.TryGetValue(d, out var v) ? v : -1;
    }

    /// <summary>Disk bytes/sec on the volume from other processes (own I/O subtracted). -1 if unknown.</summary>
    public double OtherDiskBytesPerSec(string volumeRoot)
    {
        string? d = DriveOf(volumeRoot);
        if (d == null) return -1;
        lock (_lock)
        {
            return _diskSmoothed.TryGetValue(d, out var v) ? v : -1;
        }
    }

    private void Loop()
    {
        try { Native.PdhOpenQueryW(null, IntPtr.Zero, out _query); } catch (Exception ex) { Log.Write("PDH unavailable: " + ex.Message); }
        Native.GetSystemTimes(out _lastIdle, out _lastKernel, out _lastUser);
        Native.GetProcessIoCounters(Native.GetCurrentProcess(), out var io0);
        _ownIo.ProcessRate(OwnIoAccounting.ProcessTransferCount(io0.ReadTransferCount, io0.WriteTransferCount, io0.OtherTransferCount), 1);
        while (!_stop)
        {
            Thread.Sleep(1000);
            try { Sample(); } catch (Exception ex) { Log.Write("Idle sampler error: " + ex.Message); }
        }
    }

    private void Sample()
    {
        var now = DateTime.UtcNow;
        double secs = Math.Max(0.2, (now - _lastSample).TotalSeconds);
        _lastSample = now;

        // CPU (kernel time includes idle time)
        if (Native.GetSystemTimes(out long idle, out long kernel, out long user))
        {
            long di = idle - _lastIdle, dk = kernel - _lastKernel, du = user - _lastUser;
            _lastIdle = idle; _lastKernel = kernel; _lastUser = user;
            long total = dk + du;
            if (total > 0) _cpuPercent = Math.Clamp(100.0 * (total - di) / total, 0, 100);
        }
        using (var me = Process.GetCurrentProcess())
        {
            var own = me.TotalProcessorTime;
            double ownPct = 100.0 * (own - _lastOwnCpu).TotalSeconds / (secs * Environment.ProcessorCount);
            _lastOwnCpu = own;
            double other = Math.Max(0, _cpuPercent - ownPct);
            OtherCpuSmoothed = OtherCpuSmoothed * 0.75 + other * 0.25;
        }

        // Own process I/O (Read+Write+Other). WOF/System leftovers are excluded via credit below.
        double procRate = 0;
        if (Native.GetProcessIoCounters(Native.GetCurrentProcess(), out var io))
        {
            ulong cur = OwnIoAccounting.ProcessTransferCount(io.ReadTransferCount, io.WriteTransferCount, io.OtherTransferCount);
            procRate = _ownIo.ProcessRate(cur, secs);
        }

        // Disk counters
        var totals = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (_query != IntPtr.Zero)
        {
            string[] wanted;
            lock (_lock) wanted = _wantedDrives.ToArray();
            foreach (var d in wanted)
            {
                if (_diskCounters.ContainsKey(d)) continue;
                uint r = Native.PdhAddEnglishCounterW(_query, $@"\LogicalDisk({d})\Disk Bytes/sec", IntPtr.Zero, out var hc);
                if (r == 0) _diskCounters[d] = hc;
                else { _diskCounters[d] = IntPtr.Zero; Log.Write($"Disk counter for {d} unavailable (PDH 0x{r:X8}); drive-busy check disabled for it."); }
            }
            if (Native.PdhCollectQueryData(_query) == 0)
            {
                lock (_lock)
                    foreach (var kv in _diskCounters)
                    {
                        if (kv.Value == IntPtr.Zero) continue;
                        if (Native.PdhGetFormattedCounterValue(kv.Value, Native.PDH_FMT_DOUBLE | Native.PDH_FMT_NOCAP100, out _, out var v) == 0
                            && (v.CStatus == 0 || v.CStatus == 1)) // PDH_CSTATUS_VALID_DATA / NEW_DATA
                        {
                            double total = Math.Max(0, v.doubleValue);
                            _diskBytesPerSec[kv.Key] = total;
                            totals[kv.Key] = total;
                        }
                    }
            }
        }

        double maxLeftover = 0;
        foreach (var total in totals.Values)
            maxLeftover = Math.Max(maxLeftover, Math.Max(0, total - procRate));
        double creditRate = _ownIo.ConsumeCreditRate(maxLeftover, secs);
        lock (_lock)
            foreach (var kv in totals)
            {
                double otherNow = OwnIoAccounting.OtherRate(kv.Value, procRate, creditRate);
                _diskSmoothed[kv.Key] = _diskSmoothed.TryGetValue(kv.Key, out var prev) ? prev * 0.6 + otherNow * 0.4 : otherNow;
            }

        // Foreground game
        _gameReason = DetectGame();
    }

    // Normal Windows functions that must never count as a foreground game (lock screen, logon/UAC,
    // shell, Start, search, touch keyboard, Snipping Tool / Win+Shift+S overlay, screensavers). Matched on process name without ".exe".
    private static readonly HashSet<string> SystemForegroundProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "LockApp", "LogonUI", "consent", "winlogon", "explorer", "ShellExperienceHost",
        "StartMenuExperienceHost", "SearchHost", "SearchApp", "SearchUI", "TextInputHost",
        "ShellHost", "dwm", "csrss", "SnippingTool", "ScreenClippingHost",
    };

    /// <summary>True when the session is locked, on the logon/UAC secure desktop, or a screensaver is running.
    /// That counts as idle (good for compression), never as a game.</summary>
    internal static bool IsLockedOrScreensaver()
    {
        try
        {
            if (Native.SystemParametersInfoW(Native.SPI_GETSCREENSAVERRUNNING, 0, out bool ssRunning, 0) && ssRunning)
                return true;
        }
        catch { }
        try
        {
            IntPtr desk = Native.OpenInputDesktop(0, false, Native.DESKTOP_READOBJECTS);
            if (desk == IntPtr.Zero) return true; // input desktop is Winlogon / secure desktop: locked, logon or UAC
            try
            {
                var name = new StringBuilder(256);
                if (Native.GetUserObjectInformationW(desk, Native.UOI_NAME, name, (uint)(name.Capacity * 2), out _)
                    && !string.Equals(name.ToString(), "Default", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            finally { Native.CloseDesktop(desk); }
        }
        catch { }
        return false;
    }

    private static bool IsSystemForegroundProcess(uint pid, string? image)
    {
        string? name = image != null ? Path.GetFileName(image) : null;
        if (name == null)
        {
            try { using var p = Process.GetProcessById((int)pid); name = p.ProcessName + ".exe"; }
            catch { return false; }
        }
        if (name.EndsWith(".scr", StringComparison.OrdinalIgnoreCase)) return true; // screensavers
        return SystemForegroundProcesses.Contains(Path.GetFileNameWithoutExtension(name));
    }

    /// <summary>Returns why a game counts as in the foreground, or "" when none does.</summary>
    private string DetectGame()
    {
        // Locked session, logon/UAC secure desktop or screensaver: idle, not a game.
        LockedOrScreensaver = IsLockedOrScreensaver();
        if (LockedOrScreensaver) return "";

        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            if (k?.GetValue("RunningAppID") is int id && id != 0) return $"Steam game running (AppID {id})";
        }
        catch { }

        IntPtr hwnd = Native.GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return "";
        Native.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == _ownPid) return "";

        string? image = ProcessImage(pid);
        if (IsSystemForegroundProcess(pid, image)) return "";
        if (image != null)
        {
            foreach (var root in _gameRoots)
                if (image.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    return "Game in foreground: " + Path.GetFileName(image);
        }

        if (TreatFullscreenAsGame && IsFullscreen(hwnd))
            return "Fullscreen app in foreground" + (image != null ? ": " + Path.GetFileName(image) : "");
        return "";
    }

    private static string? ProcessImage(uint pid)
    {
        IntPtr h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            uint size = (uint)sb.Capacity;
            return Native.QueryFullProcessImageNameW(h, 0, sb, ref size) ? sb.ToString() : null;
        }
        finally { Native.CloseHandle(h); }
    }

    private static bool IsFullscreen(IntPtr hwnd)
    {
        var cls = new StringBuilder(256);
        Native.GetClassNameW(hwnd, cls, cls.Capacity);
        string c = cls.ToString();
        if (c is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return false;
        if (!Native.GetWindowRect(hwnd, out var wr)) return false;
        IntPtr mon = Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONEAREST);
        var mi = new Native.MONITORINFO { cbSize = (uint)Marshal.SizeOf<Native.MONITORINFO>() };
        if (mon == IntPtr.Zero || !Native.GetMonitorInfoW(mon, ref mi)) return false;
        return wr.Left <= mi.rcMonitor.Left && wr.Top <= mi.rcMonitor.Top &&
               wr.Right >= mi.rcMonitor.Right && wr.Bottom >= mi.rcMonitor.Bottom;
    }

    public void Dispose()
    {
        _stop = true;
        // Close PDH only once the sampler has stopped; closing it mid-sample would be a use-after-free.
        if (_thread.Join(3000) && _query != IntPtr.Zero)
        {
            Native.PdhCloseQuery(_query);
            _query = IntPtr.Zero;
        }
    }
}

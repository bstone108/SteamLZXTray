using System.Diagnostics;
using System.Security.Cryptography;

namespace SteamLZXTray;

/// <summary>
/// Self-install / self-update. Any launch from a path other than the canonical install path never enters running mode.
/// Launched by hand (<see cref="RunManualLaunch"/>) it negotiates versions with a running copy and, when newer, stages
/// itself for that copy's normal update handoff. Launched with --update (the handoff itself, <see cref="RunInstall"/>)
/// it stops the running instance, copies itself into place, fixes the shortcut and Run value, starts the installed copy
/// and exits. It never installs over a newer version.
/// </summary>
internal static class Installer
{
    public const string ExitEventName = @"Local\SteamLZXTray.Exit.v1";
    public const string PostInstallArg = "--post-install=";

    public static string InstallDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "SteamLZXTray");
    public static string InstallPath => Path.Combine(InstallDir, "SteamLZXTray.exe");

    public static string CurrentExe => Environment.ProcessPath ?? Application.ExecutablePath;

    public static bool SamePath(string a, string b)
    {
        try { return string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    public static bool IsRunningFromInstallPath => SamePath(CurrentExe, InstallPath);

    /// <summary>Product version of an exe (null if missing or not a release build).</summary>
    public static Version? ExeVersion(string path)
    {
        try { return File.Exists(path) ? Versions.Parse(FileVersionInfo.GetVersionInfo(path).ProductVersion) : null; }
        catch { return null; }
    }

    /// <summary>Flavor stamped into an exe's Comments field. Missing or unreadable (builds through 2026.11.28.20) is self-contained.</summary>
    public static AppFlavor ExeFlavor(string path)
    {
        try { return File.Exists(path) ? Flavors.Parse(FileVersionInfo.GetVersionInfo(path).Comments) : AppFlavor.SelfContained; }
        catch { return AppFlavor.SelfContained; }
    }

    private static string Show(Version v) => Versions.Format(v);

    /// <summary>
    /// A copy started by hand from outside the install path while another may be running. Process exit code.
    /// With a running copy that serves the link: exchange versions; newer -> stage this exe in the updates folder and offer it
    /// (the running copy then pauses, waits for its current file and hands off, like any update); same or older -> just show
    /// the existing window. Otherwise compare with the installed exe and install only if newer (an older running build is
    /// asked to exit, and finishes its current file first).
    /// </summary>
    public static int RunManualLaunch()
    {
        var mine = Updater.RunningVersion;
        var mineFlavor = AppInfo.Flavor;
        Log.Write($"Launched copy {Show(mine)} ({Flavors.Format(mineFlavor)}) from {CurrentExe}.");
        try
        {
            bool sawBusy = false;
            while (true)
            {
                var hello = InstanceLink.SayHello(InstanceLink.PipeName, mine, TimeSpan.FromSeconds(5));
                if (hello == null && sawBusy) hello = WaitForLink(mine, TimeSpan.FromMinutes(2)); // the busy copy is being replaced
                if (hello == null) return LaunchWithoutLink(mine);

                string pending = hello.Pending is Version p ? $", update {Show(p)} ({Flavors.Format(hello.PendingFlavor ?? AppFlavor.SelfContained)}) pending" : "";
                var decision = LaunchPolicy.Decide(mine, mineFlavor, hello.Running, hello.RunningFlavor, hello.Pending, hello.PendingFlavor);
                Log.Write($"Launched copy {Show(mine)} ({Flavors.Format(mineFlavor)}): running copy is {Show(hello.Running)} ({Flavors.Format(hello.RunningFlavor)}, pid {hello.Pid}{pending}) -> {decision}.");
                if (decision is not (LaunchDecision.Upgrade or LaunchDecision.SwitchFlavor))
                {
                    InstanceLink.Request(InstanceLink.PipeName, $"SHOW launched copy {Show(mine)}", TimeSpan.FromSeconds(5));
                    if (decision == LaunchDecision.Older) NoticeOlder(mine, hello.Pending is Version pv && pv > hello.Running ? pv : hello.Running);
                    return 0;
                }

                var staged = StageSelf(mine);
                var result = InstanceLink.ParseOffer(InstanceLink.Request(InstanceLink.PipeName, $"STAGED {Show(mine)} {staged}", TimeSpan.FromSeconds(10)));
                Log.Write($"Launched copy {Show(mine)}: offered to the running copy: {result}.");
                switch (result)
                {
                    case OfferResult.Started:
                    case OfferResult.Replaced:
                        return 0; // the running copy pauses, finishes its current file and hands off
                    case OfferResult.AlreadyNewer:
                        DiscardIfUncommitted(staged);
                        InstanceLink.Request(InstanceLink.PipeName, $"SHOW launched copy {Show(mine)}", TimeSpan.FromSeconds(5));
                        return 0;
                    case OfferResult.Busy:
                        sawBusy = true;
                        Thread.Sleep(2000); // another handoff is launching or just ended: ask again
                        continue;
                    default:
                        throw new InvalidOperationException("the running copy refused the staged copy; see the log");
                }
            }
        }
        catch (Exception ex)
        {
            Log.Write("Launched copy failed: " + ex);
            MessageBox.Show($"Steam LZX Tray {Show(mine)} could not be handed to the running copy.\n\n{ex.Message}\n\nSee the log in {AppPaths.Logs}.",
                "Steam LZX Tray setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    private static InstanceLink.Hello? WaitForLink(Version mine, TimeSpan limit)
    {
        var until = DateTime.UtcNow + limit;
        while (DateTime.UtcNow < until)
        {
            if (InstanceLink.SayHello(InstanceLink.PipeName, mine, TimeSpan.FromSeconds(5)) is { } hello) return hello;
            Thread.Sleep(1000);
        }
        return null;
    }

    /// <summary>No link: nothing running, or a build from before the link (2026.11.28.17 and older), which only knows the events.</summary>
    private static int LaunchWithoutLink(Version mine)
    {
        var installed = ExeVersion(InstallPath);
        var installedFlavor = ExeFlavor(InstallPath);
        var decision = LaunchPolicy.DecideAgainstInstalled(mine, AppInfo.Flavor, installed, installedFlavor);
        bool running = FindInstances(installedOnly: true) is var found && found.Count > 0;
        foreach (var p in found) p.Dispose();
        string inst = installed is Version iv ? $"{Show(iv)} ({Flavors.Format(installedFlavor)})" : "none";
        Log.Write($"Launched copy {Show(mine)} ({Flavors.Format(AppInfo.Flavor)}): no link; installed {inst}, {(running ? "running (older build)" : "not running")} -> {decision}.");
        if (decision is LaunchDecision.Upgrade or LaunchDecision.SwitchFlavor) return RunInstall(silent: false);

        if (running)
        {
            try { using var ev = EventWaitHandle.OpenExisting(InstanceLink.ShowEventName); ev.Set(); } catch { }
        }
        else
        {
            try { Process.Start(new ProcessStartInfo(InstallPath) { UseShellExecute = false, WorkingDirectory = InstallDir, ArgumentList = { "--tray" } }); }
            catch (Exception ex) { Log.Write("Launched copy: could not start the installed copy: " + ex.Message); }
        }
        if (decision == LaunchDecision.Older) NoticeOlder(mine, installed!);
        return 0;
    }

    private static void NoticeOlder(Version mine, Version current) =>
        MessageBox.Show($"This copy of Steam LZX Tray ({Show(mine)}) is older than the one you already have ({Show(current)}), so it was not installed. Nothing was changed.",
            "Steam LZX Tray", MessageBoxButtons.OK, MessageBoxIcon.Information);

    /// <summary>Copy this exe into the updates folder and write its SHA256SUMS.txt (verified copy). Returns the folder.</summary>
    private static string StageSelf(Version mine)
    {
        string dir = Path.Combine(Updater.UpdatesDir, Show(mine));
        string exe = Path.Combine(dir, "SteamLZXTray.exe");
        Directory.CreateDirectory(dir);
        string hash = Sha256(CurrentExe);
        if (!SamePath(CurrentExe, exe))
        {
            string part = exe + ".part";
            File.Copy(CurrentExe, part, true);
            if (Sha256(part) != hash) { File.Delete(part); throw new IOException("the staged copy does not match this exe"); }
            File.Move(part, exe, true);
        }
        File.WriteAllText(Path.Combine(dir, "SHA256SUMS.txt"), $"{hash}  SteamLZXTray.exe\n");
        Log.Write($"Launched copy {Show(mine)}: staged and verified in {dir} (SHA256 {hash}).");
        return dir;
    }

    private static void DiscardIfUncommitted(string dir)
    {
        try { if (!File.Exists(Path.Combine(dir, Updater.HandoffMarker))) Directory.Delete(dir, true); } catch { }
    }

    private static string Sha256(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    /// <summary>Install this exe (--update handoff, or a launch with no running copy). Process exit code. Never starts the engine or tray.</summary>
    public static int RunInstall(bool silent = false)
    {
        string src = CurrentExe;
        Log.Write($"Installer{(silent ? " (silent update)" : "")}: launched from {src} ({Flavors.Format(AppInfo.Flavor)}); install path {InstallPath}");
        // Never go backwards (a dev build without a version counts as oldest). Same version, other flavor: a deliberate switch, allowed.
        if (ExeVersion(InstallPath) is Version installed && Updater.RunningVersion < installed)
        {
            Log.Write($"Installer: {Show(Updater.RunningVersion)} is older than the installed {Show(installed)}; not installing.");
            return 1;
        }
        try
        {
            bool isUpdate = File.Exists(InstallPath);

            // 1. Ask any running instance to save state and exit; kill only our installed copy if it hangs.
            StopRunningInstance();
            var foreign = FindInstances(installedOnly: false);
            if (foreign.Count > 0 && silent)
            {
                foreach (var p in foreign) { Log.Write($"Installer (silent update): copy still running from {SafePath(p)} (pid {p.Id}); continuing."); p.Dispose(); }
            }
            else if (foreign.Count > 0)
            {
                // e.g. an older test build started from the Desktop: it holds the single-instance mutex
                // and doesn't know the exit signal. We never kill a copy outside the install path.
                string where = string.Join("\n", foreign.Select(p => SafePath(p) ?? $"pid {p.Id}"));
                foreach (var p in foreign) p.Dispose();
                MessageBox.Show($"Another copy of Steam LZX Tray is running from:\n{where}\n\nRight-click its tray icon and choose Exit, then click OK to continue.",
                    "Steam LZX Tray setup", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                foreach (var p in FindInstances(installedOnly: false))
                {
                    Log.Write($"Installer: copy still running from {SafePath(p)} (pid {p.Id}); the installed copy may only open its window.");
                    p.Dispose();
                }
            }

            // 2. Copy self into place, retrying while the target is locked.
            Directory.CreateDirectory(InstallDir);
            CopyWithRetry(src, InstallPath, TimeSpan.FromMinutes(3));
            Log.Write($"Installer: copied to {InstallPath} ({(isUpdate ? "update" : "new install")})");

            // 3. Canonical Start Menu shortcut (setting, on by default) + stray cleanup.
            var settings = AppSettings.Load(Log.Write);
            Integration.ApplyShortcutSetting(settings.StartMenuShortcut);

            // 4. Autostart: enable only on a genuine first install (no settings or state yet).
            // An upgrade leaves the Run entry as-is, except rewriting the path if it's already on.
            bool freshInstall = AppSettings.IsFreshInstall();
            Integration.ApplyAutoStart(settings, freshInstall);
            if (freshInstall) settings.Save();

            // 5. Start the installed copy and exit.
            var psi = new ProcessStartInfo(InstallPath)
            {
                UseShellExecute = false,
                WorkingDirectory = InstallDir,
            };
            psi.ArgumentList.Add("--tray");
            psi.ArgumentList.Add(PostInstallArg + (isUpdate ? "update" : "install"));
            Process.Start(psi);
            Log.Write("Installer: started installed copy; exiting.");
            return 0;
        }
        catch (Exception ex)
        {
            Log.Write("Installer failed: " + ex);
            if (silent && File.Exists(InstallPath))
            {
                // Auto-update failed after we stopped the running copy: bring the existing install back.
                try
                {
                    var back = new ProcessStartInfo(InstallPath) { UseShellExecute = false, WorkingDirectory = InstallDir };
                    back.ArgumentList.Add("--tray");
                    Process.Start(back);
                    Log.Write("Installer: update failed; restarted the existing installed copy.");
                }
                catch (Exception ex2) { Log.Write("Installer: could not restart existing copy: " + ex2.Message); }
            }
            if (!silent) MessageBox.Show($"Steam LZX Tray could not install to\n{InstallPath}\n\n{ex.Message}\n\nSee the log in {AppPaths.Logs}.",
                "Steam LZX Tray setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    /// <summary>An old copy that uses no CPU for this long is hung (compression always uses CPU) and is killed.</summary>
    private static readonly TimeSpan StallLimit = TimeSpan.FromMinutes(15);

    private static void StopRunningInstance()
    {
        try
        {
            using var ev = EventWaitHandle.OpenExisting(ExitEventName);
            ev.Set();
            Log.Write("Installer: asked running instance to exit.");
        }
        catch (WaitHandleCannotBeOpenedException) { /* nothing running (or a build without the exit event) */ }
        catch (Exception ex) { Log.Write("Installer: exit signal failed: " + ex.Message); }

        // Handoff wait, with no deadline: the running copy stops after the current file, and compressing one huge file can
        // take an hour on a slow PC. (A current build is already paused for the update when it starts us, so it exits in
        // seconds; an older build stops at its next file boundary.) Only a copy that has used no CPU at all for
        // StallLimit, i.e. is hung rather than compressing, is killed. Logged every 30 s so the wait is visible.
        var start = DateTime.UtcNow;
        var nextNote = start.AddSeconds(30);
        var lastCpu = new Dictionary<int, (TimeSpan Cpu, DateTime Since)>();
        while (FindInstances(installedOnly: true) is { Count: > 0 } running)
        {
            var now = DateTime.UtcNow;
            foreach (var p in running)
            {
                using (p)
                {
                    TimeSpan cpu;
                    try { cpu = p.TotalProcessorTime; } catch { continue; } // exiting
                    if (!lastCpu.TryGetValue(p.Id, out var seen) || cpu != seen.Cpu) { lastCpu[p.Id] = (cpu, now); continue; }
                    if (now - seen.Since < StallLimit) continue;
                    try
                    {
                        Log.Write($"Installer: old copy pid {p.Id} has used no CPU for {StallLimit.TotalMinutes:0} min (hung, not compressing); killing it.");
                        p.Kill();
                        p.WaitForExit(5000);
                    }
                    catch (Exception ex) { Log.Write($"Installer: kill failed for pid {p.Id}: {ex.Message}"); }
                    lastCpu.Remove(p.Id);
                }
            }
            if (now >= nextNote)
            {
                Log.Write($"Installer: waiting for the old copy to finish its current file and exit... ({(now - start).TotalMinutes:0.0} min, no time limit)");
                nextNote = now.AddSeconds(30);
            }
            Thread.Sleep(250);
        }
        if (DateTime.UtcNow - start > TimeSpan.FromSeconds(1))
            Log.Write($"Installer: old copy exited after {(DateTime.UtcNow - start).TotalSeconds:0} s.");

        foreach (var p in FindInstances(installedOnly: false))
        {
            Log.Write($"Installer: another copy is still running from {SafePath(p)} (pid {p.Id}); not touching it.");
            p.Dispose();
        }
    }

    /// <summary>Other SteamLZXTray processes; installedOnly = main module equals the install path.</summary>
    private static List<Process> FindInstances(bool installedOnly)
    {
        var result = new List<Process>();
        int me = Environment.ProcessId;
        foreach (var p in Process.GetProcessesByName("SteamLZXTray"))
        {
            if (p.Id == me) { p.Dispose(); continue; }
            if (!installedOnly) { result.Add(p); continue; }
            string? path = SafePath(p);
            if (path != null && SamePath(path, InstallPath)) result.Add(p);
            else p.Dispose();
        }
        return result;
    }

    private static string? SafePath(Process p)
    {
        try { return p.MainModule?.FileName; } catch { return null; }
    }

    private static void CopyWithRetry(string src, string dst, TimeSpan timeout)
    {
        string tmp = dst + ".new";
        var deadline = DateTime.UtcNow + timeout;
        Exception? last = null;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                File.Copy(src, tmp, true);
                File.Move(tmp, dst, true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                last = ex;
                Thread.Sleep(500);
            }
        }
        try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        throw new IOException($"Install target stayed locked for {timeout.TotalSeconds:0} s: {last?.Message}", last);
    }

    /// <summary>
    /// Uninstall from the running (installed) instance: Run value, shortcut, then a deferred delete of the install folder
    /// (and optionally data) once this process has exited. No time limit: the app exits only after Windows finishes the
    /// file it is compressing, which can take a long time.
    /// </summary>
    public static void ScheduleUninstall(bool keepData)
    {
        Integration.SetAutoStart(false);
        Integration.UninstallShortcut();
        try { if (File.Exists(Integration.ShortcutPath)) File.Delete(Integration.ShortcutPath); } catch { }

        static string Quote(string p) => "'" + p.Replace("'", "''") + "'";
        string script = $"Wait-Process -Id {Environment.ProcessId} -ErrorAction SilentlyContinue; " +
                        $"Remove-Item -LiteralPath {Quote(InstallDir)} -Recurse -Force -ErrorAction SilentlyContinue" +
                        (keepData ? "" : $"; Remove-Item -LiteralPath {Quote(AppPaths.Dir)} -Recurse -Force -ErrorAction SilentlyContinue");
        Log.Write("Uninstall: scheduled deferred delete after exit" + (keepData ? " (keeping data)." : " (removing data)."));
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Path.GetTempPath(),
        };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", script }) psi.ArgumentList.Add(a);
        Process.Start(psi);
    }
}
